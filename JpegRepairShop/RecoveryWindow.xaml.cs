using System.ComponentModel;
using System.Windows;

namespace JpegRepairShop;

/// <summary>
/// Progress and result of recovering a file whose header is damaged, or encrypted by ransomware. While the search
/// runs, Cancel (or closing the window) cancels <see cref="Token"/>. Afterwards it shows the outcome and offers to
/// try again with a reference photo: <see cref="WaitForChoiceAsync"/> tells the caller whether the user asked for
/// that or closed the window.
/// </summary>
public partial class RecoveryWindow : Window
{
    private CancellationTokenSource _cancel = new();
    private TaskCompletionSource<bool>? _choice; // set while the outcome is shown: true = reference photo, false = close
    private bool _running;
    private bool _closed;

    public RecoveryWindow()
    {
        InitializeComponent();
        Progress = new Progress<double>(value => ProgressBar.Value = value);
    }

    /// <summary>Reports the share of the search done (0..1) to the progress bar; create and use on the UI thread.</summary>
    public IProgress<double> Progress { get; }

    /// <summary>Cancelled when the user cancels the running search.</summary>
    public CancellationToken Token => _cancel.Token;

    /// <summary>Sets the window title and the explanation at the top.</summary>
    public void SetIntro(string title, string heading, string text)
    {
        Title = title;
        IntroHeading.Text = heading;
        IntroText.Text = text;
    }

    /// <summary>Shows the progress bar for a new search.</summary>
    public void BeginRun(string status)
    {
        _cancel = new CancellationTokenSource();
        _running = true;
        StatusText.Text = status;
        StatusText.FontWeight = FontWeights.Normal;
        ProgressBar.Value = 0;
        ProgressBar.Visibility = Visibility.Visible;
        ResultText.Visibility = Visibility.Collapsed;
        ReferenceButton.Visibility = Visibility.Collapsed;
        CloseButton.Content = "Cancel";
    }

    /// <summary>Shows the outcome of a search and offers a reference photo.</summary>
    public void ShowOutcome(string heading, string details)
    {
        _running = false;
        StatusText.Text = heading;
        StatusText.FontWeight = FontWeights.SemiBold;
        ProgressBar.Visibility = Visibility.Collapsed;
        ResultText.Text = details;
        ResultText.Visibility = Visibility.Visible;
        ReferenceButton.Visibility = Visibility.Visible;
        CloseButton.Content = "Close";
    }

    /// <summary>Waits until the user picks "Select reference photo…" (true) or closes the window (false).</summary>
    public Task<bool> WaitForChoiceAsync()
    {
        if (_closed)
            return Task.FromResult(false);
        _choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _choice.Task;
    }

    private void OnReferenceClick(object sender, RoutedEventArgs e) => _choice?.TrySetResult(true);

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _closed = true;
        if (_running)
            _cancel.Cancel();
        _choice?.TrySetResult(false);
    }
}
