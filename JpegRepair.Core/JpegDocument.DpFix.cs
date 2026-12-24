using System.Diagnostics;
using System.Runtime.Intrinsics;

namespace JpegRepair.Core;

/// <summary>
/// One step planned by <see cref="JpegDocument.PlanDpFix"/>, applied by <see cref="JpegDocument.ApplyDpStep"/>:
/// an edit (insert <see cref="Shift"/> blanks before <see cref="Index"/> if Shift &gt; 0, remove −Shift MCUs at
/// <see cref="Index"/> if Shift &lt; 0, then fix the colours there), or, with Shift 0, a colour start: a colour shift
/// from <see cref="Index"/> on, estimated from the MCUs <see cref="Index"/>..<see cref="ColourEnd"/> − 1. Indices count
/// with all earlier steps of the plan applied, so the steps are applied in order.
/// </summary>
public readonly record struct DpStep(int Index, int Shift, int ColourEnd = 0)
{
    public bool IsEdit => Shift != 0;
}

/// <summary>
/// How thoroughly <see cref="JpegDocument.PlanDpFix"/> searches: <see cref="Fast"/> searches once, top-down;
/// <see cref="Slow"/> also bottom-up and then top-down again with a look-ahead to what the bottom-up search found, and
/// keeps the cheapest join of the results (about three times the time); <see cref="VerySlow"/> does the same keeping
/// 5 paths per state instead of 1 (plus one for a settled path; see the remarks on <see cref="JpegDocument.PlanDpFix"/>).
/// </summary>
public enum FixAllSpeed
{
    Fast,
    Slow,
    VerySlow,
}

/// <summary>The result of <see cref="JpegDocument.PlanDpFix"/>: the steps in the order to apply them.</summary>
/// <param name="Thumbnail">The embedded preview the search used (<see cref="JpegDocument.FindThumbnail"/>), or null.</param>
public sealed record DpPlan(IReadOnlyList<DpStep> Steps, double Cost, ThumbnailReference? Thumbnail = null)
{
    public IReadOnlyList<DpStep> Edits => Steps.Where(s => s.IsEdit).ToList();

    public IReadOnlyList<DpStep> ColourStarts => Steps.Where(s => !s.IsEdit).ToList();

    public int Inserted => Steps.Where(s => s.Shift > 0).Sum(s => s.Shift);

    public int Removed => Steps.Where(s => s.Shift < 0).Sum(s => -s.Shift);

    /// <summary>The layout the steps should give: the stream index per position, negative for a blank (for the tests).</summary>
    internal IReadOnlyList<int> Layout { get; init; } = [];
}

/// <summary>
/// "Fix all": which MCUs of the stream to remove and where to insert blanks, chosen for the whole picture at once
/// by dynamic programming.
///
/// State (x, y): the first x picture positions are filled, using the first y MCUs of the stream (y − x is kept between
/// −1 and +3 rows, but at least −256 and +1024 MCUs; <see cref="DpOffsetRange"/>). Each step places the next stream MCU, inserts a blank or removes the next stream MCU. Placing MCU y at
/// position x costs:
/// <list type="bullet">
/// <item>the seam to the MCU placed at x − W on the best path to the state (W = MCUs per row): per component, the
/// difference between the top sample row and the bottom sample row above, minus its median (the best colour offset),
/// mean absolute value, Y + ½(Cb + Cr), scaled down across busy texture and up across flat edges
/// (<see cref="DpSamples.SeamAbove"/>);</item>
/// <item>a colour term: the size of the best offset, or of its change from the previous MCU's best offset if that is
/// smaller, so a run of MCUs with the same wrong colour pays once;</item>
/// <item>the difference to the MCU placed at x − 1: the seam in the same way (left/right sample columns, offset
/// removed) plus <see cref="DpRowStartColourShare"/> of the size of that offset, times <see cref="DpLeftSeamWeight"/>,
/// except at the start of a row: a shift left in the picture breaks every row there. The colour share matters where
/// nothing above or below pins a stretch of stream down (a band between tall runs of blanks): stream neighbours stay
/// neighbours at any alignment except the pair a row end splits, and the picture's right and left edges often differ
/// mostly in level, which the seam alone would not see. A colour step between neighbours from damage costs it once;
/// such MCUs are usually damaged anyway;</item>
/// <item>at most <see cref="DpCap"/>, so garbage and strong picture edges cost a bounded amount;</item>
/// <item>at the start of a row, where the MCU before is at the end of the row above: the picture's right and left
/// edges usually look different, while two MCUs that were neighbours in the stream look alike when the rows are
/// shifted. The joint is scored by <see cref="DpSamples.RowEndScore"/> (the step across it divided by the texture
/// just inside both edges; the colour level counts fully, as the two edges differ mostly in level). Below
/// <see cref="DpRowStartThreshold"/> it costs <see cref="DpRowStartWeight"/> × (1 − score / threshold) (on top of the
/// cap). On the test files this measure tells row ends from other joints much better than the seam (AUC 0.967
/// against 0.919).</item>
/// </list>
/// Edits come in runs: the first MCU of a run of removals or inserts costs <see cref="DpOpen"/>, each further removed
/// MCU <see cref="DpRemoveEach"/> and each further blank <see cref="DpCap"/> (as much as the worst MCU; the MCU below a
/// blank also costs <see cref="DpCap"/>), so swapping MCUs for blanks never pays. That second part is certain as soon as
/// the blank is inserted, so the blank pays it then (<see cref="DpSearch.BelowBlank"/>) and the MCU below costs nothing
/// for it; a blank under a blank gets it back. A blank in the last row, and a blank at the end where the stream runs
/// out, pays it too, as if there were a row below: otherwise blanks would cost half as much at the bottom, and a path
/// that moves the rest of the picture up a whole row and leaves the missing data's blanks at the end looked cheaper
/// than the one with the blanks where the data was lost. Every finished layout costs the same either way,
/// but charged a row later it made a path that inserts its blanks later look cheaper than one that inserted the same
/// blanks in the right place, and the search dropped the right one before the bill came (photo.JPG with 400 MCUs
/// removed: no edits at all). A run of removals is never directly followed by
/// a run of inserts or the other way round. All costs are in units of the median seam of the stream as it is (each MCU
/// against the one a row earlier). The first row can be edited too, judged by the left seams (which count the colour
/// difference, so the picture's edges show) and the preview, if any, alone: it has nothing above it. Damage in the first
/// row would otherwise only show in the row below, where an edit to undo it already costs a misaligned row.
/// The search ends with the whole stream used: what is left after the last position is removed at the usual price, so
/// a path can't push the picture's last rows off the bottom for free after slipping a row somewhere (before 21 Dec 2026
/// it could, and paths that slipped a row in a damaged band competed with the right one only on the band's edges).
/// The exception is stream decoded after the picture's end marker (the decoder reads past it when the picture runs
/// out of data, <see cref="JpegFile.ContinuedPastEndByte"/>): usually a trailer or the next embedded picture, so
/// removing those MCUs is free anywhere. Neither the MCUs left over nor blanks after the last placed MCU are part of
/// the plan.
///
/// Colour starts (only when asked for): along the final path, every placed MCU has its best colour offsets against the MCU above. Where they
/// change by more than <see cref="DpColourJump"/> levels from the previous MCU's and the next
/// <see cref="DpColourFollow"/> MCUs change by less than <see cref="DpColourSmall"/> each, a colour shift may start.
/// Its fix is the colour estimate against the row above over the MCUs up to the next such place (at most one row's worth), applied if
/// it comes to at least 4 levels (<see cref="FixColourShiftOver"/>). Places where an edit already fixes the colours
/// are left out.
///
/// Each state keeps up to 2 or 6 paths (<see cref="FixAllSpeed"/>): the cheapest ones with different numbers of
/// removed MCUs (and
/// so, at the same y − x, different numbers of blanks). Costs don't depend on that number; it only keeps paths with
/// different edits from being merged into one.
///
/// The cost of placing an MCU depends on what the path has a row above it, which the state doesn't hold. A path is
/// settled when its last edit is at least a row back: then its row above matches its y − x for the whole next row, so
/// two settled paths in the same state have the same future costs and merging them is exact. A path with an edit
/// within the last row can be cheaper so far only because costs it has set up are still to come: with blanks added at
/// the start of a band and as many MCUs removed a little later, the MCUs it put in the row above are shifted against
/// the ones it places now, and the rest of the row pays for that. So settled and unsettled paths are kept apart (one
/// slot more than the speed's count), and an unsettled path never pushes out a state's only settled path. This also
/// keeps the path that stops repeating a pattern of edits that cancel out within each row (dropping it costs a row
/// of mismatch at once and only pays off below), and the path that ends a damaged stretch with the rows lined up
/// against the picture's edges.
///
/// With an embedded preview that registers against the top of the picture (<see cref="FindThumbnail"/>), the stream is
/// cut into runs (between corrupt or probably garbage MCUs, at most a row long), and for each run and each y − x the preview says how well
/// the whole run fits there: the mean, over the run's MCUs, of the difference between the preview's mean levels at x
/// and the MCU's (averaged with its two stream neighbours), after taking away the colour offset that fits the run best
/// at that y − x, Y + ½(Cb + Cr), at most <see cref="DpThumbCap"/> levels per MCU (an MCU the preview doesn't cover counts
/// as the cap). The preview is compared at the same y − x, at whole MCU rows from it up to one preview pixel's worth,
/// and at single MCUs to either side up to one preview pixel's worth (rounded down, so none for a preview whose pixel is
/// narrower than an MCU; rounded up, the whole picture could move an MCU sideways for free), and the best counts: a small preview, registered on a few rows, can't tell rows or columns
/// apart that finely, and only biases the search where its pixels straddle MCUs. Placing an MCU
/// costs <see cref="DpThumbWeight"/> × how much worse its run fits at that y − x than at the run's best one (times the
/// run's length as a share of a row: a short run says little); a blank
/// costs <see cref="DpThumbBlank"/>. Taking the mean over the whole run matters: compared MCU by MCU, the preview's
/// noise (a few levels per MCU) is larger than the seams' unit on a clean photo, and the search then trades seams for
/// small gains on the preview, deleting and inserting MCUs in rows that are not damaged at all.
///
/// Data gaps: where the scan reader skipped lost data (a long run of 0xFF fill bytes or of one repeated byte, or foreign
/// data; <see cref="EntropyData.FillRuns"/>), the picture data stored there is known to be missing. At the stream MCUs
/// next to such a gap (<see cref="DpGapBefore"/> before to <see cref="DpGapAfter"/> after the first MCU decoded from
/// after it) blanks cost only
/// <see cref="DpGapBlank"/> each (no opening cost, no preview term), up to <see cref="GapBlankLimit"/> of them per gap
/// on a path, counted over all its runs (more cost as much as other blanks), and an MCU below such a blank costs
/// <see cref="DpGapBelow"/> instead of the cap (paid with the blank, as above). A path that removed MCUs within the last row gets no cheap blanks:
/// otherwise it could remove intact MCUs just before the gap, place one MCU (so the removals aren't directly followed by
/// inserts) and fill their place with cheap blanks, which on a detailed stretch costs less than placing them (photo.JPG
/// with 8 KiB lost: 180 MCUs removed before the gap, the rows below all out of place). Cheap blanks cost
/// <see cref="DpGapBlank"/>, more than a typical placed MCU, so pushing MCUs out at the bottom
/// with extra blanks doesn't pay, and far less than a blank at the end of the picture, so the blanks for the missing data
/// go where it was lost. The range of y − x reaches back far enough for 1½ times the gap's estimated number of MCUs (its
/// bytes over the bytes per MCU of the rows around it; that varies within a picture) plus a row. Not done for pictures
/// with restart markers, whose decode already accounts for lost data at each marker.
///
/// When the stream runs out before the last position, the path ends there: the positions left are blanks, which cost
/// what blanks at the end cost in the search (<see cref="DpOpen"/>, then the cap each, plus the preview term). Before
/// (until 30 Nov 2026) the path had to reach the last position within the range of y − x, so a picture whose stream was
/// short by more than that (445c3ddc: 16 KiB of fill, ~350 MCUs, range −256) had no path at all and got no edits.
///
/// What is above a position depends on the path, so the DP keeps, per state, a pointer into a shared list of edit
/// records (position, y − x after it, insert or not); the MCU at x − W is found by walking back to the record in effect
/// there. Each record also points further back on its path, so long runs of edits are skipped quickly. The list is
/// compacted every row, keeping the records of every path still in the search completely; the final layout is read
/// from the best path's records, so only the current and the next column of states are kept.
/// </summary>
public sealed partial class JpegDocument
{
    private const float DpCap = 8f;
    private const float DpOpen = 15f;
    private const float DpRemoveEach = 0.5f;
    private const float DpColourWeight = 0.5f;
    private const float DpLeftSeamWeight = 0.5f;
    private const float DpTextureK = 2f;      // seam to the MCU above × (1 + k) / (D / median D + k), see DpSamples.SeamAbove
    private const float DpEditCost = 15f;     // removing a real MCU, or cutting between two real stream MCUs; see DpSamples.RemoveReal (calibrated 14 Dec on bit flips, lost clusters and repeated-byte runs)
    private const float DpRowStartWeight = 8f;      // the most a row start that looks continuous costs (median seams)
    private const float DpRowStartThreshold = 2f;   // RowEndScore below which a row start costs (a ratio, not seams)
    private const float DpRowStartColourShare = 0.5f;
    private const int DpRowsBack = 1;     // y − x down to −1 row (inserts)
    private const int DpRowsAhead = 3;    // y − x up to +3 rows (removals)
    private const int DpMinBack = 256;    // ... but at least this many MCUs (narrow pictures)
    private const int DpMinAhead = 1024;
    private const float DpMinUnit = 0.25f;
    private const long DpMaxStates = 1_500_000_000;
    private const float DpColourJump = 10f;
    private const float DpColourSmall = 6f;
    private const int DpColourFollow = 5;
    private const float DpThumbWeight = 1f;
    private const float DpThumbCap = 16f;   // levels
    private const float DpThumbBlank = 8f;  // levels
    private const int DpThumbMinRun = 8;
    private const float DpThumbGarbage = 0.5f;   // p(garbage) from which an MCU cuts a run of the preview term
    private const float DpGapBlank = 3f;    // a blank where data is known to be missing
    private const float DpGapBelow = 1f;    // the MCU below such a blank
    private const int DpGapBefore = 2;      // stream MCUs before the first one after a gap where its blanks may go
    private const int DpGapAfter = 16;      // ... and after it (the decode needs a few MCUs to get back in step)
    private const int DpGapMaxRuns = 64;    // fill runs looked at, at most
    private const int DpGapExtra = 8;       // cheap blanks at a gap beyond 1½ times its estimate

    /// <summary>Value of <see cref="DpSearch.Lookup"/> (and of the final layout) for a blank inserted at a data gap.</summary>
    private const int GapBlank = -3;

    private const int LayerPlaced = 0, LayerInserted = 1, LayerRemoved = 2;
    private const float NoPath = float.PositiveInfinity;

