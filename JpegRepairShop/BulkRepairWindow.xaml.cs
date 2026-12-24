using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using JpegRepair.Core;
using Microsoft.Win32;

namespace JpegRepairShop;

/// <summary>One picture in the folder being repaired, with what happened to it so far.</summary>
public sealed partial class BulkRepairItem(string path) : ObservableObject
{
    public string Path { get; } = path;

    public string Name => System.IO.Path.GetFileName(Path);

    [ObservableProperty]
    private string _status = "Waiting";

    /// <summary>Where this picture's part of the log starts (character index in the log box), or -1 before it.</summary>
    public int LogStart { get; set; } = -1;
}

/// <summary>
/// Repairs every JPEG in a folder, one after the other, and saves the results to another folder. Each picture is
/// decoded (rebuilding a damaged or encrypted header, with the reference photo if one was chosen), repaired with
/// Fix all at the chosen speed (<see cref="FixAllRunner"/>), optionally filled (Fill bad MCUs), and saved. Pictures
/// where nothing changed are copied unchanged (unless the output folder is the input folder). The originals are
/// never written to.
/// The list shows the result per picture and the log what was done; the log, with every single fix, is also saved to
/// the output folder. "Skip picture" and "Stop" leave the current picture unsaved.
/// </summary>
public partial class BulkRepairWindow : Window
{
    private static readonly string[] Extensions = [".jpg", ".jpeg", ".jpe", ".jfif"];

    // Remembered for the next time the window is opened (this session).
    private static string? _lastInput, _lastOutput, _lastReference;
    private static bool _lastFill = true;
    private static bool _lastAllFiles;
    private static bool _lastIgnorePreviews;   // developer setting

    private readonly ObservableCollection<BulkRepairItem> _items = [];
    private readonly StringBuilder _fullLog = new();
    private readonly Queue<string> _pendingLogBox = new();   // lines for the log box not shown yet; lock _fullLog
    private bool _logFlushQueued;                            // lock _fullLog
    private bool _outputEdited;   // the user typed or chose an output folder: don't follow the input folder any more
    private bool _settingOutput;
    private bool _running;
    private bool _stopRequested;
    private bool _closeWhenStopped;
    private int _fileIndex;          // the picture being worked on
    private double _fileDone;        // share of it done so far (0..1), for the overall progress
    private bool _selectingCurrent; // the run selects the picture it works on: don't move the log then
    private WorkGate _gate = new(); // for the current picture
    private string? _outputFolder;

    public BulkRepairWindow(string? folder, FixAllSpeed speed)
    {
        InitializeComponent();
        FileList.ItemsSource = _items;
        FileList.SelectionChanged += (_, _) => ShowLogOfSelected();
        FileList.PreviewMouseLeftButtonUp += (_, _) => ShowLogOfSelected(); // also when the clicked picture was already selected
        Speed = speed;
        FillCheck.IsChecked = _lastFill;
        AllFilesCheck.IsChecked = _lastAllFiles;
        // Developer setting: only in builds with the performance log.
        IgnorePreviewsCheck.Visibility = PerfLog.Enabled ? Visibility.Visible : Visibility.Collapsed;
        IgnorePreviewsCheck.IsChecked = _lastIgnorePreviews;
        ReferenceBox.Text = _lastReference ?? "";
        if (_lastOutput != null)
        {
            _outputEdited = true;
            SetOutput(_lastOutput);
        }

        InputBox.Text = _lastInput ?? folder ?? "";
    }

    private FixAllSpeed Speed
    {
        get => SlowRadio.IsChecked == true ? FixAllSpeed.Slow
            : VerySlowRadio.IsChecked == true ? FixAllSpeed.VerySlow
            : FixAllSpeed.Fast;
        set => (value switch { FixAllSpeed.Slow => SlowRadio, FixAllSpeed.VerySlow => VerySlowRadio, _ => FastRadio })
            .IsChecked = true;
    }

    // ---- Settings ----------------------------------------------------------------------------------------------

    private static string DefaultOutput(string input) => Path.Combine(input, "Repaired");

    private void SetOutput(string path)
    {
        _settingOutput = true;
        OutputBox.Text = path;
        _settingOutput = false;
    }

