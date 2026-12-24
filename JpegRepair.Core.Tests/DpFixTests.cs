namespace JpegRepair.Core.Tests;

public class DpFixTests
{
    // photo.JPG: 100 × 150 MCUs of 16 × 8; MCU 4037 is row 40, column 37 (as in the other tests).
    private const int Place = 4037;

    private static JpegDocument LoadPhoto() => JpegDocument.Decode(TestFiles.Read(TestFiles.Photo));

    /// <summary>Applies the plan as "Fix all" does: every step, in order.</summary>
    private static void ApplyPlan(JpegDocument doc, DpPlan plan)
    {
        foreach (var step in plan.Steps)
            doc.ApplyDpStep(step);
    }

    private static void AssertInPlaceFrom(JpegDocument doc, int first)
    {
        for (int i = first; i < doc.Frame.McuCount; i++)
            Assert.Equal(i, doc[i].SourceIndex);
    }

    [Fact]
    public void Intact_photo_needs_no_edits_and_no_colour_fixes()
    {
        var doc = LoadPhoto();
        var plan = doc.PlanDpFix(colourStarts: true);

        Assert.Empty(plan.Edits);
        ApplyPlan(doc, plan);
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void Lost_mcus_get_blanks_where_they_were()
    {
        var doc = LoadPhoto();
        doc.Remove(Place, 3);

        var plan = doc.PlanDpFix();

        Assert.Equal(new DpStep(Place, 3), Assert.Single(plan.Edits));
        Assert.Equal(3, plan.Inserted);
        ApplyPlan(doc, plan);
        for (int i = Place; i < Place + 3; i++)
            Assert.True(doc[i].IsBlank);
        AssertInPlaceFrom(doc, Place + 3);
    }

    [Fact]
    public void Extra_mcus_are_removed()
    {
        var doc = LoadPhoto();
        doc.InsertBlank(Place, 4);

        var plan = doc.PlanDpFix();

        Assert.Equal(new DpStep(Place, -4), Assert.Single(plan.Edits));
        Assert.Equal(4, plan.Removed);
        ApplyPlan(doc, plan);
        AssertInPlaceFrom(doc, 0);
    }

    [Fact]
    public void Lost_mcus_with_a_colour_shift_are_realigned_and_the_colours_fixed()
    {
        var doc = LoadPhoto();
        doc.Remove(Place, 3);
        doc.AdjustDc(Place, [20, 0, 0]);
        int undoSteps = 0;
        string? before = doc.UndoDescription;

        var plan = doc.PlanDpFix();

        Assert.Equal(new DpStep(Place, 3), Assert.Single(plan.Edits));
        ApplyPlan(doc, plan);
        AssertInPlaceFrom(doc, Place + 3);
        Assert.InRange(doc.GetDcChange(Place + 3, 0), -2, 2);
        Assert.InRange(doc.GetDcChange(Place + 500, 0), -2, 2);

        while (doc.UndoDescription != before)
        {
            doc.Undo();
            undoSteps++;
        }

        Assert.Equal(1, undoSteps);
        Assert.Equal(Place + 3, doc[Place].SourceIndex);
        Assert.Equal(20, doc.GetDcChange(Place, 0));
    }

    [Fact]
    public void Damage_in_two_places_is_fixed_in_one_plan()
    {
        var doc = LoadPhoto();
        doc.Remove(7020, 5);
        doc.InsertBlank(2010, 2);

        var plan = doc.PlanDpFix();

        Assert.Equal(2, plan.Edits.Count);
        Assert.Equal(new DpStep(2010, -2), plan.Edits[0]);
        Assert.Equal(5, plan.Edits[1].Shift);
        Assert.InRange(plan.Edits[1].Index, 7018, 7022);
        ApplyPlan(doc, plan);
        AssertInPlaceFrom(doc, 7030);
    }

    [Fact]
    public void Colour_shift_on_its_own_is_found_along_the_path()
    {
        var doc = LoadPhoto();
        doc.AdjustDc(Place, [32, 0, 0]);   // 20 levels (q0 = 5)
        string? before = doc.UndoDescription;

        var plan = doc.PlanDpFix(colourStarts: true);

        Assert.Empty(plan.Edits);
        var start = plan.ColourStarts.Single(s => s.Index == Place);
        Assert.InRange(start.ColourEnd, Place + 6, Place + 100);
        var deltas = doc.ApplyDpStep(start);
        Assert.InRange(deltas[0], -34, -30);
        Assert.InRange(doc.GetDcChange(Place + 500, 0), -2, 2);
        Assert.NotEqual(before, doc.UndoDescription);
    }

    [Fact]
    public void Intact_photo_has_no_colour_stretches()
    {
        Assert.Null(LoadPhoto().FindNextColourStretch(0));
    }

    [Fact]
    public void Colour_stretch_is_found_exactly_and_corrected()
    {
        var doc = LoadPhoto();
        doc.AdjustDc(Place, [40, 0, 0]);   // 25 levels (q0 = 5) on MCUs Place..Place + 9
        doc.AdjustDc(Place + 10, [-40, 0, 0]);
        string? before = doc.UndoDescription;

        var fix = doc.FindNextColourStretch(0);

        Assert.NotNull(fix);
        Assert.Equal(Place, fix.First);
        Assert.Equal(Place + 9, fix.Last);
        Assert.InRange(fix.Deltas[0], -42, -36);
        Assert.True(fix.CostAfter < fix.CostBefore / 2);
        doc.ApplyColourStretch(fix);
        for (int i = Place; i < Place + 10; i++)
            Assert.InRange(doc.GetDcChange(i, 0), -4, 4);
        Assert.Equal(0, doc.GetDcChange(Place + 10, 0));
        Assert.Null(doc.FindNextColourStretch(fix.Last + 1));

        doc.Undo();
        Assert.Equal(before, doc.UndoDescription);
        Assert.Equal(40, doc.GetDcChange(Place, 0));
    }

    [Fact]
    public void Colour_shift_on_its_own_is_found_by_the_colour_search()
    {
        var doc = LoadPhoto();
        doc.AdjustDc(Place, [20, 0, 0]);

        Assert.Empty(doc.PlanDpFix().Edits);

        var result = doc.FindColourShift();
        Assert.NotNull(result);
        Assert.Equal(0, result.Shift);
        Assert.InRange(result.Index, Place - 2, Place + 2);
        Assert.InRange(result.ColourFix![0], -22, -18);
    }

    [Fact]
    public void Scan_reader_reports_long_runs_of_fill_bytes()
    {
        byte[] file = [0x12, 0x34, .. Enumerable.Repeat((byte)0xFF, 600), 0x56, 0xFF, 0x00,
            .. Enumerable.Repeat((byte)0xFF, 10), 0x78, 0xFF, 0xD9];

        var entropy = EntropyData.Extract(file, 0);

        Assert.Equal(new FillRun(2, 2, 600), Assert.Single(entropy.FillRuns));
        // The long run is skipped whole; the short one's last 0xFF is read with the byte after it, as damaged data.
        Assert.Equal([0x12, 0x34, 0x56, 0xFF, 0xFF], entropy.Bytes);
    }

    [Fact]
    public void Lost_cluster_of_fill_bytes_gets_its_blanks_where_the_data_was()
    {
        // 8 KiB of 0xFF in the middle of the scan (178 MCUs): the reader skips the run, so that data is missing and
        // everything after it is almost 2 rows too early.
        var original = LoadPhoto();
        var bytes = TestFiles.Read(TestFiles.Photo);
        const int at = 200704, length = 8192;
        Array.Fill(bytes, (byte)0xFF, at, length);
        var doc = JpegDocument.Decode(bytes);
        var run = Assert.Single(doc.File.Entropy.FillRuns);
        Assert.Equal(at, run.SourceOffset);
        Assert.Equal(length, run.Length);

        var plan = doc.PlanDpFix();

        // 178 MCUs were stored there (5776–5953); the estimate from the bytes is 172. The blanks go at the gap, and
        // no intact MCUs are removed to make room for more of them.
        Assert.InRange(plan.Inserted, 160, 200);
        Assert.Equal(0, plan.Removed);
        ApplyPlan(doc, plan);
        // Rows well below the gap are back in place: same AC coefficients as the intact picture.
        Assert.True(SameAcShare(doc, original, 9000, 9300) > 0.95);
        Assert.True(SameAcShare(doc, original, 14000, 14300) > 0.95);
    }

    [Fact]
    public void Stream_short_by_more_than_the_range_is_still_lined_up()
    {
        // Until 30 Nov 2026 a stream more than 256 MCUs short had no path through the search and got no edits.
        var doc = LoadPhoto();
        doc.Remove(Place, 400);

        var plan = doc.PlanDpFix();

        Assert.NotEmpty(plan.Edits);
        ApplyPlan(doc, plan);
        int right = 0, placed = 0;
        for (int i = Place + 300; i < Place + 600; i++)
        {
            if (doc[i].IsInserted)
                continue;
            placed++;
            if ((doc[i].SourceIndex - i) % doc.Frame.McusPerRow == 0)
                right++;
        }

        Assert.True(right > 0.95 * placed, $"{right} of {placed} MCUs in their column");
    }

    /// <summary>
    /// Slow joins its forward and backward layouts. Until 23 Dec 2026 it could switch between them at a position where
    /// both had a blank but were at different places in the stream: some MCUs were then used twice, which no edits can
    /// do, and everything below ended up shifted.
    /// </summary>
    [Theory]
    [InlineData(8)]
    [InlineData(24)]
    public void Slow_plan_gives_the_layout_it_was_made_from(int seed)
    {
        // The top 30 MCU rows, with bit flips in one stretch of the scan.
        var bytes = TopRows(30);
        int scan = JpegFile.Parse(bytes).ScanDataOffset;
        var random = new Random(seed);
        int at = scan + (bytes.Length - scan) / 4 + random.Next(4000), length = 2048 + random.Next(4096);
        for (int i = 0; i < length; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                if (random.NextDouble() < 0.004)
                    bytes[at + i] ^= (byte)(1 << bit);
            }
        }

        var doc = JpegDocument.Decode(bytes);
        var plan = doc.PlanDpFix(useThumbnail: false, speed: FixAllSpeed.Slow);

        Assert.NotEmpty(plan.Edits);
        var used = plan.Layout.Where(y => y >= 0).ToList();
        Assert.True(used.Zip(used.Skip(1)).All(p => p.First < p.Second), "the layout goes back in the stream");
        ApplyPlan(doc, plan);
        for (int x = 0; x < plan.Layout.Count; x++)
        {
            if (plan.Layout[x] >= 0)
                Assert.Equal(plan.Layout[x], doc[x].SourceIndex);
        }
    }