    /// <summary>
    /// Plans the inserts and removals for the whole picture (see the class remarks). Does not change the document.
    /// <paramref name="progress"/> gets (rows done, rows) once per MCU row of each search (the slower speeds run three,
    /// counted one after the other). Pauses and stops at <see cref="Gate"/>.
    /// </summary>
    /// <param name="colourStarts">Also plan colour fixes where the path shows a colour shift starting.</param>
    /// <param name="useThumbnail">Use an embedded preview if one registers (see the class remarks).</param>
    /// <param name="speed">How thoroughly to search.</param>
    public DpPlan PlanDpFix(Action<int, int>? progress = null, bool colourStarts = false, bool useThumbnail = true,
        FixAllSpeed speed = FixAllSpeed.Fast)
    {
        int perRow = Frame.McusPerRow;
        int positions = Frame.McuCount;
        int streamLength = DataMcuCount();
        if (positions <= perRow || streamLength <= perRow)
            return new DpPlan([], 0);

        // Stream MCUs decoded after the picture's end marker (the decoder read past it because the picture ran out of
        // data, see JpegFile.ContinuedPastEndByte) are free to remove: usually a trailer or the next embedded picture,
        // but the marker may itself be damage, so they may be placed too. More of them than any path could place are
        // left out of the search, so the backward pass, which starts at the stream's end, starts within its range.
        int pastFrom = int.MaxValue;
        if (File.ContinuedPastEndByte is int pastByte)
        {
            pastFrom = 0;
            while (pastFrom < streamLength && (_mcus[pastFrom].BitOffset >> 3) < pastByte)
                pastFrom++;
            streamLength = Math.Min(streamLength, Math.Max(pastFrom, positions + Math.Max(DpRowsAhead * perRow, DpMinAhead)));
        }

        var samples = DpSamples.Build(this, streamLength);
        samples.PastFrom = pastFrom;
        Checkpoint();
        samples.CacheNeighbourSeams(perRow);
        Checkpoint();
        float unit = samples.MedianSeam(perRow);
        samples.EditCost = DpEditCost * unit;
        samples.GarbageP = GarbageModel.Default?.Predict(this);
        Checkpoint();

        var gaps = FindDataGaps(streamLength);
        // Gaps add up: below the second gap the stream is behind by both losses.
        int gapBack = gaps.Count == 0 ? 0 : gaps.Sum(g => g.Mcus * 3 / 2) + perRow;
        var (offMin, offMax) = DpOffsetRange(gapBack);
        if (PerfLog.Enabled)
        {
            PerfLog.Line($"DP: stream {streamLength} MCUs for {positions} positions, y − x {offMin}..{offMax}, " +
                         $"unit {unit:0.00}");
            if (pastFrom < streamLength)
                PerfLog.Line($"DP: stream MCUs from {pastFrom} on were decoded after the end marker (free to remove)");
            foreach (var (index, mcus) in gaps)
                PerfLog.Line($"DP: data gap before stream MCU {index}: about {mcus} MCUs lost, " +
                             $"{GapBlankLimit(mcus, perRow)} cheap blanks");
        }

        (int Limit, int Id)[]? gapAt = null;
        if (gaps.Count > 0)
        {
            gapAt = new (int, int)[streamLength + 1];
            for (int g = 0; g < gaps.Count; g++)
            {
                var (index, mcus) = gaps[g];
                int limit = GapBlankLimit(mcus, perRow);
                for (int y = Math.Max(0, index - DpGapBefore); y <= Math.Min(streamLength, index + DpGapAfter); y++)
                    gapAt[y] = (limit, g + 1);
            }
        }

        var reference = useThumbnail ? FindThumbnail(gapBack) : null;
        Checkpoint();
        var thumbnail = reference == null
            ? null
            : DpThumbnail.Build(this, reference, streamLength, offMin, offMax, samples.Weights, samples.GarbageP);
        Checkpoint();

        int slots = speed == FixAllSpeed.VerySlow ? 5 : 1;
        int passes = speed == FixAllSpeed.Fast ? 1 : 3;
        Action<int, int>? Pass(int pass) =>
            progress == null ? null : (done, rows) => progress(pass * rows + done, passes * rows);
        var dp = new DpSearch(samples, thumbnail, gapAt, slots, perRow, positions, streamLength,
            offMin, offMax, unit, Checkpoint, Pass(0));
        if (PerfLog.Enabled)
            dp.KeepRowCosts();
        var placed = dp.Run(out double searchCost);
        Checkpoint();
        if (PerfLog.Enabled && LogLayout(dp, placed, searchCost, unit) is { } cheaper)
        {
            // Diagnostics: search again, following the cheaper layout to see where its path is dropped.
            PerfLog.Line("DP trace: searching again, following the cheaper layout");
            var traced = new DpSearch(samples, thumbnail, gapAt, slots, perRow, positions,
                streamLength, offMin, offMax, unit, Checkpoint, null);
            traced.Trace(cheaper, PerfLog.Line);
            traced.Run(out _);
            Checkpoint();
        }

        if (speed != FixAllSpeed.Fast)
            placed = TwoPass(dp, placed, samples, thumbnail, gapAt, slots, perRow, positions, streamLength, offMin, offMax,
                unit, Pass(1), Pass(2));

        double cost = dp.LayoutCost(placed, perRow, positions);
        var edits = PlanEdits(placed, dp.First, streamLength);
        List<int> starts = colourStarts ? FindColourStarts(samples, placed, perRow) : [];
        return new DpPlan(MergeSteps(edits, starts, perRow, positions), cost, reference) { Layout = placed };
    }

    /// <summary>The look-ahead's weight: placing an MCU also pays this share of its seams with what the other pass put below and to the right.</summary>
    private const float DpLookAheadWeight = 0.5f;

    /// <summary>
    /// The slower speeds (<see cref="FixAllSpeed"/>): the forward search sees each damaged stretch only from above, and
    /// a wrong turn there (a band that ends a row off, a stair of edits below it) looks fine until rows later. So the
    /// search also runs bottom-up, and each direction gets to see what the other found:
    /// <list type="number">
    /// <item>the backward pass: the same search on the stream reversed and every MCU turned 180°
    /// (<see cref="DpSamples.Mirror"/>, the preview and data gaps translated), starting with the stream's last MCU at the
    /// last position, with its own range of y − x around that, so the two passes together reach twice as far. It records,
    /// for every state, what its best path in that state put below and to the right of it (look-ahead);</item>
    /// <item>the forward pass again, now also paying <see cref="DpLookAheadWeight"/> × the seams (capped) with those
    /// MCUs: where the forward pass would turn a row wrong, the rows below that the backward pass lined up already
    /// disagree with it;</item>
    /// <item>the cheapest layout by <see cref="DpSearch.LayoutCost"/> of joining the guided forward layout, and the plain
    /// forward layout, with the backward one (<see cref="JoinLayouts"/>).</item>
    /// </list>
    /// Tested on the 70-case and two-band test sets (23 Dec 2026): mean layout accuracy 0.985 and 0.976 against 0.977 and
    /// 0.944 for the forward pass alone (0.993 and 0.975 against 0.977 and 0.944 without previews), at about three times
    /// the time.
    /// </summary>
    private int[] TwoPass(DpSearch dp, int[] forward, DpSamples samples, DpThumbnail? thumbnail,
        (int Limit, int Id)[]? gapAt, int slots, int perRow, int positions, int streamLength, int offMin, int offMax,
        float unit, Action<int, int>? backwardProgress, Action<int, int>? guidedProgress)
    {
        // y − x of the backward pass, counted from its own start; it reaches past all the stream decoded after the
        // end marker (free to remove at its start)
        int d = streamLength - positions;
        int mMin = offMin, mMax = offMax;
        if (samples.PastFrom < streamLength)
            mMax = Math.Max(mMax, d - offMin);

        var mirrored = samples.Mirror();
        mirrored.CacheNeighbourSeams(perRow);
        Checkpoint();
        var mirroredThumbnail = thumbnail?.Mirrored(positions, streamLength);
        (int Limit, int Id)[]? mirroredGaps = null;
        if (gapAt != null)
        {
            mirroredGaps = new (int, int)[streamLength + 1];
            for (int y = 0; y <= streamLength; y++)
                mirroredGaps[y] = gapAt[streamLength - y];
        }

        int[] ToOriginal(int[] layout)
        {
            var result = new int[positions];
            for (int x = 0; x < positions; x++)
            {
                int v = layout[positions - 1 - x];
                result[x] = v >= 0 ? streamLength - 1 - v : v;
            }

            return result;
        }

        var backwardSearch = new DpSearch(mirrored, mirroredThumbnail, mirroredGaps, slots, perRow, positions,
            streamLength, mMin, mMax, unit, Checkpoint, backwardProgress)
        {
            RecordMeet = true, MeetOffMin = offMin, MeetSize = offMax - offMin + 1
        };
        var backward = ToOriginal(backwardSearch.Run(out _));
        Checkpoint();
        var guidedSearch = new DpSearch(samples, thumbnail, gapAt, slots, perRow, positions, streamLength, offMin, offMax,
            unit, Checkpoint, guidedProgress)
        {
            MeetBelowIn = backwardSearch.MeetBelowOut, MeetRightIn = backwardSearch.MeetRightOut,
            MeetWeight = DpLookAheadWeight
        };
        var guided = guidedSearch.Run(out _);
        Checkpoint();

        var withGuided = JoinLayouts(dp, guided, backward, perRow, positions);
        var withPlain = JoinLayouts(dp, forward, backward, perRow, positions);
        bool plain = withPlain.Cost < withGuided.Cost;
        var best = plain ? withPlain : withGuided;
        if (PerfLog.Enabled)
        {
            PerfLog.Line($"DP two passes ({(plain ? "plain" : "guided")} forward pass): forward " +
                         $"{best.CostA / unit:0.0}, backward {best.CostB / unit:0.0}, joined {best.CostJoined / unit:0.0} " +
                         $"units: {best.Pick}");
        }

        return best.Layout;
    }

    /// <summary>
    /// The cheapest layout (by <see cref="DpSearch.LayoutCost"/>) made from <paramref name="a"/> and
    /// <paramref name="b"/>: either of them, or a join, the best of
    /// <list type="bullet">
    /// <item>switching between them any number of times, only where both hold the same stream MCU at the same position
    /// (the same search state; two blanks don't count, the layouts can be at different stream MCUs there, and a switch
    /// would then use some MCUs twice), chosen by a two-state DP over the per-position costs;</item>
    /// <item>one switch there, either way: the five best by the per-position costs, checked exactly;</item>
    /// <item>one switch anywhere, the top from one layout and the rest from the other, joined by removals (or nothing),
    /// where the top's stream ends before the rest's begins: needed where the two never agree (two bands, the backward
    /// pass a row off between them). Estimated with the exact cost of two rows after the switch every 16 positions, the
    /// five best refined to the position and checked exactly.</item>
    /// </list>
    /// </summary>
    private static (int[] Layout, double Cost, double CostA, double CostB, double CostJoined, string Pick) JoinLayouts(
        DpSearch dp, int[] a, int[] b, int perRow, int positions)
    {
        var pa = new double[positions];
        var pb = new double[positions];
        double ca = dp.LayoutCost(a, dp.First, positions, pa), cb = dp.LayoutCost(b, dp.First, positions, pb);
        double Increase(double[] p, int x) => p[x] - (x > 0 ? p[x - 1] : 0);

        // any number of switches where both agree: two states (on a, on b) over the positions
        var backA = new bool[positions];   // on a at x: came from b (switched at x)
        var backB = new bool[positions];
        double sa = 0, sb = 0;
        for (int x = 0; x < positions; x++)
        {
            bool same = a[x] >= 0 && a[x] == b[x];   // two blanks can be at different places in the stream
            double na = sa, nb = sb;
            bool fromB = false, fromA = false;
            if (same && sb < na)
            {
                na = sb;
                fromB = true;
            }

            if (same && sa < nb)
            {
                nb = sa;
                fromA = true;
            }

            sa = na + Increase(pa, x);
            sb = nb + Increase(pb, x);
            backA[x] = fromB;
            backB[x] = fromA;
        }

        var joined = new int[positions];
        bool onB = sb < sa;
        for (int x = positions - 1; x >= 0; x--)
        {
            joined[x] = onB ? b[x] : a[x];
            if (onB ? backB[x] : backA[x])
                onB = !onB;
        }

        double cj = dp.LayoutCost(joined, dp.First, positions);

        int[] Switched(int at, bool aFirst)
        {
            var t = new int[positions];
            for (int k = 0; k < positions; k++)
                t[k] = (k < at) == aFirst ? a[k] : b[k];
            return t;
        }

        // one switch where both agree, either way
        var singles = new List<(double Estimate, int X, bool AFirst)>();
        for (int x = 1; x < positions; x++)
        {
            if (a[x] < 0 || a[x] != b[x])
                continue;
            singles.Add((pa[x - 1] + cb - pb[x - 1], x, true));
            singles.Add((pb[x - 1] + ca - pa[x - 1], x, false));
        }

        foreach (var (_, x, aFirst) in singles.OrderBy(t => t.Estimate).Take(5))
        {
            var t = Switched(x, aFirst);
            double ct = dp.LayoutCost(t, dp.First, positions);
            if (ct < cj)
            {
                joined = t;
                cj = ct;
            }
        }

        // one switch anywhere, joined by removals: the top's last stream MCU must come before the rest's first
        var maxA = new int[positions + 1];
        var maxB = new int[positions + 1];
        maxA[0] = maxB[0] = -1;
        for (int k = 0; k < positions; k++)
        {
            maxA[k + 1] = Math.Max(maxA[k], a[k]);
            maxB[k + 1] = Math.Max(maxB[k], b[k]);
        }

        var minA = new int[positions + 1];
        var minB = new int[positions + 1];
        minA[positions] = minB[positions] = int.MaxValue;
        for (int k = positions - 1; k >= 0; k--)
        {
            minA[k] = a[k] >= 0 ? Math.Min(minA[k + 1], a[k]) : minA[k + 1];
            minB[k] = b[k] >= 0 ? Math.Min(minB[k + 1], b[k]) : minB[k + 1];
        }

        var scratch = (int[])a.Clone();
        int window = 2 * perRow;
        double Join(int x, bool aFirst)
        {
            int[] top = aFirst ? a : b, rest = aFirst ? b : a;
            if ((aFirst ? maxA[x] : maxB[x]) >= (aFirst ? minB[x] : minA[x]))
                return double.MaxValue;
            int end = Math.Min(positions, x + window), from = Math.Max(0, x - window - 8);
            Array.Copy(top, from, scratch, from, x - from);
            Array.Copy(rest, x, scratch, x, end - x);
            double[] pTop = aFirst ? pa : pb, pRest = aFirst ? pb : pa;
            double restCost = aFirst ? cb : ca;
            return (x > 0 ? pTop[x - 1] : 0) + dp.LayoutCost(scratch, x, end) + restCost - (end > 0 ? pRest[end - 1] : 0);
        }

        var candidates = new List<(double Cost, int X, bool AFirst)>();
        for (int x = perRow; x < positions; x += 16)
        {
            if (a[x] >= 0 && a[x] == b[x])
                continue;
            foreach (bool aFirst in (ReadOnlySpan<bool>)[true, false])
            {
                double j = Join(x, aFirst);
                if (j < double.MaxValue)
                    candidates.Add((j, x, aFirst));
            }
        }

        double bestJoin = double.MaxValue;
        int joinAt = -1;
        bool joinAFirst = true;
        foreach (var (_, x0, aFirst) in candidates.OrderBy(t => t.Cost).Take(5))
        {
            for (int x = Math.Max(1, x0 - 16); x < Math.Min(positions, x0 + 16); x++)
            {
                double j = Join(x, aFirst);
                if (j < bestJoin)
                {
                    bestJoin = j;
                    joinAt = x;
                    joinAFirst = aFirst;
                }
            }
        }

        if (joinAt >= 0)
        {
            var t = Switched(joinAt, joinAFirst);
            double ct = dp.LayoutCost(t, dp.First, positions);
            if (ct < cj)
            {
                joined = t;
                cj = ct;
            }
        }

        string pick = cj < ca && cj < cb ? "joined" : cb < ca ? "backward" : "forward";
        var layout = pick == "joined" ? joined : pick == "backward" ? b : a;
        return (layout, Math.Min(cj, Math.Min(ca, cb)), ca, cb, cj, pick);
    }