    private void OnInputChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_outputEdited)
            SetOutput(InputBox.Text.Trim().Length == 0 ? "" : DefaultOutput(InputBox.Text.Trim()));
    }

    private void OnOutputChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_settingOutput)
            _outputEdited = OutputBox.Text.Trim().Length > 0;
    }

    private static string? ChooseFolder(Window owner, string title, string current)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (Directory.Exists(current))
            dialog.InitialDirectory = current;
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    private void OnBrowseInputClick(object sender, RoutedEventArgs e)
    {
        if (ChooseFolder(this, "Folder with the damaged pictures", InputBox.Text.Trim()) is { } folder)
            InputBox.Text = folder;
    }

    private void OnBrowseOutputClick(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(OutputBox.Text.Trim()) ? OutputBox.Text.Trim() : InputBox.Text.Trim();
        if (ChooseFolder(this, "Folder for the repaired pictures", start) is { } folder)
            OutputBox.Text = folder; // counts as edited (OnOutputChanged)
    }

    private void OnBrowseReferenceClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a photo from the same camera or phone, taken with the same settings",
            Filter = "JPEG images|*.jpg;*.jpeg;*.jpe;*.jfif|All files|*.*",
        };
        string current = ReferenceBox.Text.Trim();
        string? folder = File.Exists(current) ? Path.GetDirectoryName(current) : InputBox.Text.Trim();
        if (Directory.Exists(folder))
            dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(this) == true)
            ReferenceBox.Text = dialog.FileName;
    }

    private void OnClearReferenceClick(object sender, RoutedEventArgs e) => ReferenceBox.Text = "";

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    // ---- Running -----------------------------------------------------------------------------------------------

    private async void OnStartClick(object sender, RoutedEventArgs e)
    {
        string input = InputBox.Text.Trim();
        string output = OutputBox.Text.Trim();
        string referencePath = ReferenceBox.Text.Trim();
        if (!Directory.Exists(input))
        {
            MessageBox.Show(this, "Choose the folder with the pictures to repair.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (output.Length == 0)
        {
            MessageBox.Show(this, "Choose where the repaired pictures should go.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        byte[]? reference = null;
        if (referencePath.Length > 0)
        {
            try
            {
                reference = await Task.Run(() => File.ReadAllBytes(referencePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                MessageBox.Show(this, $"The reference photo can't be read: {ex.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        bool sameFolder;
        List<string> files;
        try
        {
            output = Path.GetFullPath(output);
            Directory.CreateDirectory(output);
            sameFolder = SameFolder(input, output);
            bool allFiles = AllFilesCheck.IsChecked == true;
            files = Directory.EnumerateFiles(input)
                .Where(f => allFiles ? !IsLogFile(f) : IsJpegName(f))
                // Results of an earlier run into the same folder are not repaired again.
                .Where(f => !sameFolder || !Path.GetFileNameWithoutExtension(f).EndsWith("_fixed", StringComparison.OrdinalIgnoreCase))
                .Where(f => referencePath.Length == 0 || !string.Equals(Path.GetFullPath(f), Path.GetFullPath(referencePath), StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (files.Count == 0)
        {
            MessageBox.Show(this, "There are no JPEG files in that folder.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _lastInput = input;
        _lastOutput = _outputEdited ? output : null;
        _lastReference = referencePath.Length > 0 ? referencePath : null;
        _lastFill = FillCheck.IsChecked == true;
        _lastAllFiles = AllFilesCheck.IsChecked == true;
        _lastIgnorePreviews = IgnorePreviewsCheck.IsChecked == true;
        _outputFolder = output;

        var options = new Options(output, sameFolder, Speed, FillCheck.IsChecked == true, reference,
            referencePath.Length > 0 ? Path.GetFileName(referencePath) : null,
            IgnorePreviews: PerfLog.Enabled && IgnorePreviewsCheck.IsChecked == true);
        await RunAsync(files, input, options);
    }

    private const string LogPrefix = "JPEG Repair Shop log ";

    private static bool IsJpegName(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static bool IsLogFile(string path) =>
        Path.GetFileName(path).StartsWith(LogPrefix, StringComparison.OrdinalIgnoreCase) &&
        Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The name a repaired picture is saved under: its own name if that has a JPEG ending, else with the last ending
    /// replaced by ".jpg" (or ".jpg" added if there is none), e.g. "photo.jpg.boot" → "photo.jpg", "file0042.dat" →
    /// "file0042.jpg". "_fixed" goes before the ending when saving into the input folder, and " (2)", " (3)" … when
    /// another picture of this run already has the name.
    /// </summary>
    private static string TargetName(string path, bool sameFolder, HashSet<string> used)
    {
        string stem, extension;
        if (IsJpegName(path))
        {
            stem = Path.GetFileNameWithoutExtension(path);
            extension = Path.GetExtension(path);
        }
        else
        {
            stem = Path.GetFileNameWithoutExtension(path);
            extension = ".jpg";
            if (IsJpegName(stem)) // "photo.jpg.boot": keep the original ending
            {
                extension = Path.GetExtension(stem);
                stem = Path.GetFileNameWithoutExtension(stem);
            }
        }

        if (sameFolder)
            stem += "_fixed";
        string name = stem + extension;
        for (int n = 2; !used.Add(name); n++)
            name = $"{stem} ({n}){extension}";
        return name;
    }

    private sealed record Options(string Output, bool SameFolder, FixAllSpeed Speed, bool Fill, byte[]? Reference,
                                  string? ReferenceName, bool IgnorePreviews = false);

    private enum Outcome { Repaired, Unchanged, Skipped, Stopped, NotSupported, Failed }

    private async Task RunAsync(List<string> files, string input, Options options)
    {
        _running = true;
        _stopRequested = false;
        SettingsPanel.IsEnabled = false;
        StartButton.IsEnabled = false;
        SkipButton.IsEnabled = true;
        StopButton.IsEnabled = true;
        OpenOutputButton.IsEnabled = true;
        _items.Clear();
        foreach (var file in files)
            _items.Add(new BulkRepairItem(file));
        LogBox.Clear();
        lock (_fullLog)
        {
            _fullLog.Clear();
            _pendingLogBox.Clear();
        }
        OverallBar.Maximum = files.Count;
        OverallBar.Value = 0;
        SetTaskbarProgress(TaskbarItemProgressState.Normal, 0);

        string speedName = options.Speed switch { FixAllSpeed.Slow => "Slow", FixAllSpeed.VerySlow => "Very slow", _ => "Fast" };
        Log($"Repairing {files.Count} {(_lastAllFiles ? "file(s), whatever their ending," : "picture(s)")} in {input}");
        Log($"Saving to {options.Output}{(options.SameFolder ? " (\"_fixed\" added to the names)" : "")}");
        Log($"Repair: {speedName}; fill the holes: {(options.Fill ? "yes" : "no")}; reference photo: {options.ReferenceName ?? "none"}");
        if (options.IgnorePreviews)
            Log("Embedded previews: ignored (developer setting)");
        Log("");

        var counts = new Dictionary<Outcome, int>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < _items.Count; i++)
        {
            if (_stopRequested)
                break;

            var item = _items[i];
            OverallText.Text = $"Picture {i + 1} of {_items.Count}: {item.Name}";
            item.Status = "Repairing…";
            FileList.ScrollIntoView(item);
            _selectingCurrent = true;
            FileList.SelectedItem = item;
            _selectingCurrent = false;
            _gate = new WorkGate();
            var gate = _gate;
            _fileIndex = i;
            _fileDone = 0;

            string target = Path.Combine(options.Output, TargetName(item.Path, options.SameFolder, usedNames));
            FlushLogBox();   // the previous picture's last lines (written by its worker) come before this name
            item.LogStart = LogBox.Text.Length;
            Log($"{item.Name}");
            var fileWatch = Stopwatch.StartNew();
            Outcome outcome;
            try
            {
                outcome = await Task.Run(() => RepairFileAsync(item.Path, target, options, gate));
            }
            catch (Exception ex)
            {
                Log($"  Failed: {ex.Message}");
                outcome = Outcome.Failed;
            }

            if (outcome == Outcome.Skipped && _stopRequested)
                outcome = Outcome.Stopped;
            item.Status = outcome switch
            {
                Outcome.Repaired => "Repaired",
                Outcome.Unchanged => "Unchanged",
                Outcome.Skipped => "Skipped",
                Outcome.Stopped => "Stopped",
                Outcome.NotSupported => "Not supported",
                _ => "Failed",
            };
            if (outcome is Outcome.Skipped or Outcome.Stopped)
                Log(outcome == Outcome.Skipped ? "  Skipped: not saved." : "  Stopped: not saved.");
            Log($"  ({fileWatch.Elapsed.TotalSeconds:0.0} s)");
            Log("");
            counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
            _fileDone = 1;
            ShowOverallProgress(i + 1);
        }

        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i].Status == "Waiting")
                _items[i].Status = "Not started";
        }

        string Count(Outcome o, string text) => counts.GetValueOrDefault(o) is var n and > 0 ? $"{n} {text}" : "";
        string summary = string.Join(", ", new[]
        {
            Count(Outcome.Repaired, "repaired"), Count(Outcome.Unchanged, "unchanged"), Count(Outcome.Skipped, "skipped"),
            Count(Outcome.NotSupported, "not supported"), Count(Outcome.Failed, "failed"),
        }.Where(s => s.Length > 0));
        if (summary.Length == 0)
            summary = "nothing done";
        string header = _stopRequested ? "Stopped" : "Done";
        OverallText.Text = $"{header}: {summary}. ({FormatTime(watch.Elapsed)})";
        StageText.Text = " ";
        StageBar.IsIndeterminate = false;
        StageBar.Value = 0;
        Log($"{header}: {summary}. ({FormatTime(watch.Elapsed)})");

        // The log, with every single fix, next to the repaired pictures.
        string logPath = Path.Combine(options.Output, $"{LogPrefix}{DateTime.Now:yyyy-MM-dd HH.mm.ss}.txt");
        try
        {
            FlushLogBox();
            string fullLog;
            lock (_fullLog)
                fullLog = _fullLog.ToString();
            await File.WriteAllTextAsync(logPath, fullLog);
            AppendToLogBox($"Log saved as {Path.GetFileName(logPath)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendToLogBox($"The log could not be saved: {ex.Message}");
        }

        _running = false;
        SettingsPanel.IsEnabled = true;
        StartButton.IsEnabled = true;
        SkipButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        SetTaskbarProgress(TaskbarItemProgressState.None, 0);
        if (_closeWhenStopped)
            Close();
    }

    /// <summary>
    /// Shows the progress over all pictures on the taskbar button. This window has no button of its own, so the one
    /// of the main window (the owner) is used.
    /// </summary>
    private void SetTaskbarProgress(TaskbarItemProgressState state, double value)
    {
        if (Owner is not { } owner)
            return;
        owner.TaskbarItemInfo ??= new TaskbarItemInfo();
        owner.TaskbarItemInfo.ProgressState = state;
        owner.TaskbarItemInfo.ProgressValue = Math.Clamp(value, 0, 1);
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} min {time.Seconds} s" : $"{time.TotalSeconds:0.0} s";

    /// <summary>Repairs one picture and saves it to <paramref name="target"/>. Runs on a worker thread.</summary>
    private async Task<Outcome> RepairFileAsync(string path, string target, Options options, WorkGate gate)
    {
        Stage("Reading the picture…", null, PhaseRead);
        var bytes = File.ReadAllBytes(path);

        // Decode, or rebuild the header first. Ransomware is checked before decoding: a picture appended after the
        // encrypted one (a preview) could otherwise be decoded as if it were the photo.
        JpegDocument? doc = null;
        RecoveryPlan? plan = null;
        string? headerError = null;
        if (RansomwareDetector.DetectStopDjvu(bytes) != null)
        {
            plan = HeaderRecovery.Analyze(bytes);
            Log("  Encrypted by the STOP/Djvu ransomware: the header and the top of the picture are lost.");
        }
        else
        {
            Stage("Decoding…", null, PhaseRead);
            try
            {
                doc = JpegDocument.Decode(bytes);
            }
            catch (JpegNotSupportedException ex)
            {
                Log($"  Not supported: {ex.Message}");
                return Outcome.NotSupported;
            }
            catch (JpegFormatException ex)
            {
                headerError = ex.Message;
                Log($"  The header could not be read: {ex.Message}");
                plan = HeaderRecovery.Analyze(bytes);
                if (plan == null)
                {
                    Log("  No image data found that could be decoded.");
                    return Outcome.Failed;
                }
            }
        }

        bool headerRebuilt = false;
        if (doc == null)
        {
            if (plan == null)
            {
                Log("  The readable part could not be found.");
                return Outcome.Failed;
            }

            doc = RecoverHeader(bytes, plan, options, gate);
            if (doc == null)
                return gate.IsStopped ? Outcome.Skipped : Outcome.Failed;
            headerRebuilt = true;
        }

        if (gate.IsStopped)
            return Outcome.Skipped;

        Stage("Looking for damage…", null, PhaseCheck);
        doc.EnsureRendered();
        doc.FindBadMcus();
        var frame = doc.Frame;
        int problems = doc.Scan.Issues.Count;
        Log($"  {frame.Width}×{frame.Height}" + (problems switch
        {
            0 => ", no errors in the image data.",
            1 => ", 1 error in the image data.",
            _ => $", {problems} errors in the image data.",
        }));
        foreach (var warning in doc.File.Warnings)
            Detail($"  Note: {warning}");

        // Fix all.
        if (frame.McuRows > 1)
        {
            var runner = new FixAllRunner(doc, options.Speed, new FixAllProgress(this, gate), options.IgnorePreviews);
            await runner.RunAsync();
            if (runner.Failed)
                Log($"  Fix all {runner.Reason}; the fixes made before that are kept.");
            else if (gate.IsStopped)
                return Outcome.Skipped;
            int edits = runner.Fixes - runner.ColourFixes - runner.Stretches;
            int colours = runner.ColourFixes + runner.Stretches;
            var done = new List<string>();
            if (edits > 0)
                done.Add($"lined up at {Plural(edits, "place")} (garbage removed or lost data replaced by grey blanks)");
            if (colours > 0)
                done.Add(Plural(colours, "colour fix", "colour fixes"));
            Log(done.Count == 0 ? "  Fix all: nothing to line up or recolour." : $"  Fix all: {string.Join("; ", done)}.");
        }

        // Fill the holes.
        if (options.Fill)
        {
            var targets = doc.FindFillTargets();
            if (targets.Count > 0)
            {
                Stage($"Filling {Plural(targets.Count, "MCU")}…", null, PhaseFill);
                try
                {
                    var fill = doc.PrepareFill(targets, gate.Token);
                    int filled = doc.ApplyFill(fill);
                    Log($"  Filled {Plural(filled, "damaged MCU")} from the picture around them.");
                }
                catch (Exception ex) when (WorkGate.IsCancellation(ex))
                {
                    return Outcome.Skipped;
                }
                catch (Exception ex) when (ex is InvalidOperationException or JpegFormatException)
                {
                    Log($"  Filling failed: {ex.Message}");
                }
            }
        }
        else
        {
            int left = doc.FindFillTargets().Count;
            if (left > 0)
                Log($"  {Plural(left, "MCU")} still look damaged (not filled).");
        }

        if (gate.IsStopped)
            return Outcome.Skipped;

        // Save.
        Stage("Saving…", null, PhaseSave);
        if (!doc.IsModified && !headerRebuilt)
        {
            if (options.SameFolder)
            {
                Log(problems == 0 ? "  No damage found; nothing saved." : "  Nothing could be repaired; nothing saved.");
                return Outcome.Unchanged;
            }

            try
            {
                File.Copy(path, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(target);
                Log($"  Could not be copied: {ex.Message}");
                return Outcome.Failed;
            }

            Log(problems == 0
                ? $"  No damage found; copied unchanged as {Path.GetFileName(target)}."
                : $"  Nothing could be repaired; copied unchanged as {Path.GetFileName(target)}.");
            return Outcome.Unchanged;
        }

        byte[] saved;
        try
        {
            saved = doc.Save();
        }
        catch (JpegEncodeException ex)
        {
            Log($"  Could not be saved: {ex.Message}");
            return Outcome.Failed;
        }

        try
        {
            File.WriteAllBytes(target, saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // E.g. a full disk: the file is created, then the write fails. Don't leave an empty or partial file behind.
            TryDelete(target);
            Log($"  Could not be saved: {ex.Message}");
            return Outcome.Failed;
        }

        Log($"  Saved as {Path.GetFileName(target)}.");
        return Outcome.Repaired;
    }

    /// <summary>
    /// Rebuilds a damaged or encrypted header and decodes the picture: with the reference photo's tables first, if one
    /// was chosen, else (or if that fails) with what survived of the header and the standard tables. Null if neither
    /// works or the user skipped the picture.
    /// </summary>
    private JpegDocument? RecoverHeader(byte[] bytes, RecoveryPlan plan, Options options, WorkGate gate)
    {
        var attempts = options.Reference != null
            ? new (byte[]? Reference, string? Name)[] { (options.Reference, options.ReferenceName), (null, null) }
            : new (byte[]? Reference, string? Name)[] { (null, null) };
        foreach (var (reference, referenceName) in attempts)
        {
            Stage(referenceName != null
                ? $"Rebuilding the header with the tables of {referenceName}…"
                : "Rebuilding the header with the surviving and the standard tables…", 0, PhaseHeader);
            try
            {
                var result = HeaderRecovery.Recover(bytes, plan, reference, referenceName,
                    new CallbackProgress(value => Stage(null, value, PhaseHeader)), gate.Token);
                var doc = JpegDocument.Decode(result.Jpeg);
                Log(referenceName != null
                    ? $"  Header rebuilt with the tables of {referenceName}."
                    : "  Header rebuilt from what survived and the standard tables; the colours might not be perfect.");
                if (!plan.StartsAtScan)
                    Log(plan.Kind == RecoveryKind.StopDjvu
                        ? "  The top of the picture was in the encrypted part and is lost (grey)."
                        : "  Anything before the readable data is lost (grey).");
                foreach (var note in result.Notes)
                    Detail($"  Note: {note}");
                return doc;
            }
            catch (Exception ex) when (WorkGate.IsCancellation(ex))
            {
                return null;
            }
            catch (Exception ex) when (ex is JpegFormatException or JpegEncodeException)
            {
                Log(referenceName != null
                    ? $"  Could not be decoded with the tables of {referenceName}: {ex.Message}"
                    : $"  Could not be decoded with the surviving and the standard tables: {ex.Message}");
            }
        }

        if (options.Reference == null)
            Log("  Try again with a reference photo from the same camera or phone.");
        return null;
    }

    private static string Plural(int count, string one, string? many = null) =>
        count == 1 ? $"1 {one}" : $"{count} {many ?? one + "s"}";

    // ---- Progress and log (callable from any thread) ---------------------------------------------------------------

    /// <summary>Shows what is being done to the current picture; <paramref name="fraction"/> null = no known end.</summary>
    private void Stage(string? text, double? fraction, Phase phase) => OnUiThread(() =>
    {
        if (text != null)
            StageText.Text = text;
        StageBar.IsIndeterminate = fraction == null;
        if (fraction is { } value)
            StageBar.Value = Math.Clamp(value, 0, 1);

        // The overall progress moves on within the picture too, and never goes back.
        double done = phase.From + (phase.To - phase.From) * Math.Clamp(fraction ?? 0, 0, 1);
        if (done > _fileDone)
        {
            _fileDone = done;
            ShowOverallProgress(_fileIndex + done);
        }
    });

    /// <summary>A part of the work on one picture, as a share of the whole picture (rough guesses of the time taken).</summary>
    private readonly record struct Phase(double From, double To);

    private static readonly Phase PhaseRead = new(0, 0.02);
    private static readonly Phase PhaseHeader = new(0.02, 0.3);
    private static readonly Phase PhaseCheck = new(0.3, 0.3);
    private static readonly Phase PhasePlan = new(0.3, 0.75);
    private static readonly Phase PhaseApply = new(0.75, 0.88);
    private static readonly Phase PhaseColours = new(0.88, 0.88);
    private static readonly Phase PhaseFill = new(0.92, 0.92);
    private static readonly Phase PhaseSave = new(0.98, 0.98);

    /// <summary>Shows <paramref name="pictures"/> (whole and partly done) of the total, in the window and on the taskbar.</summary>
    private void ShowOverallProgress(double pictures)
    {
        OverallBar.Value = pictures;
        SetTaskbarProgress(TaskbarItemProgressState.Normal, _items.Count > 0 ? pictures / _items.Count : 0);
    }

    /// <summary>Deletes a partly written output file, if it can.</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Adds a line to the log shown in the window and to the saved log.</summary>
    /// <remarks>
    /// Callable from any thread. The line goes into the saved log at once, so the lines keep the order they were
    /// written in (a worker's last lines before the UI thread's next ones); the log box gets it from
    /// <see cref="FlushLogBox"/> on the UI thread. Queuing each line on the dispatcher instead let a worker's last
    /// lines ("Saved as …", "copied unchanged …") land after the next picture's name.
    /// </remarks>
    private void Log(string line)
    {
        bool queueFlush;
        lock (_fullLog)
        {
            _fullLog.AppendLine(line);
            _pendingLogBox.Enqueue(line);
            queueFlush = !_logFlushQueued;
            _logFlushQueued = true;
        }

        if (Dispatcher.CheckAccess())
            FlushLogBox();
        else if (queueFlush)
            Dispatcher.InvokeAsync(FlushLogBox);
    }

    /// <summary>Adds a line to the saved log only (from any thread, in order with <see cref="Log"/>).</summary>
    private void Detail(string line)
    {
        lock (_fullLog)
            _fullLog.AppendLine(line);
    }

    /// <summary>Shows the log lines written so far in the log box, in order. UI thread only.</summary>
    private void FlushLogBox()
    {
        while (true)
        {
            string[] lines;
            lock (_fullLog)
            {
                if (_pendingLogBox.Count == 0)
                {
                    _logFlushQueued = false;
                    return;
                }

                lines = _pendingLogBox.ToArray();
                _pendingLogBox.Clear();
            }

            foreach (var line in lines)
                AppendToLogBox(line);
        }
    }

    /// <summary>Runs <paramref name="action"/> at once on the UI thread, else queues it there (keeping the order).</summary>
    private void OnUiThread(Action action)
    {
        if (Dispatcher.CheckAccess())
            action();
        else
            Dispatcher.InvokeAsync(action);
    }

    /// <summary>
    /// Appends a line to the log box. It follows the new lines only while it is scrolled to the end, so the part of
    /// the log the user is reading stays put.
    /// </summary>
    private void AppendToLogBox(string line)
    {
        bool atEnd = LogBox.VerticalOffset + LogBox.ViewportHeight >= LogBox.ExtentHeight - 2;
        LogBox.AppendText(line + Environment.NewLine);
        if (atEnd)
            LogBox.ScrollToEnd();
    }

    /// <summary>
    /// Clicking a picture that has been worked on scrolls the log to its part, with the picture's name as the top line,
    /// and highlights the name.
    /// </summary>
    private void ShowLogOfSelected()
    {
        if (_selectingCurrent || FileList.SelectedItem is not BulkRepairItem { LogStart: >= 0 } item
            || item.LogStart >= LogBox.Text.Length)
            return;

        // Scrolling up to a line puts it at the top, so start from the end.
        LogBox.ScrollToEnd();
        LogBox.ScrollToLine(LogBox.GetLineIndexFromCharacterIndex(item.LogStart));
        LogBox.Select(item.LogStart, item.Name.Length);
    }

    private sealed class CallbackProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    /// <summary>Shows the progress of Fix all on one picture in this window.</summary>
    private sealed class FixAllProgress(BulkRepairWindow window, WorkGate gate) : IFixAllProgress
    {
        public WorkGate Gate => gate;

        public Task WaitWhilePausedAsync() => Task.CompletedTask;

        public void ShowPlanning(int done, int rows) =>
            window.Stage($"Fix all: finding what is out of line, row {done} of {rows}…", rows > 0 ? (double)done / rows : 0, PhasePlan);

        public void ShowApplying(int index, int count) =>
            window.Stage($"Fix all: lining up and fixing colours, {index} of {count}…", count > 0 ? (double)index / count : 0, PhaseApply);

        public void ShowSearchingColours() => window.Stage("Fix all: looking for colour shifts…", null, PhaseColours);

        public void ShowSearchingColourStretches() => window.Stage("Fix all: fixing the colours of short stretches…", null, PhaseColours);

        public void AddFix(int fixes, string description, int mcu) => window.Detail($"    {fixes}. {description}");
    }

    // ---- Buttons -----------------------------------------------------------------------------------------------

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        _gate.Stop();
        StageText.Text = "Skipping…";
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => RequestStop();

    private void RequestStop()
    {
        _stopRequested = true;
        _gate.Stop();
        SkipButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        StageText.Text = "Stopping…";
    }

    private void OnOpenOutputClick(object sender, RoutedEventArgs e)
    {
        if (_outputFolder != null && Directory.Exists(_outputFolder))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_outputFolder}\"") { UseShellExecute = true });
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_running)
            return;
        var answer = MessageBox.Show(this, "Stop repairing the folder? The current picture is not saved.", Title,
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        e.Cancel = true;
        if (answer == MessageBoxResult.Yes)
        {
            _closeWhenStopped = true;
            RequestStop();
        }
    }
}