    /// <summary>photo.JPG cut to its first <paramref name="rows"/> MCU rows (re-encoded from the same coefficients).</summary>
    private static byte[] TopRows(int rows)
    {
        var file = JpegFile.Parse(TestFiles.Read(TestFiles.Photo));
        var scan = ScanDecoder.Decode(file);
        byte[] header = TestFiles.Read(TestFiles.Photo)[..file.ScanDataOffset];
        int frame = file.Segments.Last(s => header[s.Offset + 1] == Markers.SOF0).Offset, height = rows * 8;
        header[frame + 5] = (byte)(height >> 8);
        header[frame + 6] = (byte)height;
        var cut = JpegFile.Parse([.. header, 0xFF, Markers.EOI]);
        int coefficients = rows * 100 * scan.Layout.CoefficientsPerMcu;
        var entropy = ScanEncoder.Encode(cut, scan.Layout, scan.Coefficients.AsSpan(0, coefficients));
        return [.. header, .. entropy, 0xFF, Markers.EOI];
    }

    /// <summary>Share of the positions <paramref name="from"/>..<paramref name="to"/> − 1 whose AC coefficients are the same in both.</summary>
    private static double SameAcShare(JpegDocument doc, JpegDocument original, int from, int to)
    {
        int same = 0;
        for (int i = from; i < to; i++)
        {
            var a = doc.GetCoefficients(i);
            var b = original.GetCoefficients(i);
            bool equal = true;
            for (int k = 0; k < a.Length && equal; k++)
                equal = k % 64 == 0 || a[k] == b[k];
            if (equal)
                same++;
        }

        return (double)same / (to - from);
    }
}