    /// <summary>
    /// Performance log (diagnostics; the plan is not changed): the search's own cost of its path against
    /// <see cref="DpSearch.LayoutCost"/> of the same layout (they should agree); whether moving a band between tall runs
    /// of blanks would give a cheaper layout and, if so, where the search lost that layout's path; and every run of at
    /// least half a row of blanks with the stream MCU after it.
    /// </summary>
    /// <returns>The cheaper layout, if moving bands found one.</returns>
    private int[]? LogLayout(DpSearch dp, int[] placed, double searchCost, float unit)
    {
        double layoutCost = dp.LayoutCost(placed, dp.First, placed.Length);
        PerfLog.Line($"DP: path cost {searchCost / unit:0.0} units in the search, {layoutCost / unit:0.0} as a layout");
        var other = dp.CheaperBandShifts(placed, PerfLog.Line);
        if (!other.AsSpan().SequenceEqual(placed))
        {
            double otherCost = dp.LayoutCost(other, dp.First, other.Length);
            PerfLog.Line($"DP check: that layout costs {otherCost / unit:0.0} units; following it through the search:");
            dp.CompareWithSearch(other, PerfLog.Line);
            LogBlankRuns(dp, other, "DP check:");
        }

        LogBlankRuns(dp, placed, "DP:");
        return other.AsSpan().SequenceEqual(placed) ? null : other;
    }

    private void LogBlankRuns(DpSearch dp, int[] placed, string prefix)
    {
        int perRow = Frame.McusPerRow;
        for (int x = dp.First; x < placed.Length;)
        {
            if (placed[x] >= 0)
            {
                x++;
                continue;
            }

            int start = x, gapBlanks = 0;
            for (; x < placed.Length && placed[x] < 0; x++)
            {
                if (placed[x] == GapBlank)
                    gapBlanks++;
            }

            if (x - start < perRow / 2)
                continue;
            string after = x < placed.Length
                ? $"stream MCU {placed[x]} at row {x / perRow} column {x % perRow} (y − x {placed[x] - x})"
                : "the end";
            PerfLog.Line($"{prefix} {x - start} blanks ({gapBlanks} at a gap) from row {start / perRow} column " +
                         $"{start % perRow}, then {after}");
        }
    }

    /// <summary>
    /// How many blanks are cheap at a data gap whose loss is estimated at <paramref name="mcus"/> MCUs, counted over all
    /// the runs of blanks a path puts there (placing an MCU between runs doesn't start the count again):
    /// 1½ times the estimate plus <see cref="DpGapExtra"/> (the bytes per MCU vary along a picture), but never as much as
    /// half a row more than the estimate. Cheap blanks beyond that would let the search insert a whole extra row there
    /// and push a row of real MCUs out at the bottom of the picture, which costs nothing, instead of placing them.
    /// </summary>
    private static int GapBlankLimit(int mcus, int perRow) =>
        Math.Max(1, Math.Min(mcus * 3 / 2 + DpGapExtra, mcus + perRow / 2));

    /// <summary>
    /// The range of y − x the search covers: <see cref="DpRowsBack"/> rows back to <see cref="DpRowsAhead"/> rows ahead,
    /// but at least <see cref="DpMinBack"/> and <see cref="DpMinAhead"/> MCUs, so a narrow picture can still lose a big
    /// burst of garbage, and back at least <paramref name="gapBack"/> MCUs (data gaps, see the class remarks). Very large
    /// pictures get a narrower range, in the same proportion, to stay within <see cref="DpMaxStates"/>.
    /// </summary>
    private (int Min, int Max) DpOffsetRange(int gapBack = 0)
    {
        int perRow = Frame.McusPerRow;
        int positions = Frame.McuCount;
        int offMin = -Math.Max(Math.Max(DpRowsBack * perRow, DpMinBack), gapBack);
        int offMax = Math.Max(DpRowsAhead * perRow, DpMinAhead);
        if ((long)(positions + 1) * (offMax - offMin + 1) > DpMaxStates)
        {
            int size = (int)(DpMaxStates / (positions + 1));
            if (gapBack > 0)
            {
                int back = -offMin, ahead = offMax;
                offMin = (int)(-(long)size * back / (back + ahead));
            }
            else
            {
                offMin = -size * DpRowsBack / (DpRowsBack + DpRowsAhead);
            }

            offMax = offMin + size - 1;
        }

        return (offMin, offMax);
    }

    /// <summary>
    /// Applies one step of a <see cref="DpPlan"/> (one undo step, or nothing for a colour start that needs no fix).
    /// Returns the DC change per component.
    /// </summary>
    public int[] ApplyDpStep(DpStep step) =>
        step.IsEdit ? AlignAndFixColors(step.Index, step.Shift) : FixColourShiftOver(step.Index, step.ColourEnd);

    /// <summary>
    /// The colour estimate against the row above (as <see cref="AutoFixColors"/>) over the MCUs <paramref name="index"/>..<paramref name="end"/> − 1
    /// instead of one row's worth, applied from <paramref name="index"/> on (one undo step) if it comes to at least
    /// 4 levels. Returns the DC change per component (all zero if nothing was changed).
    /// </summary>
    public int[] FixColourShiftOver(int index, int end)
    {
        if (index < 0 || index >= _mcus.Count)
            throw new ArgumentOutOfRangeException(nameof(index));

        var deltas = EstimateDcShift(index, ColourFixSkips(), Math.Max(1, end - index));
        float levels = 0;
        for (int c = 0; c < deltas.Length; c++)
            levels = Math.Max(levels, Math.Abs(deltas[c]) * _quant[c][0] / 8f);
        if (levels < MinColourShiftLevels)
            return new int[deltas.Length];

        Apply(new DcEdit(index, deltas, "Fix colour shift"));
        return deltas;
    }

    /// <summary>
    /// Places along the final path where a colour shift may start (see the class remarks): the best offsets against the
    /// MCU above change by more than <see cref="DpColourJump"/> levels, then by less than <see cref="DpColourSmall"/>
    /// for each of the next <see cref="DpColourFollow"/> MCUs.
    /// </summary>
    private static List<int> FindColourStarts(DpSamples samples, int[] placed, int perRow)
    {
        int n = placed.Length, components = samples.Weights.Length;
        var offsets = new float[n * components];
        var has = new bool[n];
        Parallel.For(perRow, n, x =>
        {
            int below = placed[x], above = placed[x - perRow];
            if (below < 0 || above < 0)
                return;
            Span<float> o = stackalloc float[components];
            samples.VerticalSeam(below, above, o);
            o.CopyTo(offsets.AsSpan(x * components, components));
            has[x] = true;
        });

        var change = new float[n];
        Span<float> d = stackalloc float[components];
        for (int x = 0; x < n; x++)
        {
            if (x == 0 || !has[x] || !has[x - 1])
            {
                change[x] = float.NaN;
                continue;
            }

            for (int c = 0; c < components; c++)
                d[c] = offsets[x * components + c] - offsets[(x - 1) * components + c];
            change[x] = samples.Size(d);
        }

        var starts = new List<int>();
        for (int x = perRow + 1; x + DpColourFollow < n; x++)
        {
            if (!(change[x] > DpColourJump))
                continue;
            bool steady = true;
            for (int k = 1; k <= DpColourFollow && steady; k++)
                steady = change[x + k] < DpColourSmall;   // false for NaN too
            if (steady)
                starts.Add(x);
        }

        return starts;
    }

    /// <summary>
    /// The edits and the colour starts in the order of their positions. A colour start is estimated over the MCUs up to
    /// the next colour start, at most one row's worth and at least <see cref="DpColourFollow"/> + 1. Colour starts where
    /// an edit fixes the colours (after a removal, or after inserted blanks) are dropped.
    /// </summary>
    private static List<DpStep> MergeSteps(List<DpStep> edits, List<int> starts, int perRow, int positions)
    {
        var editColour = new HashSet<int>(edits.Select(e => e.Index + Math.Max(e.Shift, 0)));
        var steps = new List<DpStep>(edits.Count + starts.Count);
        int e = 0;
        for (int s = 0; s < starts.Count; s++)
        {
            int x = starts[s];
            while (e < edits.Count && edits[e].Index <= x)
                steps.Add(edits[e++]);
            if (editColour.Contains(x))
                continue;
            int end = Math.Min(x + perRow, s + 1 < starts.Count ? starts[s + 1] : positions);
            end = Math.Min(positions, Math.Max(end, x + DpColourFollow + 1));
            steps.Add(new DpStep(x, 0, end));
        }

        while (e < edits.Count)
            steps.Add(edits[e++]);
        return steps;
    }

    /// <summary>
    /// The colour-only search on its own: the biggest colour shift where nothing is misaligned, or null.
    /// The fix is <see cref="AlignAndFixColors"/> with shift 0.
    /// </summary>
    public MisalignmentResult? FindColourShift()
    {
        if (Math.Min(_mcus.Count, Frame.McuCount) <= Frame.McusPerRow)
            return null;
        Checkpoint();
        return FindColourShift(new BoundaryRows(this, 0, _mcus.Count));
    }

    /// <summary>
    /// Turns the stream index placed at every position (−1 for a blank) into edits, in order. Blanks after the last
    /// placed MCU and stream MCUs after it are left out. Positions before <paramref name="first"/> are as decoded.
    /// </summary>
    /// <summary>
    /// Data gaps in the stream (see the class remarks): per stretch of lost data (runs that follow each other directly
    /// count as one), the stream index of the first MCU decoded from after it and the estimated number of MCUs lost
    /// there. Empty for pictures with restart markers, whose decode already puts the data after a gap in place.
    /// </summary>
    private List<(int Index, int Mcus)> FindDataGaps(int streamLength)
    {
        var gaps = new List<(int Index, int Mcus)>();
        var entropy = File.Entropy;
        if (entropy.RestartMarkers.Count > 0)
            return gaps;
        int perRow = Frame.McusPerRow;
        var runs = entropy.FillRuns
            .GroupBy(r => r.ByteIndex)
            .Select(g => (ByteIndex: g.Key, Length: g.Sum(r => r.Length)))
            .Take(DpGapMaxRuns);
        foreach (var run in runs)
        {
            long bit = (long)run.ByteIndex * 8;
            int index = -1;
            for (int y = 0; y < streamLength; y++)
            {
                var entry = _mcus[y];
                if (!entry.IsInserted && entry.BitOffset >= bit)
                {
                    index = y;
                    break;
                }
            }

            if (index < 0)
                continue;
            long bits = 0;
            int count = 0;
            for (int y = Math.Max(0, index - perRow); y < Math.Min(streamLength, index + perRow); y++)
            {
                var entry = _mcus[y];
                if (entry.IsInserted || entry.Status == McuStatus.Corrupt || entry.BitLength <= 0)
                    continue;
                bits += entry.BitLength;
                count++;
            }

            if (count == 0)
                continue;
            double bytesPerMcu = Math.Max(1.0, bits / 8.0 / count);
            gaps.Add((index, (int)Math.Ceiling(run.Length / bytesPerMcu)));
        }

        return gaps;
    }

    private static List<DpStep> PlanEdits(int[] placed, int first, int streamLength)
    {
        var edits = new List<DpStep>();
        int lastPlaced = placed.Length - 1;
        while (lastPlaced >= 0 && placed[lastPlaced] < 0)
            lastPlaced--;

        int expected = first;
        for (int x = first; x <= lastPlaced;)
        {
            int s = placed[x];
            if (s < 0)
            {
                int run = 0;
                while (placed[x + run] < 0)
                    run++;
                edits.Add(new DpStep(x, run));
                x += run;
                continue;
            }

            if (s > expected)
                edits.Add(new DpStep(x, expected - s));
            expected = s + 1;
            x++;
        }

        return edits;
    }

    /// <summary>The sample rows and columns along the edges of every stream MCU, per component.</summary>
    private sealed class DpSamples
    {
        private DpSamples(int count, int[] rowLength, int[] columnLength, float[] weights)
        {
            Count = count;
            RowLength = rowLength;
            ColumnLength = columnLength;
            Weights = weights;
            RowStride = rowLength.Sum();
            ColumnStride = columnLength.Sum();
            Top = new float[(long)count * RowStride];
            Bottom = new float[(long)count * RowStride];
            Top2 = new float[(long)count * RowStride];
            Bottom2 = new float[(long)count * RowStride];
            Left = new float[(long)count * ColumnStride];
            Right = new float[(long)count * ColumnStride];
            Left2 = new float[(long)count * ColumnStride];
            Right2 = new float[(long)count * ColumnStride];
        }

        public int Count { get; }

        public int[] RowLength { get; }

        public int[] ColumnLength { get; }

        public float[] Weights { get; }

        public int RowStride { get; }

        public int ColumnStride { get; }

        public float[] Top { get; }

        public float[] Bottom { get; }

        /// <summary>The row one sample inside the top / bottom edge (for <see cref="TextureAcross"/>).</summary>
        public float[] Top2 { get; }

        public float[] Bottom2 { get; }

        public float[] Left { get; }

        public float[] Right { get; }

        /// <summary>The column one sample inside the left / right edge (for <see cref="RowEndScore"/>).</summary>
        public float[] Left2 { get; }

        public float[] Right2 { get; }

        /// <summary>
        /// How much the joint between <paramref name="left"/> (on the left) and <paramref name="right"/> looks like the
        /// end of a row and the start of the next: the mean step across the joint divided by (the mean step one sample
        /// inside both edges + 2), Y + ½(Cb + Cr). Real neighbours score about 0.5 (95 % below 0.9), row ends about 4.4.
        /// The colour level counts fully: a picture's right and left edges differ mostly in level.
        /// </summary>
        public float RowEndScore(int right, int left)
        {
            long ri = (long)right * ColumnStride, li = (long)left * ColumnStride;
            double step = 0, inside = 0;
            for (int c = 0; c < ColumnLength.Length; c++)
            {
                int len = ColumnLength[c];
                double st = 0, ins = 0;
                for (int j = 0; j < len; j++)
                {
                    float l0 = Left[ri + j], l1 = Left2[ri + j], r0 = Right[li + j], r1 = Right2[li + j];
                    st += Math.Abs(l0 - r0);
                    ins += Math.Abs(l0 - l1) + Math.Abs(r0 - r1);
                }
                step += Weights[c] * st / len;
                inside += Weights[c] * ins / len;
                ri += len;
                li += len;
            }
            return (float)(step / (inside + 2));
        }

        public static DpSamples Build(JpegDocument document, int count)
        {
            var components = document.Frame.Components;
            int n = components.Count;
            var rowLength = new int[n];
            var columnLength = new int[n];
            var weights = new float[n];
            for (int c = 0; c < n; c++)
            {
                rowLength[c] = components[c].H * 8;
                columnLength[c] = components[c].V * 8;
                weights[c] = c == 0 ? 1f : 0.5f;
            }

            var result = new DpSamples(count, rowLength, columnLength, weights);
            Parallel.For(0, count, () => new float[document._samplesPerMcu], (i, _, buffer) =>
            {
                document.EntrySamples(document._mcus[i], buffer);
                int row = i * result.RowStride, column = i * result.ColumnStride;
                for (int c = 0; c < n; c++)
                {
                    int plane = document._planeOffset[c], width = rowLength[c], height = columnLength[c];
                    int last = plane + (height - 1) * width;
                    for (int x = 0; x < width; x++)
                    {
                        result.Top[row + x] = buffer[plane + x];
                        result.Bottom[row + x] = buffer[last + x];
                        result.Top2[row + x] = height > 1 ? buffer[plane + width + x] : buffer[plane + x];
                        result.Bottom2[row + x] = height > 1 ? buffer[last - width + x] : buffer[last + x];
                    }

                    for (int y = 0; y < height; y++)
                    {
                        result.Left[column + y] = buffer[plane + y * width];
                        result.Right[column + y] = buffer[plane + y * width + width - 1];
                        result.Left2[column + y] = buffer[plane + y * width + 1];
                        result.Right2[column + y] = buffer[plane + y * width + width - 2];
                    }

                    row += width;
                    column += height;
                }

                return buffer;
            }, _ => { });

            return result;
        }

