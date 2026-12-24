using System.Diagnostics;
using JpegRepair.Core;

namespace JpegRepairShop;

/// <summary>
/// Receives the progress of a <see cref="FixAllRunner"/> run. The calls come on whatever thread the run continues on;
/// <see cref="ShowPlanning"/> always comes from a worker thread.
/// </summary>
public interface IFixAllProgress
{
    /// <summary>Pause/stop control for this run; the runner puts it on the document while it runs.</summary>
    WorkGate Gate { get; }

    /// <summary>Waits while the user has paused (returns at once otherwise).</summary>
    Task WaitWhilePausedAsync();

    /// <summary>Planning: <paramref name="done"/> of <paramref name="rows"/> MCU rows searched.</summary>
    void ShowPlanning(int done, int rows);

    /// <summary>Applying the plan: step <paramref name="index"/> of <paramref name="count"/>.</summary>
    void ShowApplying(int index, int count);

    void ShowSearchingColours();

    void ShowSearchingColourStretches();

    /// <summary>
    /// A fix at <paramref name="mcu"/> (-1 for a fix all over the picture) was applied; <paramref name="fixes"/> is the
    /// number applied so far.
    /// </summary>
    void AddFix(int fixes, string description, int mcu);
}

/// <summary>
/// "Fix all" on one document: plans the inserts and removals for the whole picture at once (JpegDocument.PlanDpFix),
/// applies them top to bottom, each with a colour estimate against the row above (JpegDocument.ApplyDpStep), runs the
/// search for colour shifts without misalignment until nothing more is found, and ends with a pass over colour
/// stretches (JpegDocument.FindNextColourStretch). If the plan used an embedded preview, the colours come from the
/// preview instead (JpegDocument.ApplyThumbnailColours, one undo step); the two colour searches then only run if a
/// run was left alone because of a colour step inside it.
/// Every fix is its own undo step; stopping keeps the fixes applied so far. Used by the Fix all window and by the
/// folder repair.
/// </summary>
public sealed class FixAllRunner(JpegDocument doc, FixAllSpeed speed, IFixAllProgress progress, bool ignorePreviews = false)
{
    /// <summary>Most fixes a run applies before giving up (a safety net; real pictures need far fewer).</summary>
    public const int MaxAutomaticFixes = 1000;

    public int Fixes { get; private set; }

    /// <summary>Fixes that only changed colours (no insert or removal).</summary>
    public int ColourFixes { get; private set; }

    public int Stretches { get; private set; }

    /// <summary>Why the run ended: "nothing more found", "stopped", "failed: …" and so on.</summary>
    public string Reason { get; private set; } = "nothing more found";

    /// <summary>True if the run ended with an error (see <see cref="Reason"/>).</summary>
    public bool Failed { get; private set; }

    private CancellationToken Token => progress.Gate.Token;

    private bool Stopping()
    {
        if (Token.IsCancellationRequested)
            Reason = "stopped";
        else if (Fixes >= MaxAutomaticFixes)
            Reason = $"stopped after {MaxAutomaticFixes} fixes";
        else
            return false;
        return true;
    }

    private void Add(string description, int mcu, bool colourOnly = false, bool stretch = false)
    {
        Fixes++;
        if (colourOnly)
            ColourFixes++;
        if (stretch)
            Stretches++;
        progress.AddFix(Fixes, description, mcu);
    }