        /// <summary>Stream MCUs <see cref="PastFrom"/> ≤ y &lt; <see cref="PastTo"/> were decoded after the
        /// picture's end marker (see <see cref="JpegFile.ContinuedPastEndByte"/>): removing them costs nothing.</summary>
        public int PastFrom { get; set; } = int.MaxValue;

        public int PastTo { get; set; } = int.MaxValue;

        public bool PastEnd(int y) => y >= PastFrom && y < PastTo;

        /// <summary>
        /// The stream reversed and every MCU turned 180° (top and bottom, left and right swapped and reversed), for the
        /// backward pass (see <see cref="JpegDocument.TwoPass"/>). Garbage probabilities and the MCUs after the end marker
        /// go with their MCUs. The neighbour seams are not cached; call <see cref="CacheNeighbourSeams"/>.
        /// </summary>
        public DpSamples Mirror()
        {
            var m = new DpSamples(Count, RowLength, ColumnLength, Weights);
            void Reverse(float[] from, float[] to, int stride, int[] lengths)
            {
                Parallel.For(0, Count, i =>
                {
                    long a = (long)i * stride, b = (long)(Count - 1 - i) * stride;
                    foreach (int len in lengths)
                    {
                        for (int j = 0; j < len; j++)
                            to[b + j] = from[a + len - 1 - j];
                        a += len;
                        b += len;
                    }
                });
            }

            Reverse(Top, m.Bottom, RowStride, RowLength);
            Reverse(Bottom, m.Top, RowStride, RowLength);
            Reverse(Top2, m.Bottom2, RowStride, RowLength);
            Reverse(Bottom2, m.Top2, RowStride, RowLength);
            Reverse(Left, m.Right, ColumnStride, ColumnLength);
            Reverse(Right, m.Left, ColumnStride, ColumnLength);
            Reverse(Left2, m.Right2, ColumnStride, ColumnLength);
            Reverse(Right2, m.Left2, ColumnStride, ColumnLength);
            if (GarbageP != null)
            {
                m.GarbageP = new float[Count];
                for (int y = 0; y < Count; y++)
                    m.GarbageP[y] = Garbage(Count - 1 - y);
            }

            m.EditCost = EditCost;
            if (PastFrom < Count)
            {
                m.PastFrom = 0;
                m.PastTo = Count - PastFrom;
            }

            return m;
        }

        /// <summary>
        /// Computes, once per stream MCU, its seams to the MCU a row earlier in the stream (as the MCU above) and to the
        /// MCU before it (as its left neighbour). Paths without recent edits need exactly these, so most seams the
        /// search asks for become lookups.
        /// </summary>
        public void CacheNeighbourSeams(int perRow)
        {
            _textureMedian = MedianTexture(perRow);
            int n = Weights.Length;
            var below = new float[Count];
            var belowOffsets = new float[Count * n];
            var beside = new float[Count];
            var besideOffsets = new float[Count * n];
            Parallel.For(1, Count, y =>
            {
                Span<float> offsets = stackalloc float[n];
                if (y >= perRow)
                {
                    below[y] = SeamAbove(y, y - perRow, offsets);
                    offsets.CopyTo(belowOffsets.AsSpan(y * n, n));
                }

                beside[y] = Seam(Left, (long)y * ColumnStride, Right, (long)(y - 1) * ColumnStride, ColumnLength, offsets);
                offsets.CopyTo(besideOffsets.AsSpan(y * n, n));
            });
            _cachePerRow = perRow;
            _below = below;
            _belowOffsets = belowOffsets;
            _beside = beside;
            _besideOffsets = besideOffsets;
        }

        private int _cachePerRow;
        private float[]? _below, _belowOffsets, _beside, _besideOffsets;

        /// <summary>Probability per stream MCU that it is garbage (<see cref="GarbageModel"/>), or null without a model.</summary>
        public float[]? GarbageP;

        /// <summary>What an edit costs on top of its opening/per-MCU price where it touches real MCUs (<see cref="DpEditCost"/> × unit).</summary>
        public float EditCost;

        private float Garbage(int y) => GarbageP == null || y < 0 || y >= GarbageP.Length ? 0 : GarbageP[y];

        /// <summary>
        /// Extra cost of removing stream MCU <paramref name="y"/>: <see cref="EditCost"/> × (1 − p(garbage)). Removing
        /// garbage is as cheap as before; removing an MCU that looks like real picture data is expensive.
        /// </summary>
        public float RemoveReal(int y) => GarbageP == null || y < 0 ? 0 : EditCost * (1 - Garbage(y));

        /// <summary>
        /// Extra cost of a run of blanks between stream MCUs <paramref name="left"/> and <paramref name="right"/>:
        /// <see cref="EditCost"/> × (1 − the larger p(garbage) of the two). Cutting between two real neighbours is
        /// expensive anywhere, row ends included; next to garbage (where data was destroyed) it is not.
        /// </summary>
        public float CutJoint(int left, int right) =>
            GarbageP == null || left < 0 ? 0 : EditCost * (1 - Math.Max(Garbage(left), Garbage(right)));

        /// <summary>Seam between the top of <paramref name="below"/> and the bottom of <paramref name="above"/>; the best offsets go to <paramref name="offsets"/>.</summary>
        public float VerticalSeam(int below, int above, Span<float> offsets)
        {
            if (_below != null && above == below - _cachePerRow && above >= 0)
            {
                int n = Weights.Length;
                _belowOffsets.AsSpan(below * n, n).CopyTo(offsets);
                return _below[below];
            }

            return SeamAbove(below, above, offsets);
        }

        private float _textureMedian = 1;

        /// <summary>
        /// The seam between the top of <paramref name="below"/> and the bottom of <paramref name="above"/>, scaled by the
        /// texture across it: × (1 + k) / (D / median D + k), k = <see cref="DpTextureK"/>, D =
        /// <see cref="TextureAcross"/>, the median taken over the stream as it is (each MCU against the one a row
        /// earlier). Across busy texture even the right MCU has a large seam, so a large seam there says little and
        /// costs less; across a flat edge a large seam clearly rules the MCU out and costs more. The steps one sample
        /// inside each edge measure that better than the range of the edge rows (which an edge running along the
        /// seam inflates).
        /// </summary>
        private float SeamAbove(int below, int above, Span<float> offsets)
        {
            float seam = Seam(Top, (long)below * RowStride, Bottom, (long)above * RowStride, RowLength, offsets);
            return seam * (1 + DpTextureK) / (TextureAcross(below, above) / _textureMedian + DpTextureK);
        }

        /// <summary>
        /// Texture across the joint between the top of <paramref name="below"/> and the bottom of
        /// <paramref name="above"/>: the mean step from each edge row to the row one sample inside it, both MCUs,
        /// Y + ½(Cb + Cr).
        /// </summary>
        private float TextureAcross(int below, int above)
        {
            long bi = (long)below * RowStride, ai = (long)above * RowStride;
            double texture = 0;
            for (int c = 0; c < RowLength.Length; c++)
            {
                int len = RowLength[c];
                double v = 0;
                for (int j = 0; j < len; j++)
                    v += Math.Abs(Top[bi + j] - Top2[bi + j]) + Math.Abs(Bottom[ai + j] - Bottom2[ai + j]);
                texture += Weights[c] * v / len;
                bi += len;
                ai += len;
            }

            return (float)texture;
        }

        /// <summary>Median of <see cref="TextureAcross"/> over (up to about 4000 of) the stream's MCUs against the one a row earlier; at least 0.5.</summary>
        private float MedianTexture(int perRow)
        {
            var values = new List<float>();
            int step = Math.Max(1, (Count - perRow) / 4000);
            for (int y = perRow; y < Count; y += step)
                values.Add(TextureAcross(y, y - perRow));
            if (values.Count == 0)
                return 1;
            values.Sort();
            return Math.Max(0.5f, values[values.Count / 2]);
        }

        /// <summary>Seam between the left of <paramref name="right"/> and the right of <paramref name="left"/>.</summary>
        public float HorizontalSeam(int right, int left, Span<float> offsets)
        {
            if (_beside != null && left == right - 1 && left >= 0)
            {
                int n = Weights.Length;
                _besideOffsets.AsSpan(right * n, n).CopyTo(offsets);
                return _beside[right];
            }

            return Seam(Left, (long)right * ColumnStride, Right, (long)left * ColumnStride, ColumnLength, offsets);
        }

        private static readonly bool UseVectors = Vector256.IsHardwareAccelerated;

        /// <summary>
        /// Per component: the differences a − b, their median (the best offset) and the mean absolute difference from
        /// it; Y + ½(Cb + Cr). The differences are sorted in place (the sum doesn't depend on the order), with a fixed
        /// sorting network for 8, 16 or 32 samples.
        /// </summary>
        private float Seam(float[] a, long ai, float[] b, long bi, int[] lengths, Span<float> offsets)
        {
            Span<float> d = stackalloc float[64];
            float sum = 0;
            for (int c = 0; c < lengths.Length; c++)
            {
                int len = lengths[c];
                var part = d[..len];
                int i = 0;
                if (UseVectors)
                {
                    for (; i + 8 <= len; i += 8)
                    {
                        var difference = Vector256.Create(new ReadOnlySpan<float>(a, (int)(ai + i), 8)) -
                                         Vector256.Create(new ReadOnlySpan<float>(b, (int)(bi + i), 8));
                        difference.CopyTo(part[i..]);
                    }
                }

                for (; i < len; i++)
                    part[i] = a[ai + i] - b[bi + i];
                SortSmall(part);
                float median = 0.5f * (part[(len - 1) / 2] + part[len / 2]);
                float r = 0;
                i = 0;
                if (UseVectors)
                {
                    var m = Vector256.Create(median);
                    var total = Vector256<float>.Zero;
                    for (; i + 8 <= len; i += 8)
                        total += Vector256.Abs(Vector256.Create((ReadOnlySpan<float>)part.Slice(i, 8)) - m);
                    r = Vector256.Sum(total);
                }

                for (; i < len; i++)
                    r += Math.Abs(part[i] - median);
                offsets[c] = median;
                sum += Weights[c] * r / len;
                ai += len;
                bi += len;
            }

            return sum;
        }

        private static void SortSmall(Span<float> values)
        {
            switch (values.Length)
            {
                case 8:
                    SortByNetwork(values, Network8);
                    break;
                case 16:
                    SortByNetwork(values, Network16);
                    break;
                case 32:
                    SortByNetwork(values, Network32);
                    break;
                default:
                    values.Sort();
                    break;
            }
        }

        /// <summary>Sorts with a list of compare-exchange pairs (index, index), in order.</summary>
        private static void SortByNetwork(Span<float> values, ReadOnlySpan<byte> network)
        {
            for (int k = 0; k < network.Length; k += 2)
            {
                int i = network[k], j = network[k + 1];
                float x = values[i], y = values[j];
                values[i] = Math.Min(x, y);
                values[j] = Math.Max(x, y);
            }
        }

        // Batcher's odd-even merge sort networks.
        private static ReadOnlySpan<byte> Network8 =>
        [
            0, 1, 2, 3, 0, 2, 1, 3, 1, 2, 4, 5, 6, 7, 4, 6, 5, 7, 5, 6, 0, 4, 2, 6, 2, 4, 1, 5, 3, 7, 3, 5, 1, 2, 3,
            4, 5, 6
        ];

        private static ReadOnlySpan<byte> Network16 =>
        [
            0, 1, 2, 3, 0, 2, 1, 3, 1, 2, 4, 5, 6, 7, 4, 6, 5, 7, 5, 6, 0, 4, 2, 6, 2, 4, 1, 5, 3, 7, 3, 5, 1, 2, 3,
            4, 5, 6, 8, 9, 10, 11, 8, 10, 9, 11, 9, 10, 12, 13, 14, 15, 12, 14, 13, 15, 13, 14, 8, 12, 10, 14, 10,
            12, 9, 13, 11, 15, 11, 13, 9, 10, 11, 12, 13, 14, 0, 8, 4, 12, 4, 8, 2, 10, 6, 14, 6, 10, 2, 4, 6, 8,
            10, 12, 1, 9, 5, 13, 5, 9, 3, 11, 7, 15, 7, 11, 3, 5, 7, 9, 11, 13, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
            12, 13, 14
        ];

        private static ReadOnlySpan<byte> Network32 =>
        [
            0, 1, 2, 3, 0, 2, 1, 3, 1, 2, 4, 5, 6, 7, 4, 6, 5, 7, 5, 6, 0, 4, 2, 6, 2, 4, 1, 5, 3, 7, 3, 5, 1, 2, 3,
            4, 5, 6, 8, 9, 10, 11, 8, 10, 9, 11, 9, 10, 12, 13, 14, 15, 12, 14, 13, 15, 13, 14, 8, 12, 10, 14, 10,
            12, 9, 13, 11, 15, 11, 13, 9, 10, 11, 12, 13, 14, 0, 8, 4, 12, 4, 8, 2, 10, 6, 14, 6, 10, 2, 4, 6, 8,
            10, 12, 1, 9, 5, 13, 5, 9, 3, 11, 7, 15, 7, 11, 3, 5, 7, 9, 11, 13, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11,
            12, 13, 14, 16, 17, 18, 19, 16, 18, 17, 19, 17, 18, 20, 21, 22, 23, 20, 22, 21, 23, 21, 22, 16, 20, 18,
            22, 18, 20, 17, 21, 19, 23, 19, 21, 17, 18, 19, 20, 21, 22, 24, 25, 26, 27, 24, 26, 25, 27, 25, 26, 28,
            29, 30, 31, 28, 30, 29, 31, 29, 30, 24, 28, 26, 30, 26, 28, 25, 29, 27, 31, 27, 29, 25, 26, 27, 28, 29,
            30, 16, 24, 20, 28, 20, 24, 18, 26, 22, 30, 22, 26, 18, 20, 22, 24, 26, 28, 17, 25, 21, 29, 21, 25, 19,
            27, 23, 31, 23, 27, 19, 21, 23, 25, 27, 29, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 0,
            16, 8, 24, 8, 16, 4, 20, 12, 28, 12, 20, 4, 8, 12, 16, 20, 24, 2, 18, 10, 26, 10, 18, 6, 22, 14, 30, 14,
            22, 6, 10, 14, 18, 22, 26, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 1, 17, 9, 25, 9, 17, 5,
            21, 13, 29, 13, 21, 5, 9, 13, 17, 21, 25, 3, 19, 11, 27, 11, 19, 7, 23, 15, 31, 15, 23, 7, 11, 15, 19,
            23, 27, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13,
            14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30
        ];

        public float Size(ReadOnlySpan<float> offsets)
        {
            float s = 0;
            for (int c = 0; c < Weights.Length; c++)
                s += Weights[c] * Math.Abs(offsets[c]);
            return s;
        }

        /// <summary>
        /// How different MCU <paramref name="right"/> is from MCU <paramref name="left"/> as its left neighbour: the
        /// seam plus <see cref="DpRowStartColourShare"/> of the size of the colour offset.
        /// </summary>
        public float NeighbourDifference(int right, int left, Span<float> offsets) =>
            HorizontalSeam(right, left, offsets) + DpRowStartColourShare * Size(offsets);

        /// <summary>Median vertical seam of the stream as it is (every 7th MCU against the one a row earlier).</summary>
        public float MedianSeam(int perRow)
        {
            Span<float> offsets = stackalloc float[Weights.Length];
            var seams = new List<float>();
            for (int y = perRow; y < Count; y += 7)
                seams.Add(VerticalSeam(y, y - perRow, offsets));
            if (seams.Count == 0)
                return 1f;
            seams.Sort();
            return Math.Max(DpMinUnit, seams[seams.Count / 2]);
        }
    }

    /// <summary>
    /// One column of DP states (all y − x for one x), for each of the three layers. Each state k holds up to
    /// <see cref="Slots"/> paths with different numbers of removed MCUs or settledness, cheapest first, at the indices
    /// k · Slots .. k · Slots + Slots − 1; unused ones cost <see cref="NoPath"/> and come last.
    /// </summary>
    private sealed class DpColumn
    {
        public DpColumn(int size, int slots, int components)
        {
            Slots = slots;
            Components = components;
            int paths = size * slots;
            for (int l = 0; l < 3; l++)
            {
                Cost[l] = new float[paths];
                Node[l] = new int[paths];
                LastPlaced[l] = new int[paths];
                Removed[l] = new int[paths];
                Offsets[l] = new float[paths * components];
                HasOffsets[l] = new bool[paths];
                Settled[l] = new bool[paths];
                PendingOffset[l] = new int[paths];
                PendingGap[l] = new int[paths];
            }
        }

        public int Slots { get; }

        public int Components { get; }

        public float[][] Cost { get; } = new float[3][];

        /// <summary>Last edit record on the path (−1: none).</summary>
        public int[][] Node { get; } = new int[3][];

        /// <summary>Stream index of the MCU at the previous position (−1: a blank).</summary>
        public int[][] LastPlaced { get; } = new int[3][];

        /// <summary>MCUs removed so far on the path.</summary>
        public int[][] Removed { get; } = new int[3][];

        /// <summary>Best colour offsets of the MCU at the previous position.</summary>
        public float[][] Offsets { get; } = new float[3][];

        public bool[][] HasOffsets { get; } = new bool[3][];

        /// <summary>The path's last edit is at least a row back (see the class remarks).</summary>
        public bool[][] Settled { get; } = new bool[3][];

        /// <summary>
        /// An edit at this column whose record is not made yet (<see cref="NoPending"/>: none): its y − x after the
        /// edit. Records are made only for the paths that survive the column (see <see cref="DpSearch.Steps"/>), since
        /// most removals and inserts are dropped again at once; <see cref="Node"/> is then the record before it.
        /// </summary>
        public int[][] PendingOffset { get; } = new int[3][];

        /// <summary>For a pending edit: −1 a removal, 0 an insert, else an insert at that data gap (its id).</summary>
        public int[][] PendingGap { get; } = new int[3][];

        public const int NoPending = int.MinValue;

        public void Clear()
        {
            for (int l = 0; l < 3; l++)
                Array.Fill(Cost[l], NoPath);
        }

        /// <summary>Copies every path to <paramref name="to"/> (same size).</summary>
        public void CopyTo(DpColumn to)
        {
            for (int l = 0; l < 3; l++)
            {
                Cost[l].CopyTo(to.Cost[l], 0);
                Node[l].CopyTo(to.Node[l], 0);
                LastPlaced[l].CopyTo(to.LastPlaced[l], 0);
                Removed[l].CopyTo(to.Removed[l], 0);
                Offsets[l].CopyTo(to.Offsets[l], 0);
                HasOffsets[l].CopyTo(to.HasOffsets[l], 0);
                Settled[l].CopyTo(to.Settled[l], 0);
                PendingOffset[l].CopyTo(to.PendingOffset[l], 0);
                PendingGap[l].CopyTo(to.PendingGap[l], 0);
            }
        }

        /// <summary>
        /// Makes room for a path costing <paramref name="cost"/> with <paramref name="removed"/> removed MCUs in state
        /// <paramref name="k"/> of <paramref name="layer"/>, if it is among the cheapest with different numbers of
        /// removed MCUs or different settledness (a dearer path with the same number and settledness is dropped). When
        /// the state is full, the dearest path gives way, except that an unsettled path never pushes out the state's
        /// only settled one (see the class remarks). Returns its index with cost, number and settledness set, or −1;
        /// the caller fills in the rest. Paths stay sorted by cost.
        /// </summary>
        public int Admit(int layer, int k, float cost, int removed, bool settled)
        {
            var costs = Cost[layer];
            var counts = Removed[layer];
            var flags = Settled[layer];
            int start = k * Slots, end = start + Slots;
            for (int i = start; i < end && costs[i] < NoPath; i++)
            {
                if (counts[i] != removed || flags[i] != settled)
                    continue;
                if (cost >= costs[i])
                    return -1;
                Drop(layer, i, end);
                break;
            }

            int victim = end - 1;
            if (!settled && costs[victim] < NoPath && flags[victim])
            {
                int others = 0;
                for (int i = start; i < victim; i++)
                {
                    if (flags[i])
                        others++;
                }

                if (others == 0)
                    victim--;
            }

            if (victim < start || cost >= costs[victim])
                return -1;
            if (costs[victim] < NoPath)
                Drop(layer, victim, end);

            int at = end - 1;
            while (at > start && costs[at - 1] > cost)
            {
                Move(layer, at - 1, at);
                at--;
            }

            costs[at] = cost;
            counts[at] = removed;
            flags[at] = settled;
            return at;
        }

        /// <summary>Removes the path at <paramref name="i"/>, moving the dearer ones up.</summary>
        private void Drop(int layer, int i, int end)
        {
            for (int j = i; j < end - 1; j++)
                Move(layer, j + 1, j);
            Cost[layer][end - 1] = NoPath;
        }

        private void Move(int layer, int from, int to)
        {
            Cost[layer][to] = Cost[layer][from];
            Node[layer][to] = Node[layer][from];
            LastPlaced[layer][to] = LastPlaced[layer][from];
            Removed[layer][to] = Removed[layer][from];
            HasOffsets[layer][to] = HasOffsets[layer][from];
            Settled[layer][to] = Settled[layer][from];
            PendingOffset[layer][to] = PendingOffset[layer][from];
            PendingGap[layer][to] = PendingGap[layer][from];
            Array.Copy(Offsets[layer], from * Components, Offsets[layer], to * Components, Components);
        }
    }

    private struct DpNode
    {
        public int Position; // of the edit; for a run of inserts, of its last insert
        public int Count;    // inserts in the run (consecutive positions up to Position); 0 for a removal
        public int Offset;   // y − x after this edit
        public int Parent;

        /// <summary>
        /// An earlier record on the same path (skew-binary jump pointer), so <see cref="DpSearch.Lookup"/> can skip
        /// over many edits at once: a path through a damaged stretch can have dozens of edits within one row.
        /// </summary>
        public int Jump;

        public int Depth;    // records before this one on the path
        public bool Insert;
        public bool Gap;      // a cheap insert at a data gap
        public int GapId;     // the data gap of the last cheap insert on the path up to here (0: none)
        public int GapCount;  // cheap inserts at that gap on the path up to here
    }

    /// <summary>
    /// The preview term of the search (see the class remarks): what the preview expects at every position, every stream
    /// MCU's mean levels averaged with its stream neighbours, and per run of the stream and y − x the colour offset that
    /// fits the run best there (the median difference between the preview and the run's MCUs).
    /// </summary>
    private sealed class DpThumbnail
    {
        private readonly ThumbnailReference _reference;
        private readonly int[] _run;         // run of every stream MCU
        private readonly float[] _worse;     // run · size + y − x − offMin: how much worse the run fits there than at its best
        private readonly int _offMin;
        private readonly int _size;
        private int _mirrorPositions, _mirrorStream;   // set when used upside down (Mirrored)

        /// <summary>
        /// The same term for the backward pass (positions and stream reversed, see <see cref="JpegDocument.TwoPass"/>):
        /// it translates the backward pass's positions and stream MCUs back.
        /// </summary>
        public DpThumbnail Mirrored(int positions, int streamLength)
        {
            var m = (DpThumbnail)MemberwiseClone();
            m._mirrorPositions = positions;
            m._mirrorStream = streamLength;
            return m;
        }

        private DpThumbnail(ThumbnailReference reference, int[] run, float[] worse, int offMin, int size)
        {
            _reference = reference;
            _run = run;
            _worse = worse;
            _offMin = offMin;
            _size = size;
        }

        /// <summary>
        /// Runs: the stream is cut at every row's worth of MCUs and before and after every MCU that is corrupt, holds no
        /// picture data or is probably garbage (<see cref="DpThumbGarbage"/>); a piece shorter than
        /// <see cref="DpThumbMinRun"/> joins the one before it unless such an MCU lies between them. Garbage that decodes
        /// without an error has to cut a run too: the MCUs after it belong at another y − x than those before it, and
        /// scored as one run, their right place would be charged for the part before the garbage.
        /// </summary>
        public static DpThumbnail Build(JpegDocument document, ThumbnailReference reference, int streamLength, int offMin,
            int offMax, float[] weights, float[]? garbage)
        {
            int n = reference.Components;
            int perRow = document.Frame.McusPerRow;
            int positions = reference.Inside.Length;
            var raw = document.McuMeans(streamLength);
            var means = new float[raw.Length];
            for (int y = 0; y < streamLength; y++)
            {
                int before = Math.Max(0, y - 1), after = Math.Min(streamLength - 1, y + 1);
                for (int c = 0; c < n; c++)
                    means[y * n + c] = (raw[before * n + c] + raw[y * n + c] + raw[after * n + c]) / 3;
            }

            var cut = new bool[streamLength + 1];
            var hard = new bool[streamLength + 1];
            cut[0] = hard[0] = true;
            for (int y = 0; y < streamLength; y += perRow)
                cut[y] = true;
            for (int y = 0; y < streamLength; y++)
            {
                var entry = document._mcus[y];
                bool likelyGarbage = garbage != null && y < garbage.Length && garbage[y] >= DpThumbGarbage;
                if (entry.Status == McuStatus.Corrupt || !HasPictureData(entry) || likelyGarbage)
                    cut[y] = hard[y] = cut[y + 1] = hard[y + 1] = true;
            }

            var starts = new List<int>();
            for (int y = 0; y < streamLength; y++)
            {
                if (!cut[y])
                    continue;
                int end = y + 1;
                while (end < streamLength && !cut[end])
                    end++;
                if (starts.Count == 0 || end - y >= DpThumbMinRun || hard[y])
                    starts.Add(y);
            }

            starts.Add(streamLength);
            int runs = starts.Count - 1, size = offMax - offMin + 1, longest = 0;
            var run = new int[streamLength];
            for (int r = 0; r < runs; r++)
            {
                longest = Math.Max(longest, starts[r + 1] - starts[r]);
                for (int y = starts[r]; y < starts[r + 1]; y++)
                    run[y] = r;
            }

            var expected = reference.Expected;
            var inside = reference.Inside;
            int rows = Math.Max(1, (int)Math.Ceiling(1 / (reference.Scale * document.Frame.McuHeight)));
            int columns = (int)Math.Floor(1 / (reference.Scale * document.Frame.McuWidth));
            var worse = new float[(long)runs * size];
            Parallel.For(0, runs,
                () => (Values: new float[longest], Fit: new float[size], Offset: new float[n], Near: new float[size]),
                (r, _, scratch) =>
            {
                var (values, fit, offset, near) = scratch;
                int first = starts[r], end = starts[r + 1], length = end - first;
                for (int k = 0; k < size; k++)
                {
                    int off = k + offMin;
                    for (int c = 0; c < n; c++)
                    {
                        int count = 0;
                        for (int y = first; y < end; y++)
                        {
                            int x = y - off;
                            if (x >= 0 && x < positions && inside[x])
                                values[count++] = expected[x * n + c] - means[y * n + c];
                        }

                        offset[c] = count == 0 ? 0 : Median(values.AsSpan(0, count));
                    }

                    float sum = 0;
                    for (int y = first; y < end; y++)
                    {
                        int x = y - off;
                        if (x < 0 || x >= positions || !inside[x])
                        {
                            sum += DpThumbCap;
                            continue;
                        }

                        float d = 0;
                        for (int c = 0; c < n; c++)
                            d += weights[c] * Math.Abs(expected[x * n + c] - means[y * n + c] - offset[c]);
                        sum += Math.Min(d, DpThumbCap);
                    }

                    fit[k] = sum / length;
                }

                // Best over the columns to either side first, then over the rows above and below that.
                for (int k = 0; k < size; k++)
                {
                    float f = fit[k];
                    for (int column = 1; column <= columns; column++)
                    {
                        if (k - column >= 0)
                            f = Math.Min(f, fit[k - column]);
                        if (k + column < size)
                            f = Math.Min(f, fit[k + column]);
                    }

                    near[k] = f;
                }

                long at = (long)r * size;
                float best = float.MaxValue;
                for (int k = 0; k < size; k++)
                {
                    float f = near[k];
                    for (int row = 1; row <= rows; row++)
                    {
                        int step = row * perRow;
                        if (k - step >= 0)
                            f = Math.Min(f, near[k - step]);
                        if (k + step < size)
                            f = Math.Min(f, near[k + step]);
                    }

                    worse[at + k] = f;
                    best = Math.Min(best, f);
                }

                // A short run says little: among so many y − x, some wrong ones fit it better by chance.
                float weight = Math.Min(1, (float)length / perRow);
                for (int k = 0; k < size; k++)
                    worse[at + k] = weight * (worse[at + k] - best);
                return scratch;
            }, _ => { });

            return new DpThumbnail(reference, run, worse, offMin, size);
        }

        /// <summary>Preview cost of placing stream MCU <paramref name="y"/> at position <paramref name="x"/>.</summary>
        public float Place(int x, int y)
        {
            if (_mirrorPositions > 0)
            {
                x = _mirrorPositions - 1 - x;
                y = _mirrorStream - 1 - y;
            }

            if (!_reference.Inside[x])
                return 0;
            int k = y - x - _offMin;
            if (k < 0 || k >= _size)
                return DpThumbWeight * DpThumbCap;
            return DpThumbWeight * _worse[(long)_run[y] * _size + k];
        }

        /// <summary>Preview cost of a blank at position <paramref name="x"/>.</summary>
        public float Blank(int x) => BlankAt(_mirrorPositions > 0 ? _mirrorPositions - 1 - x : x);

        private float BlankAt(int x) =>
            x >= 0 && x < _reference.Inside.Length && _reference.Inside[x] ? DpThumbWeight * DpThumbBlank : 0;
    }