    public async Task RunAsync()
    {
        PerfLog.Line($"Speed: {speed}");
        if (ignorePreviews)
            PerfLog.Line("Embedded previews: ignored (developer setting)");
        doc.Gate = progress.Gate;
        try
        {
            progress.ShowPlanning(0, doc.Frame.McuRows);
            var planStart = Stopwatch.GetTimestamp();
            var plan = await Task.Run(() => doc.PlanDpFix(progress.ShowPlanning, useThumbnail: !ignorePreviews, speed: speed));
            PerfLog.Add("DP: plan", Stopwatch.GetElapsedTime(planStart));
            PerfLog.Line($"DP plan: {plan.Edits.Count} edits ({plan.Inserted} blanks, {plan.Removed} MCUs removed), " +
                         $"{plan.ColourStarts.Count} colour starts, {Stopwatch.GetElapsedTime(planStart).TotalSeconds:0.0} s");
            PerfLog.Line(plan.Thumbnail is { } usedPreview
                ? $"DP: embedded preview {usedPreview.Width}×{usedPreview.Height} at 0x{usedPreview.SourceOffset:X}, " +
                  $"correlation {usedPreview.Correlation:0.000}"
                : "DP: no embedded preview used");

            // The edits, top to bottom, each with its colour fix.
            bool stopped = false;
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                await progress.WaitWhilePausedAsync();
                stopped = Stopping();
                if (stopped)
                    break;

                var step = plan.Steps[i];
                progress.ShowApplying(i + 1, plan.Steps.Count);
                int[] colourFix;
                using (PerfLog.Time("DP: apply edit and fix colours (incl. render)"))
                    colourFix = doc.ApplyDpStep(step);
                if (step.IsEdit || colourFix.Any(d => d != 0))
                    Add(DescribeDpStep(doc, step, colourFix), step.Index, colourOnly: !step.IsEdit);

                // Let the picture and the progress update between steps.
                await Task.Yield();
            }

            // With an embedded preview, the colours come from it; the colour searches below only run for what it
            // leaves alone.
            bool colourSearches = plan.Thumbnail == null;
            if (!stopped && plan.Thumbnail is { } preview)
            {
                progress.ShowSearchingColours();
                (int Changed, int Unsure) runs;
                using (PerfLog.Time("DP: colours from the embedded preview (incl. render)"))
                    runs = doc.ApplyThumbnailColours(preview);
                PerfLog.Line($"DP: preview colours: {runs.Changed} runs changed, {runs.Unsure} left (colour step inside)");
                if (runs.Changed > 0)
                    Add($"Colours of {runs.Changed} runs from the embedded preview ({preview.Width}×{preview.Height})", -1,
                        colourOnly: true);

                colourSearches = runs.Unsure > 0;
            }

            var applied = new HashSet<string>();
            while (!stopped && colourSearches)
            {
                await progress.WaitWhilePausedAsync();
                stopped = Stopping();
                if (stopped)
                    break;

                progress.ShowSearchingColours();
                var searchStart = Stopwatch.GetTimestamp();
                var result = await Task.Run(doc.FindColourShift);
                PerfLog.Add("DP: colour search", Stopwatch.GetElapsedTime(searchStart));
                if (result == null)
                    break;
                stopped = Stopping();
                if (stopped)
                    break;

                string key = $"{result.Index}:{string.Join(",", result.ColourFix ?? Array.Empty<int>())}";
                if (!applied.Add(key))
                {
                    Reason = "the same fix came up again";
                    break;
                }

                int[] colourFix;
                using (PerfLog.Time("DP: apply colour fix (incl. render)"))
                    colourFix = doc.AlignAndFixColors(result.Index, 0);
                Add(DescribeFix(doc, result, colourFix), result.Index, colourOnly: true);
            }

            // Last: colour stretches (JpegDocument.FindNextColourStretch, no bad-MCU detection), in one pass from the
            // top, each applied at once.
            int from = 0;
            while (!stopped && colourSearches)
            {
                await progress.WaitWhilePausedAsync();
                stopped = Stopping();
                if (stopped)
                    break;

                progress.ShowSearchingColourStretches();
                int start = from;
                ColourStretchFix? stretch;
                using (PerfLog.Time("DP: colour stretches, find next"))
                    stretch = await Task.Run(() => doc.FindNextColourStretch(start, Token));
                if (stretch == null)
                    break;

                from = stretch.Last + 1;
                using (PerfLog.Time("DP: colour stretches, apply (incl. render)"))
                    doc.ApplyColourStretch(stretch);
                Add($"{doc.DescribeColourStretch(stretch)}; seams {stretch.CostBefore:0.0} → {stretch.CostAfter:0.0} levels",
                    stretch.First, stretch: true);
            }
        }
        catch (Exception ex) when (WorkGate.IsCancellation(ex))
        {
            Reason = "stopped";
        }
        catch (Exception ex)
        {
            Reason = "failed: " + ex.Message;
            Failed = true;
        }
        finally
        {
            doc.Gate = null;
        }
    }

    /// <summary>One line on how many fixes were applied, e.g. "3 fixes applied, 1 of them colours only".</summary>
    public string Summary(string oneFix, string manyFixes)
    {
        string summary = Fixes switch
        {
            0 => "no fixes applied",
            1 => oneFix,
            _ => string.Format(manyFixes, Fixes),
        };
        if (ColourFixes > 0)
            summary += ColourFixes == 1 ? ", 1 of them colours only" : $", {ColourFixes} of them colours only";
        if (Stretches > 0)
            summary += Stretches == 1 ? ", 1 colour stretch" : $", {Stretches} colour stretches";
        return summary;
    }

    private static string DescribeDpStep(JpegDocument doc, DpStep step, IReadOnlyList<int> colourFix)
    {
        var frame = doc.Frame;
        string where = $"MCU {step.Index} (column {step.Index % frame.McusPerRow}, row {step.Index / frame.McusPerRow})";
        string colours = colourFix.Any(d => d != 0)
            ? $"colours fixed (DC {string.Join(", ", colourFix.Select(d => d.ToString("+0;-0;0")))})"
            : "colours already matched";
        if (!step.IsEdit)
            return $"Colour shift at {where} (from the plan): {colours}";
        string what = step.Shift > 0 ? $"inserted {step.Shift} blank MCU(s)" : $"removed {-step.Shift} MCU(s)";
        return $"At {where}: {what}; {colours}";
    }

    private static string DescribeFix(JpegDocument doc, MisalignmentResult result, IReadOnlyList<int> colourFix)
    {
        var frame = doc.Frame;
        int shift = result.Shift;
        string where = $"MCU {result.Index} (column {result.Index % frame.McusPerRow}, row {result.Index / frame.McusPerRow})";
        string colours = colourFix.Any(d => d != 0)
            ? $"colours fixed (DC {string.Join(", ", colourFix.Select(d => d.ToString("+0;-0;0")))})"
            : "colours already matched";
        if (result.Estimate is { } estimate && shift != 0)
        {
            string what = shift > 0 ? $"inserted {shift} blank MCU(s)" : $"removed {-shift} MCU(s)";
            return $"Misalignment at {where}: {what}, fit {estimate.FitWithoutShift:P0} → {estimate.Fit:P0}; {colours}";
        }

        return $"Colour shift at {where}: {colours}";
    }
}