    /// <param name="gapAt">
    /// Per stream index (up to the stream length): if Limit is not 0, blanks inserted before that MCU fill data gap Id,
    /// and up to Limit of them at that gap on a path are cheap (<see cref="GapBlankLimit"/>).
    /// </param>
    private sealed class DpSearch(
        DpSamples samples, DpThumbnail? thumbnail, (int Limit, int Id)[]? gapAt, int slotCount, int perRow, int positions,
        int streamLength, int offMin, int offMax, float unit, Action checkpoint, Action<int, int>? progress)
    {
        private readonly int _size = offMax - offMin + 1;

        /// <summary>First position the search may change (the start: the first row can be edited too).</summary>
        public int First { get; } = 0;

        // Look-ahead between the two passes (see JpegDocument.TwoPass). Recording (RecordMeet): at every column, for
        // every state, what this run's best path in that state put at the other direction's x + W (below) and x + 1
        // (right), stored per state of the other direction (x = positions − this column, y − x = (S − P) − this
        // y − x, index y − x − MeetOffMin of MeetSize), as differences from y + W and y + 1 (short.MinValue: none or a
        // blank). Using (MeetBelowIn, MeetRightIn): placing y at x also pays MeetWeight × the seams (capped) with those
        // MCUs, or with y + W and y + 1 where nothing was recorded.

        /// <summary>Record the look-ahead for a run in the other direction (into <see cref="MeetBelowOut"/>, <see cref="MeetRightOut"/>).</summary>
        public bool RecordMeet { get; init; }

        public int MeetOffMin { get; init; }

        public int MeetSize { get; init; }

        public short[]? MeetBelowOut { get; private set; }

        public short[]? MeetRightOut { get; private set; }

        /// <summary>Look-ahead recorded by a run in the other direction, or null.</summary>
        public short[]? MeetBelowIn { get; init; }

        public short[]? MeetRightIn { get; init; }

        public float MeetWeight { get; init; }

        /// <summary>Records the look-ahead of column <paramref name="m"/> (see <see cref="RecordMeet"/>).</summary>
        private void RecordMeetColumn(DpColumn col, int m)
        {
            if (MeetBelowOut == null)
            {
                MeetBelowOut = new short[(long)(positions + 1) * MeetSize];
                MeetRightOut = new short[(long)(positions + 1) * MeetSize];
                Array.Fill(MeetBelowOut, short.MinValue);
                Array.Fill(MeetRightOut, short.MinValue);
            }

            int slots = col.Slots, d0 = streamLength - positions;
            int x = positions - m;   // the other direction's position
            for (int k = 0; k < _size; k++)
            {
                float best = NoPath;
                int node = -2;
                for (int l = 0; l < 3; l++)
                {
                    for (int i = k * slots; i < (k + 1) * slots; i++)
                    {
                        float c = col.Cost[l][i];
                        if (c >= NoPath)
                            break;
                        if (c < best)
                        {
                            best = c;
                            node = col.Node[l][i];
                        }
                    }
                }

                if (node == -2)
                    continue;
                int ko = d0 - (k + offMin) - MeetOffMin;   // the other direction's state index
                if (ko < 0 || ko >= MeetSize)
                    continue;
                int y = x + ko + MeetOffMin;
                long at = (long)x * MeetSize + ko;
                int qb = m - 1 - perRow, qr = m - 2;
                if (qb >= 0)
                {
                    int v = Lookup(node, qb);
                    if (v >= 0)
                        MeetBelowOut[at] = (short)Math.Clamp(streamLength - 1 - v - (y + perRow), -32000, 32000);
                }

                if (qr >= 0 && x % perRow != perRow - 1)
                {
                    int v = Lookup(node, qr);
                    if (v >= 0)
                        MeetRightOut![at] = (short)Math.Clamp(streamLength - 1 - v - (y + 1), -32000, 32000);
                }
            }
        }

        /// <summary>The look-ahead term for placing stream MCU <paramref name="y"/> at <paramref name="x"/> in state <paramref name="k"/> (see <see cref="MeetBelowIn"/>).</summary>
        private float LookAhead(int x, int y, int k, Span<float> offsets)
        {
            long at = (long)x * _size + k;
            float look = 0;
            short below = MeetBelowIn![at];
            // nothing recorded for the meeting state (outside the other run's range, or it put a blank there): assume
            // the stream continues unedited (y + W below, y + 1 to the right)
            int b = below == short.MinValue ? y + perRow : y + perRow + below;
            if (x + perRow < positions && b >= 0 && b < streamLength)
                look += samples.VerticalSeam(b, y, offsets);
            if (x % perRow != perRow - 1)
            {
                short right = MeetRightIn![at];
                int r = right == short.MinValue ? y + 1 : y + 1 + right;
                if (r >= 0 && r < streamLength)
                    look += DpLeftSeamWeight * samples.NeighbourDifference(r, y, offsets);
            }

            return MeetWeight * Math.Min(look, _cap);
        }

        private float[]? _leftoverReal;   // per stream MCU: the removal price of it and every later one (see Leftover)
        private int[]? _leftoverCount;    // ... and how many of them were not decoded after the end marker

        /// <summary>
        /// What leaving stream MCUs <paramref name="from"/>.. unused at the end costs: the same as removing them (the
        /// search ends at the last position with the whole stream used), except MCUs decoded after the picture's end
        /// marker, which are free (<see cref="DpSamples.PastEnd"/>).
        /// </summary>
        private float Leftover(int from)
        {
            if (from >= streamLength)
                return 0;
            if (_leftoverReal == null)
            {
                var real = new float[streamLength + 1];
                var count = new int[streamLength + 1];
                for (int y = streamLength - 1; y >= 0; y--)
                {
                    bool past = samples.PastEnd(y);
                    real[y] = real[y + 1] + (past ? 0 : samples.RemoveReal(y));
                    count[y] = count[y + 1] + (past ? 0 : 1);
                }

                _leftoverReal = real;
                _leftoverCount = count;
            }

            int f = Math.Max(0, from), n = _leftoverCount![f];
            return n == 0 ? 0 : _open + _removeEach * (n - 1) + _leftoverReal[f];
        }
        private readonly int _components = samples.Weights.Length;
        private readonly float _cap = DpCap * unit;
        /// <summary>What a row start costs whose joint to the end of the row above has <paramref name="score"/>
        /// (<see cref="DpSamples.RowEndScore"/>): nothing at or above <see cref="DpRowStartThreshold"/>, up to
        /// <see cref="DpRowStartWeight"/> below it.</summary>
        private float RowStartCost(float score) =>
            score >= DpRowStartThreshold ? 0 : DpRowStartWeight * unit * (1 - score / DpRowStartThreshold);
        private readonly float _open = DpOpen * unit;
        private readonly float _removeEach = DpRemoveEach * unit;
        private readonly float _gapBlank = DpGapBlank * unit;
        private readonly float _gapBelow = DpGapBelow * unit;
        private DpNode[] _nodes = new DpNode[1 << 16];
        private int[] _compactMap = [];
        private int _compactAt;          // compact when there are this many records (twice what the last one kept)
        private int _nodeCount;

        // Place costs of the column being worked on, per layer and state.
        private int _finishedNode = -1;   // last edit record of the cheapest path that ran out of stream (see Run)
        private float[][]? _rowCosts;     // diagnostics: cheapest cost per state at every row start (see RecordRowCosts)
        private long _tInserts;           // performance log: time spent on inserts in Steps
        private int[]? _traceLayout;      // diagnostics: a layout followed through the search (see Trace)
        private double[]? _tracePrefix;
        private Action<string>? _traceLog;
        private int _traceScan, _traceY, _traceLines;
        private double _traceLogged = double.NaN;
        private float[][] _placeCost = [];
        private int[][] _above = [];   // per path: what is a row above the current position (Lookup), −2 in the first row
        private float[][] _placeOffsets = [];
        private bool[][] _placeHasOffsets = [];

        /// <param name="gapId">For a cheap insert at a data gap, the gap's id; 0 otherwise.</param>
        private int NewNode(int position, int offset, int parent, bool insert, int gapId = 0)
        {
            if (_nodeCount == _nodes.Length)
                Array.Resize(ref _nodes, _nodes.Length * 2);

            // An insert right after an insert of the same kind extends that run: one record for the whole run, so a
            // band of blanks doesn't cost a record per blank (the old run's record may still be used by other paths).
            int previous = parent, count = insert ? 1 : 0;
            if (insert && parent >= 0 && _nodes[parent].Insert && _nodes[parent].Position == position - 1 &&
                _nodes[parent].Gap == (gapId != 0))
            {
                count = _nodes[parent].Count + 1;
                parent = _nodes[parent].Parent;
            }

            int jump = parent, depth = 0;
            if (parent >= 0)
            {
                depth = _nodes[parent].Depth + 1;
                int j1 = _nodes[parent].Jump, j2 = j1 >= 0 ? _nodes[j1].Jump : -1;
                if (j2 >= 0 && _nodes[parent].Depth - _nodes[j1].Depth == _nodes[j1].Depth - _nodes[j2].Depth)
                    jump = j2;
            }

            // The count of cheap blanks at a gap carries along the path through other edits.
            int countId = previous >= 0 ? _nodes[previous].GapId : 0;
            int gapCount = previous >= 0 ? _nodes[previous].GapCount : 0;
            if (gapId != 0)
            {
                if (countId != gapId)
                    (countId, gapCount) = (gapId, 0);
                gapCount++;
            }

            _nodes[_nodeCount] = new DpNode
            {
                Position = position, Count = count, Offset = offset, Parent = parent, Jump = jump, Depth = depth,
                Insert = insert, Gap = gapId != 0, GapId = countId, GapCount = gapCount,
            };
            return _nodeCount++;
        }

        /// <summary>
        /// Stream index of the MCU at position <paramref name="q"/> on the path ending in record <paramref name="node"/>,
        /// −1 for a blank, <see cref="GapBlank"/> for a blank at a data gap.
        /// </summary>
        private int Lookup(int node, int q)
        {
            while (node >= 0 && Start(node) > q)
            {
                int jump = _nodes[node].Jump;
                node = jump >= 0 && Start(jump) > q ? jump : _nodes[node].Parent;
            }

            if (node < 0)
                return q;
            if (_nodes[node].Insert && q <= _nodes[node].Position)
                return _nodes[node].Gap ? GapBlank : -1;
            return q + _nodes[node].Offset;
        }

        /// <summary>First position of record <paramref name="node"/> (of a run of inserts, its first insert).</summary>
        private int Start(int node) => _nodes[node].Position - Math.Max(0, _nodes[node].Count - 1);

        /// <summary>
        /// Returns the stream index at every position (−1 for a blank, <see cref="GapBlank"/> for a blank at a data gap);
        /// positions before <see cref="First"/> are unchanged.
        /// </summary>
        public int[] Run(out double cost)
        {
            int size = _size, slots = slotCount + 1;   // one more: see the class remarks on settled paths
            var cur = new DpColumn(size, slots, _components);
            var next = new DpColumn(size, slots, _components);
            cur.Clear();
            next.Clear();
            _placeCost = new float[3][];
            _placeOffsets = new float[3][];
            _placeHasOffsets = new bool[3][];
            _above = new int[3][];
            for (int l = 0; l < 3; l++)
            {
                _above[l] = new int[size * slots];
                _placeCost[l] = new float[size * slots];
                _placeOffsets[l] = new float[size * slots * _components];
                _placeHasOffsets[l] = new bool[size * slots];
            }

            int start = -offMin * slots;
            cur.Cost[LayerPlaced][start] = 0;
            cur.Node[LayerPlaced][start] = -1;
            cur.LastPlaced[LayerPlaced][start] = First - 1;
            cur.Removed[LayerPlaced][start] = 0;
            cur.HasOffsets[LayerPlaced][start] = false;

            int rows = (positions + perRow - 1) / perRow;
            // Paths that ran out of stream before the last position (see the class remarks): the cheapest one so far
            // (its cost, where it ended, its last edit record). trailing[x]: the blanks from x to the end.
            var trailing = new float[positions + 1];
            for (int x = positions - 1; x >= 0; x--)
                trailing[x] = trailing[x + 1] + _cap + (thumbnail?.Blank(x) ?? 0);
            float finishedCost = NoPath;
            int finishedAt = -1;
            _finishedNode = -1;

            // Performance log: time per part of a column, and how many states and paths are alive at row starts.
            long tRemovals = 0, tPlaceCosts = 0, tSteps = 0, tCompact = 0, liveStates = 0, livePaths = 0;
            int rowsCounted = 0, maxStates = 0;
            _tInserts = 0;
            for (int x = First; x <= positions; x++)
            {
                if (x % perRow == 0 && x < positions)
                {
                    RecordRowCosts(cur, x);
                    if (PerfLog.Enabled)
                    {
                        var (states, paths) = CountLive(cur);
                        liveStates += states;
                        livePaths += paths;
                        maxStates = Math.Max(maxStates, states);
                        rowsCounted++;
                    }
                }

                if (RecordMeet)
                    RecordMeetColumn(cur, x);
                if (_traceLayout != null && x < positions)
                    TraceAt(cur, x);
                long t0 = Stopwatch.GetTimestamp();
                Removals(cur, x);
                tRemovals += Stopwatch.GetTimestamp() - t0;
                if (x == positions)
                    break;

                // Paths whose stream has run out: they end here, with blanks up to the last position.
                int kEnd = streamLength - x - offMin;
                if (kEnd >= 0 && kEnd < size)
                {
                    for (int l = 0; l < 3; l++)
                    {
                        for (int i = kEnd * slots; i < (kEnd + 1) * slots; i++)
                        {
                            float c = cur.Cost[l][i];
                            if (c >= NoPath)
                                break;
                            // the trailing blanks also pay for the positions below them (BelowBlank); those under
                            // another trailing blank get it back, so it counts once per column
                            c += trailing[x] + (l == LayerInserted ? 0 : _open - _cap) + _cap * Math.Min(perRow, positions - x)
                                 - PaidUnder(cur.Node[l][i], x);
                            if (c >= finishedCost)
                                continue;
                            finishedCost = c;
                            finishedAt = x;
                            _finishedNode = cur.Node[l][i];
                        }
                    }
                }

                long t1 = Stopwatch.GetTimestamp();
                PlaceCosts(cur, x);
                long t2 = Stopwatch.GetTimestamp();
                next.Clear();
                Steps(cur, next, x);
                long t3 = Stopwatch.GetTimestamp();
                tPlaceCosts += t2 - t1;
                tSteps += t3 - t2;
                (cur, next) = (next, cur);

                if ((x + 1) % perRow == 0)
                {
                    long t4 = Stopwatch.GetTimestamp();
                    if (_nodeCount >= _compactAt)
                    {
                        Compact([cur]);
                        _compactAt = Math.Max(1 << 20, 2 * _nodeCount);
                    }
                    tCompact += Stopwatch.GetTimestamp() - t4;
                    checkpoint();
                    progress?.Invoke((x + 1) / perRow, rows);
                }
            }

            if (PerfLog.Enabled)
            {
                PerfLog.Add("DP search: removals", Stopwatch.GetElapsedTime(0, tRemovals));
                PerfLog.Add("DP search: place costs", Stopwatch.GetElapsedTime(0, tPlaceCosts));
                PerfLog.Add("DP search: inserts", Stopwatch.GetElapsedTime(0, _tInserts));
                PerfLog.Add("DP search: placements", Stopwatch.GetElapsedTime(0, tSteps - _tInserts));
                PerfLog.Add("DP search: compact", Stopwatch.GetElapsedTime(0, tCompact));
                PerfLog.Line($"DP search: {size} states × {slots} slots × 3 layers per column; at row starts on average " +
                             $"{liveStates / Math.Max(1, rowsCounted)} states alive (most {maxStates}), " +
                             $"{livePaths / Math.Max(1, rowsCounted)} paths; {_nodeCount} edit records after the last compaction");
            }

            int bestNode = -1, bestLayer = -1;
            float best = NoPath;
            for (int l = 0; l < 3; l++)
            {
                for (int i = 0; i < size * slots; i++)
                {
                    float c = cur.Cost[l][i];
                    if (c < NoPath)
                        c += Leftover(positions + i / slots + offMin);
                    if (c < best)
                    {
                        best = c;
                        bestNode = cur.Node[l][i];
                        bestLayer = l;
                    }
                }
            }

            var placed = new int[positions];
            for (int i = 0; i < First; i++)
                placed[i] = i;
            if (finishedAt >= 0 && finishedCost < best)
            {
                cost = finishedCost;
                for (int i = First; i < positions; i++)
                    placed[i] = i < finishedAt ? Lookup(_finishedNode, i) : -1;
                return placed;
            }

            cost = best;
            for (int i = First; i < positions; i++)
                placed[i] = bestLayer < 0 ? (i < streamLength ? i : -1) : Lookup(bestNode, i);
            return placed;
        }

        /// <summary>
        /// Runs of removals within column <paramref name="x"/> (also after the last position: the stream left over is
        /// removed, at the same price). Removing an MCU decoded after the picture's end marker is free.
        /// </summary>
        private void Removals(DpColumn col, int x)
        {
            int slots = col.Slots;
            for (int k = 1; k < _size; k++)
            {
                int y = x + k + offMin;
                if (y > streamLength)
                    break;
                foreach (int source in (ReadOnlySpan<int>)[LayerPlaced, LayerRemoved])
                {
                    float step = samples.PastEnd(y - 1)
                        ? 0
                        : (source == LayerPlaced ? _open : _removeEach) + samples.RemoveReal(y - 1);
                    for (int i = (k - 1) * slots; i < k * slots; i++)
                    {
                        float c = col.Cost[source][i];
                        if (c >= NoPath)
                            break;
                        int at = col.Admit(LayerRemoved, k, c + step, col.Removed[source][i] + 1, false);
                        if (at < 0)
                            continue;
                        // Removals at the same position: only the last one matters for lookups. A removed path's
                        // node is still the record before its removals (pending, see DpColumn.PendingOffset).
                        col.Node[LayerRemoved][at] = col.Node[source][i];
                        col.PendingOffset[LayerRemoved][at] = k + offMin;
                        col.PendingGap[LayerRemoved][at] = -1;
                        col.LastPlaced[LayerRemoved][at] = col.LastPlaced[source][i];
                        col.HasOffsets[LayerRemoved][at] = col.HasOffsets[source][i];
                        Array.Copy(col.Offsets[source], i * _components, col.Offsets[LayerRemoved], at * _components,
                            _components);
                    }
                }
            }
        }

        /// <summary>Cost of placing the next stream MCU at <paramref name="x"/> after every path of the column (in parallel).</summary>
        private void PlaceCosts(DpColumn col, int x)
        {
            int slots = col.Slots;
            Parallel.For(0, (_size + 15) / 16, chunk =>
            {
                Span<float> offsets = stackalloc float[_components];
                Span<float> leftOffsets = stackalloc float[_components];
                Span<float> change = stackalloc float[_components];
                Span<float> lookOffsets = stackalloc float[_components];
                int from = chunk * 16, to = Math.Min(_size, from + 16);
                for (int k = from; k < to; k++)
                {
                    int y = x + k + offMin;
                    float thumb = thumbnail != null && y >= 0 && y < streamLength ? thumbnail.Place(x, y) : 0;
                    int previousAbove = -2, previousLeft = -2;
                    float seam = 0, left = 0;
                    for (int l = 0; l < 3; l++)
                    {
                        for (int i = k * slots; i < (k + 1) * slots; i++)
                        {
                            _placeCost[l][i] = NoPath;
                            if (col.Cost[l][i] >= NoPath)
                                break;
                            _above[l][i] = x < perRow ? -2 : Lookup(col.Node[l][i], x - perRow);
                            if (y < 0 || y >= streamLength)
                                continue;

                            if (x < perRow)
                            {
                                // First row: nothing above; the left seam and the preview, if any, decide.
                                int before = col.LastPlaced[l][i];
                                float firstRow = x > 0 && before >= 0
                                    ? DpLeftSeamWeight * samples.NeighbourDifference(y, before, leftOffsets)
                                    : 0;
                                _placeCost[l][i] = Math.Min(firstRow, _cap) + thumb;
                                _placeHasOffsets[l][i] = false;
                                continue;
                            }

                            int above = _above[l][i];
                            var placeOffsets = _placeOffsets[l].AsSpan(i * _components, _components);
                            var lastOffsets = col.Offsets[l].AsSpan(i * _components, _components);
                            if (above < 0)
                            {
                                // the blank above paid for this position when it was inserted (see BelowBlank)
                                _placeCost[l][i] = thumb;
                                _placeHasOffsets[l][i] = col.HasOffsets[l][i];
                                lastOffsets.CopyTo(placeOffsets);
                                continue;
                            }

                            if (above != previousAbove)
                            {
                                seam = samples.VerticalSeam(y, above, offsets);
                                previousAbove = above;
                            }

                            float size = samples.Size(offsets), colour = size;
                            if (col.HasOffsets[l][i])
                            {
                                for (int c = 0; c < _components; c++)
                                    change[c] = offsets[c] - lastOffsets[c];
                                colour = Math.Min(colour, samples.Size(change));
                            }

                            float c1 = seam + DpColourWeight * colour;
                            int leftIndex = col.LastPlaced[l][i];
                            bool rowStart = x % perRow == 0;
                            if (leftIndex >= 0 && leftIndex != previousLeft)
                            {
                                left = samples.NeighbourDifference(y, leftIndex, leftOffsets);
                                previousLeft = leftIndex;
                            }

                            if (!rowStart && leftIndex >= 0)
                                c1 += DpLeftSeamWeight * left;
                            c1 = Math.Min(c1, _cap);
                            if (rowStart && leftIndex >= 0)
                                c1 += RowStartCost(samples.RowEndScore(y, leftIndex));
                            if (MeetBelowIn != null)
                                c1 += LookAhead(x, y, k, lookOffsets);

                            _placeCost[l][i] = c1 + thumb;
                            _placeHasOffsets[l][i] = true;
                            offsets.CopyTo(placeOffsets);
                        }
                    }
                }
            });
        }

        /// <summary>Inserts (from column x to x + 1, one lower y − x) and placements (same y − x).</summary>
        /// <summary>
        /// What a blank at position <paramref name="x"/> pays, when it is inserted, for the position a row below it: an
        /// MCU there costs the cap under a blank (<see cref="DpGapBelow"/> under a cheap blank at a data gap), and that
        /// cost is certain from the moment the blank is inserted, so it is charged then and the MCU below costs nothing
        /// for it. A blank in the last row pays it too (see the class remarks). Charged later, it would make a path that inserts its blanks
        /// later look cheaper than one that inserted the same blanks earlier, until the bill came a row on (see the
        /// class remarks).
        /// </summary>
        private float BelowBlank(int x, bool gap) => gap ? _gapBelow : _cap;

        /// <summary>
        /// What the position a row above paid for this one, if it is a blank (<paramref name="above"/> from
        /// <see cref="Lookup"/>): given back when a blank goes here, since no MCU is placed under that blank.
        /// </summary>
        private float PaidFor(int above) => above == GapBlank ? _gapBelow : above == -1 ? _cap : 0;

        /// <summary>
        /// What the path ending in record <paramref name="node"/> paid in advance, with its blanks at positions
        /// x − W .. x − 1, for the positions a row below them: given back when the path ends at <paramref name="x"/>,
        /// since the positions from x on are blanks at the end (<see cref="BelowBlank"/>).
        /// </summary>
        private float PaidUnder(int node, int x)
        {
            int lo = x - perRow, hi = Math.Min(x - 1, positions - 1 - perRow);
            float sum = 0;
            for (; node >= 0 && _nodes[node].Position >= lo; node = _nodes[node].Parent)
            {
                if (!_nodes[node].Insert)
                    continue;
                int a = Math.Max(Start(node), lo), b = Math.Min(_nodes[node].Position, hi);
                if (b >= a)
                    sum += (b - a + 1) * (_nodes[node].Gap ? _gapBelow : _cap);
            }

            return sum;
        }

        /// <summary>
        /// Whether the path ending in record <paramref name="node"/> removed MCUs within the row before position
        /// <paramref name="x"/> (looking back past its inserts).
        /// </summary>
        private bool RemovedWithinRow(int node, int x)
        {
            for (; node >= 0 && _nodes[node].Position > x - perRow; node = _nodes[node].Parent)
            {
                if (!_nodes[node].Insert)
                    return true;
            }

            return false;
        }

        private void Steps(DpColumn col, DpColumn nextCol, int x)
        {
            int slots = col.Slots;
            float blank = thumbnail?.Blank(x) ?? 0;
            long tStart = Stopwatch.GetTimestamp();
            // Inserts: state k goes to k − 1 only, so the states can be done in parallel; their records are made
            // below, for the paths that survive.
            Parallel.For(0, (_size + 15) / 16, chunk =>
            {
                int to = Math.Min(_size, chunk * 16 + 16);
                for (int k = Math.Max(1, chunk * 16); k < to; k++)
                {
                    int off = k + offMin, y = x + off;
                    if (y < 0 || y > streamLength)
                        continue;
                    var (gapLimit, gapId) = gapAt?[y] ?? (0, 0);
                    foreach (int source in (ReadOnlySpan<int>)[LayerPlaced, LayerInserted])
                    {
                        for (int i = k * slots; i < (k + 1) * slots; i++)
                        {
                            float c = col.Cost[source][i];
                            if (c >= NoPath)
                                break;
                            int last = col.Node[source][i];
                            int used = last >= 0 && _nodes[last].GapId == gapId ? _nodes[last].GapCount : 0;
                            // blanks for MCUs the path itself removed within the last row are not lost data
                            bool gap = gapLimit > 0 && used < gapLimit && !RemovedWithinRow(last, x);
                            float step = (gap ? _gapBlank : (source == LayerPlaced ? _open : _cap) + blank)
                                + BelowBlank(x, gap) - PaidFor(_above[source][i])
                                + (source == LayerPlaced && !gap ? samples.CutJoint(y - 1, y) : 0);
                            int at = nextCol.Admit(LayerInserted, k - 1, c + step, col.Removed[source][i], false);
                            if (at < 0)
                                continue;
                            nextCol.Node[LayerInserted][at] = last;
                            nextCol.PendingOffset[LayerInserted][at] = off - 1;
                            nextCol.PendingGap[LayerInserted][at] = gap ? gapId : 0;
                            nextCol.HasOffsets[LayerInserted][at] = false;
                            nextCol.LastPlaced[LayerInserted][at] = -1;
                        }
                    }
                }
            });

            _tInserts += Stopwatch.GetTimestamp() - tStart;

            // Placements stay in their state, so the states can be done in parallel.
            Parallel.For(0, (_size + 15) / 16, chunk =>
            {
                int to = Math.Min(_size, chunk * 16 + 16);
                for (int k = chunk * 16; k < to; k++)
                {
                    int y = x + k + offMin;
                    if (y < 0 || y >= streamLength)
                        continue;
                    for (int l = 0; l < 3; l++)
                    {
                        for (int i = k * slots; i < (k + 1) * slots; i++)
                        {
                            if (col.Cost[l][i] >= NoPath)
                                break;
                            float place = _placeCost[l][i];
                            if (place >= NoPath)
                                continue;
                            int node = col.Node[l][i];
                            bool removed = l == LayerRemoved;   // its removals at x are still pending
                            bool settled = !removed && (node < 0 || _nodes[node].Position <= x + 1 - perRow);
                            int at = nextCol.Admit(LayerPlaced, k, col.Cost[l][i] + place, col.Removed[l][i], settled);
                            if (at < 0)
                                continue;
                            nextCol.Node[LayerPlaced][at] = node;
                            nextCol.PendingOffset[LayerPlaced][at] = removed ? col.PendingOffset[l][i] : DpColumn.NoPending;
                            nextCol.PendingGap[LayerPlaced][at] = col.PendingGap[l][i];
                            nextCol.HasOffsets[LayerPlaced][at] = _placeHasOffsets[l][i];
                            nextCol.LastPlaced[LayerPlaced][at] = y;
                            Array.Copy(_placeOffsets[l], i * _components, nextCol.Offsets[LayerPlaced],
                                at * _components, _components);
                        }
                    }
                }
            });

            // Records for the edits of the paths that survived this column (in state order, so a record always comes
            // after its parent).
            foreach (int l in (ReadOnlySpan<int>)[LayerPlaced, LayerInserted])
            {
                var costs = nextCol.Cost[l];
                var pending = nextCol.PendingOffset[l];
                for (int i = 0; i < costs.Length; i++)
                {
                    if (costs[i] >= NoPath || pending[i] == DpColumn.NoPending)
                        continue;
                    int gap = nextCol.PendingGap[l][i];
                    nextCol.Node[l][i] = NewNode(x, pending[i], nextCol.Node[l][i], gap >= 0, Math.Max(0, gap));
                    pending[i] = DpColumn.NoPending;
                }
            }
        }

        /// <summary>
        /// The exact cost of a finished layout (stream index per position, −1 for a blank) over the positions
        /// <paramref name="from"/>..<paramref name="to"/> − 1, with the same terms as the search. The state of the path
        /// (previous MCU, its colour offsets) is rebuilt from the few positions before <paramref name="from"/>.
        /// <paramref name="prefix"/>, if given, gets the cost so far after every position.
        /// </summary>
        public double LayoutCost(int[] placed, int from, int to, double[]? prefix = null)
        {
            from = Math.Max(from, First);
            int start = Math.Max(First, from - 4);
            Span<float> offsets = stackalloc float[_components];
            Span<float> leftOffsets = stackalloc float[_components];
            Span<float> last = stackalloc float[_components];
            Span<float> change = stackalloc float[_components];
            bool hasLast = false;
            int left = First - 1, previous = First - 1, blanksInRun = 0;
            if (start > First)
            {
                left = placed[start - 1];
                for (int x = start - 1; x >= 0; x--)
                {
                    if (placed[x] >= 0)
                    {
                        previous = placed[x];
                        break;
                    }
                }

                for (int x = start - 1; x >= First && placed[x] < 0; x--)
                    blanksInRun++;
            }

            double total = 0;
            for (int x = start; x < to; x++)
            {
                int s = placed[x];
                float c = 0;
                int aboveBlank = x >= perRow ? placed[x - perRow] : -2;
                if (s == GapBlank)
                {
                    c = _gapBlank + BelowBlank(x, true) - PaidFor(aboveBlank);
                    blanksInRun++;
                    hasLast = false;
                    left = -1;
                }
                else if (s < 0)
                {
                    c = blanksInRun == 0 ? _open + samples.CutJoint(previous, previous + 1) : _cap;
                    c += thumbnail?.Blank(x) ?? 0;
                    c += BelowBlank(x, false) - PaidFor(aboveBlank);
                    blanksInRun++;
                    hasLast = false;
                    left = -1;
                }
                else
                {
                    blanksInRun = 0;
                    int removed = 0;   // MCUs decoded after the end marker are removed for free
                    for (int r = previous + 1; r < s; r++)
                    {
                        if (samples.PastEnd(r))
                            continue;
                        removed++;
                        c += samples.RemoveReal(r);
                    }

                    if (removed > 0)
                        c += _open + _removeEach * (removed - 1);

                    int above = x >= perRow ? placed[x - perRow] : -2;
                    float place;
                    if (above == -2)
                    {
                        // First row: as in the search.
                        place = x > 0 && left >= 0
                            ? Math.Min(_cap, DpLeftSeamWeight * samples.NeighbourDifference(s, left, leftOffsets))
                            : 0;
                        hasLast = false;
                    }
                    else if (above < 0)
                    {
                        place = 0;   // paid by the blank above (BelowBlank)
                    }
                    else
                    {
                        place = samples.VerticalSeam(s, above, offsets);
                        float colour = samples.Size(offsets);
                        if (hasLast)
                        {
                            for (int k = 0; k < _components; k++)
                                change[k] = offsets[k] - last[k];
                            colour = Math.Min(colour, samples.Size(change));
                        }

                        place += DpColourWeight * colour;
                        bool rowStart = x % perRow == 0;
                        float leftSeam = left >= 0 ? samples.NeighbourDifference(s, left, leftOffsets) : 0;
                        if (!rowStart && left >= 0)
                            place += DpLeftSeamWeight * leftSeam;
                        place = Math.Min(place, _cap);
                        if (rowStart && left >= 0)
                            place += RowStartCost(samples.RowEndScore(s, left));

                        offsets.CopyTo(last);
                        hasLast = true;
                    }

                    c += place;
                    if (thumbnail != null)
                        c += thumbnail.Place(x, s);
                    left = s;
                    previous = s;
                }

                if (x >= from)
                    total += c;
                if (prefix != null)
                    prefix[x] = total;
            }

            if (to >= positions)
            {
                // the stream left over after the last MCU placed is removed (see Leftover)
                int lastPlaced = -1;
                for (int x = 0; x < positions; x++)
                    lastPlaced = Math.Max(lastPlaced, placed[x]);
                total += Leftover(lastPlaced + 1);
                if (prefix != null && positions > 0)
                    prefix[positions - 1] = total;
            }

            return total;
        }

        // ---- Diagnostics (performance log only; they never change the result) ----

        /// <summary>Performance log: states with at least one path, and paths, in <paramref name="col"/>.</summary>
        private static (int States, int Paths) CountLive(DpColumn col)
        {
            int states = 0, paths = 0, slots = col.Slots, size = col.Cost[0].Length / slots;
            for (int k = 0; k < size; k++)
            {
                bool any = false;
                for (int l = 0; l < 3; l++)
                {
                    for (int i = k * slots; i < (k + 1) * slots && col.Cost[l][i] < NoPath; i++)
                    {
                        any = true;
                        paths++;
                    }
                }

                if (any)
                    states++;
            }

            return (states, paths);
        }

        /// <summary>From now on, <see cref="Run"/> keeps the cheapest cost of every state at each row start.</summary>
        public void KeepRowCosts() => _rowCosts = new float[(positions + perRow - 1) / perRow][];

        private void RecordRowCosts(DpColumn cur, int x)
        {
            if (_rowCosts == null)
                return;
            var row = new float[_size];
            for (int k = 0; k < _size; k++)
            {
                float best = NoPath;
                for (int l = 0; l < 3; l++)
                {
                    for (int i = k * cur.Slots; i < (k + 1) * cur.Slots; i++)
                        best = Math.Min(best, cur.Cost[l][i]);
                }

                row[k] = best;
            }

            _rowCosts[x / perRow] = row;
        }

        /// <summary>
        /// Diagnostics: for every band after a run of at least a row of blanks, the shift within ±1½ rows (the run
        /// before growing, the run after shrinking; the last band takes in or drops left-over stream) that gives the
        /// lowest <see cref="LayoutCost"/>, band by band until nothing gains. Only to compare with the search's result
        /// (<see cref="CompareWithSearch"/>); the plan doesn't use it.
        /// </summary>
        public int[] CheaperBandShifts(int[] placed, Action<string> log)
        {
            int maxShift = perRow + perRow / 2;
            for (int round = 0; round < 8; round++)
            {
                var runs = TallBlankRuns(placed);
                bool moved = false;
                for (int k = 0; k < runs.Count && !moved; k++)
                {
                    var (start, end) = runs[k];
                    bool hasNext = k + 1 < runs.Count;
                    int nextStart = hasNext ? runs[k + 1].Start : positions;
                    int nextEnd = hasNext ? runs[k + 1].End : positions;
                    var band = new List<int>();
                    for (int x = end; x < nextStart; x++)
                        band.Add(placed[x]);
                    if (!hasNext)
                    {
                        while (band.Count > 0 && band[^1] < 0)
                            band.RemoveAt(band.Count - 1);
                        int last = band.Count > 0 ? band[^1] : -1;
                        for (int y = last + 1; last >= 0 && y < streamLength; y++)
                            band.Add(y);
                    }

                    int first = band.FindIndex(v => v >= 0);
                    if (first < 0)
                        continue;
                    int bandFirst = band[first];
                    int nextFirst = hasNext ? FirstPlacedFrom(placed, nextEnd) : -1;
                    int lo = Math.Max(-maxShift, 1 - (end - start));
                    int hi = hasNext ? Math.Min(maxShift, nextEnd - nextStart - 1) : maxShift;
                    if (lo > hi)
                        continue;
                    int to = hasNext ? Math.Min(positions, nextEnd + perRow) : positions;

                    int[] Candidate(int d)
                    {
                        var c = (int[])placed.Clone();
                        FillRun(c, start, end - start + d, bandFirst);
                        int at = end + d, limit = hasNext ? nextStart + d : positions;
                        for (int i = 0; at + i < limit; i++)
                            c[at + i] = i < band.Count ? band[i] : -1;
                        if (hasNext)
                            FillRun(c, nextStart + d, nextEnd - nextStart - d, nextFirst);
                        return c;
                    }

                    checkpoint();
                    var costs = new double[hi - lo + 1];
                    Parallel.For(lo, hi + 1, d => costs[d - lo] = LayoutCost(Candidate(d), start, to));
                    int best = 0;
                    for (int d = lo; d <= hi; d++)
                    {
                        if (costs[d - lo] < costs[best - lo] - 1e-3)
                            best = d;
                    }

                    if (best == 0)
                        continue;
                    log($"DP check: band from row {end / perRow} column {end % perRow} would be cheaper moved by " +
                        $"{best:+0;-0} MCUs ({(costs[-lo] - costs[best - lo]) / unit:0.0} units)");
                    placed = Candidate(best);
                    moved = true;
                }

                if (!moved)
                    break;
            }

            return placed;
        }

        /// <summary>
        /// Diagnostics: follows <paramref name="layout"/> through the row-start costs kept by <see cref="Run"/>
        /// (<see cref="KeepRowCosts"/>). At each row start the layout is in one state (x, y); its cost so far
        /// (<see cref="LayoutCost"/>) is compared with the cheapest cost the search had for that state. Logs the rows
        /// where the difference changes (by more than 2 units), up to 25 lines: where the search had no path to the
        /// state, or a path that was dearer (the layout's prefix was lost) or cheaper (another path got there).
        /// </summary>
        public void CompareWithSearch(int[] layout, Action<string> log)
        {
            if (_rowCosts == null)
                return;
            double previous = double.NaN;
            int lines = 0;
            int lastPlaced = First - 1, scanned = 0;
            for (int r = 0; r < _rowCosts.Length && lines < 25; r++)
            {
                int x = r * perRow;
                if (x < First || _rowCosts[r] == null)
                    continue;
                for (; scanned < x; scanned++)
                {
                    if (layout[scanned] >= 0)
                        lastPlaced = layout[scanned];
                }

                int y = lastPlaced + 1, k = y - x - offMin;
                float search = k >= 0 && k < _size ? _rowCosts[r][k] : NoPath;
                double prefix = LayoutCost(layout, First, x);
                if (search >= NoPath)
                {
                    log($"DP check: row {r}: the layout is at y − x {y - x}, which the search never reached " +
                        $"(layout so far {prefix / unit:0.0} units)");
                    lines++;
                    previous = double.NaN;
                    continue;
                }

                double difference = (search - prefix) / unit;
                if (double.IsNaN(previous) || Math.Abs(difference - previous) > 2)
                {
                    log($"DP check: row {r}, y − x {y - x}: search {search / unit:0.0}, layout so far " +
                        $"{prefix / unit:0.0} units (search − layout {difference:+0.0;-0.0})");
                    lines++;
                    previous = difference;
                }
            }
        }

        /// <summary>
        /// Diagnostics: makes the next <see cref="Run"/> follow <paramref name="layout"/> column by column. At every
        /// position the layout is in one state (x, y); the cheapest cost the search has there is compared with the
        /// layout's cost so far. Logs where the difference changes by more than 2 units (up to 30 lines), with the
        /// last edits of the search's cheapest path in that state: a path cheaper than the layout so far that takes
        /// its state shows how the layout's path was dropped.
        /// </summary>
        public void Trace(int[] layout, Action<string> log)
        {
            _traceLayout = layout;
            _tracePrefix = new double[positions];
            LayoutCost(layout, First, positions, _tracePrefix);
            _traceLog = log;
            _traceScan = First;
            _traceY = First;
            _traceLines = 0;
            _traceLogged = double.NaN;
        }

        private void TraceAt(DpColumn cur, int x)
        {
            var layout = _traceLayout!;
            for (; _traceScan < x; _traceScan++)
            {
                if (layout[_traceScan] >= 0)
                    _traceY = layout[_traceScan] + 1;
            }

            if (_traceLines >= 30)
                return;
            int k = _traceY - x - offMin;
            float best = NoPath;
            int bestNode = -1, bestLayer = -1;
            if (k >= 0 && k < _size)
            {
                for (int l = 0; l < 3; l++)
                {
                    for (int i = k * cur.Slots; i < (k + 1) * cur.Slots; i++)
                    {
                        if (cur.Cost[l][i] < best)
                        {
                            best = cur.Cost[l][i];
                            bestNode = cur.Node[l][i];
                            bestLayer = l;
                        }
                    }
                }
            }

            double expected = x > First ? _tracePrefix![x - 1] : 0;
            string where = $"row {x / perRow} column {x % perRow}, y − x {_traceY - x}";
            if (best >= NoPath)
            {
                if (!double.IsNaN(_traceLogged) || _traceLines == 0)
                {
                    _traceLog!($"DP trace: {where}: no path in the layout's state (layout so far {expected / unit:0.0} units)");
                    _traceLines++;
                }

                _traceLogged = double.NaN;
                return;
            }

            double difference = (best - expected) / unit;
            if (!double.IsNaN(_traceLogged) && Math.Abs(difference - _traceLogged) <= 2)
                return;
            string layer = bestLayer switch { LayerPlaced => "placed", LayerInserted => "inserted", _ => "removed" };
            _traceLog!($"DP trace: {where}: search {best / unit:0.0}, layout so far {expected / unit:0.0} units " +
                       $"(search − layout {difference:+0.0;-0.0}); search's path ({layer}): {Describe(bestNode)}; " +
                       $"layout: {DescribeLayout(layout, x)}");
            _traceLines++;
            _traceLogged = difference;
        }

        /// <summary>The last few edits of the path ending in record <paramref name="node"/>, newest first, runs merged.</summary>
        private string Describe(int node)
        {
            var parts = new List<string>();
            int walked = 0;
            while (node >= 0 && parts.Count < 5 && walked < 50000)
            {
                var n = _nodes[node];
                int parentOffset = n.Parent >= 0 ? _nodes[n.Parent].Offset : 0;
                if (n.Insert)
                {
                    int end = n.Position, count = 0;
                    bool gap = n.Gap;
                    while (node >= 0 && _nodes[node].Insert && _nodes[node].Gap == gap &&
                           _nodes[node].Position == end - count && walked < 50000)
                    {
                        count += _nodes[node].Count;
                        walked++;
                        node = _nodes[node].Parent;
                    }

                    parts.Add($"{count} {(gap ? "gap " : "")}blanks to {end / perRow}:{end % perRow}");
                    continue;
                }

                parts.Add($"{n.Offset - parentOffset} removed at {n.Position / perRow}:{n.Position % perRow}");
                walked++;
                node = n.Parent;
            }

            return parts.Count == 0 ? "no edits" : string.Join(", ", parts);
        }

        /// <summary>The layout's last few edits before position <paramref name="x"/>, newest first.</summary>
        private string DescribeLayout(int[] layout, int x)
        {
            var parts = new List<string>();
            int p = x - 1;
            while (p >= First && parts.Count < 5)
            {
                if (layout[p] < 0)
                {
                    int end = p;
                    bool gap = layout[p] == GapBlank;
                    while (p >= First && layout[p] < 0 && (layout[p] == GapBlank) == gap)
                        p--;
                    parts.Add($"{end - p} {(gap ? "gap " : "")}blanks to {end / perRow}:{end % perRow}");
                    continue;
                }

                int q = p - 1;
                while (q >= First && layout[q] < 0)
                    q--;
                int before = q >= First ? layout[q] : First - 1;
                if (layout[p] - before > 1)
                    parts.Add($"{layout[p] - before - 1} removed at {p / perRow}:{p % perRow}");
                p--;
            }

            return parts.Count == 0 ? "no edits" : string.Join(", ", parts);
        }

        /// <summary>Runs of at least a row of blanks (start, end exclusive), not at the end of the picture.</summary>
        private List<(int Start, int End)> TallBlankRuns(int[] placed)
        {
            var runs = new List<(int, int)>();
            for (int x = First; x < positions;)
            {
                if (placed[x] >= 0)
                {
                    x++;
                    continue;
                }

                int start = x;
                while (x < positions && placed[x] < 0)
                    x++;
                if (x - start >= perRow && x < positions)
                    runs.Add((start, x));
            }

            return runs;
        }

        private int FirstPlacedFrom(int[] placed, int x)
        {
            for (; x < positions; x++)
            {
                if (placed[x] >= 0)
                    return placed[x];
            }

            return -1;
        }

        /// <summary>A run of blanks before stream MCU <paramref name="next"/>: gap blanks up to that gap's limit, then ordinary ones.</summary>
        private void FillRun(int[] layout, int start, int count, int next)
        {
            int limit = next >= 0 && gapAt != null && next < gapAt.Length ? gapAt[next].Limit : 0;
            for (int i = 0; i < count && start + i < layout.Length; i++)   // a shifted last run may reach past the end
                layout[start + i] = i < limit ? GapBlank : -1;
        }

        /// <summary>
        /// Keeps only the edit records the paths in <paramref name="cols"/> (and the cheapest path that ran out of
        /// stream) can still reach, each path completely (the final layout is read from them). Done in place: records
        /// keep their order, so each moves to the same or a lower index; the arrays are reused, since millions of
        /// records are made and dropped every row.
        /// </summary>
        private void Compact(DpColumn[] cols)
        {
            if (_compactMap.Length < _nodeCount)
                _compactMap = new int[Math.Max(_nodeCount, _compactMap.Length * 2)];
            var map = _compactMap;
            Array.Fill(map, -2, 0, _nodeCount);
            void Keep(int node)
            {
                while (node >= 0 && map[node] == -2)
                {
                    map[node] = -1;
                    node = _nodes[node].Parent;
                }
            }

            foreach (var col in cols)
            {
                for (int l = 0; l < 3; l++)
                {
                    for (int i = 0; i < col.Cost[l].Length; i++)
                        Keep(col.Cost[l][i] < NoPath ? col.Node[l][i] : -1);
                }
            }

            Keep(_finishedNode);

            int kept = 0;
            for (int i = 0; i < _nodeCount; i++)
            {
                if (map[i] == -1)
                    map[i] = kept++;
            }

            var nodes = _nodes;
            for (int i = 0; i < _nodeCount; i++)
            {
                if (map[i] < 0)
                    continue;
                var node = nodes[i];
                node.Parent = node.Parent >= 0 ? map[node.Parent] : -1;
                node.Jump = node.Jump >= 0 && map[node.Jump] >= 0 ? map[node.Jump] : node.Parent;
                nodes[map[i]] = node;
            }

            foreach (var col in cols)
            {
                for (int l = 0; l < 3; l++)
                {
                    for (int i = 0; i < col.Cost[l].Length; i++)
                    {
                        if (col.Cost[l][i] < NoPath && col.Node[l][i] >= 0)
                            col.Node[l][i] = map[col.Node[l][i]];
                    }
                }
            }

            if (_finishedNode >= 0)
                _finishedNode = map[_finishedNode];
            _nodeCount = kept;
        }
    }
}
