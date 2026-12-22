using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MuseRAM.Engine;
using Button = System.Windows.Controls.Button;
using ProgressBar = System.Windows.Controls.ProgressBar;

namespace MuseRAM.App;

/// <summary>Download progress of an update: percentage, bar, size and speed, then "installing".</summary>
public sealed class UpdateProgressDialog : IProgress<UpdateDownloadProgress>
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(200);
    private readonly Func<string, string> _text;
    private readonly Window _dialog;
    private readonly TextBlock _status;
    private readonly TextBlock _percent;
    private readonly TextBlock _detail;
    private readonly ProgressBar _bar;
    private readonly Button _cancel;
    private readonly DispatcherTimer _timer;
    private readonly DownloadRateMeter _rate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    // Written by the download on a worker thread, read by the timer on the UI thread.
    private volatile UpdateDownloadProgress? _latest;
    private bool _finished;

    public UpdateProgressDialog(Window? owner, Version version, Func<string, string> text, Action cancel)
    {
        _text = text;
        _dialog = new Window
        {
            Owner = owner, Title = text("UpdateDialogTitle"), Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };

        _status = new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, text("UpdateDownloadingFormat"), version),
            FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        };
        _percent = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 0, 0, 0) };
        _percent.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        var heading = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(_percent, Dock.Right);
        heading.Children.Add(_percent);
        heading.Children.Add(_status);

        _bar = new ProgressBar { Height = 6, Margin = new Thickness(0, 12, 0, 0) };
        _bar.SetResourceReference(FrameworkElement.StyleProperty, "AnalysisBarStyle");
        System.Windows.Automation.AutomationProperties.SetName(_bar, _status.Text);

        _detail = new TextBlock { Text = text("UpdateConnecting"), Margin = new Thickness(0, 10, 0, 0) };
        _detail.SetResourceReference(FrameworkElement.StyleProperty, "CaptionStyle");

        _cancel = new Button { Content = text("Cancel"), MinWidth = 96, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        _cancel.SetResourceReference(FrameworkElement.StyleProperty, "ButtonStyle");
        _cancel.Click += (_, _) => _dialog.Close();

        var body = new StackPanel { Margin = new Thickness(22, 18, 22, 20) };
        body.Children.Add(heading);
        body.Children.Add(_bar);
        body.Children.Add(_detail);
        body.Children.Add(_cancel);
        _dialog.Content = body;
        // Cancel, the close button and Escape all stop the download; once it is installing they only hide the window.
        _dialog.Closing += (_, _) =>
        {
            _timer!.Stop();
            if (_finished) return;
            _finished = true;
            cancel();
        };
        InputModality.Attach(_dialog);
        DialogChrome.Apply(_dialog);

        _timer = new DispatcherTimer(DispatcherPriority.Normal, _dialog.Dispatcher) { Interval = RefreshInterval };
        _timer.Tick += (_, _) => Refresh();
    }

    public Window Window => _dialog;

    public void Show()
    {
        _timer.Start();
        _dialog.Show();
    }

    public void Report(UpdateDownloadProgress value) => _latest = value;

    /// <summary>The package is verified and handed to the engine; from here it can no longer be cancelled.</summary>
    public void ShowInstalling()
    {
        if (_finished) return;
        _finished = true;
        _timer.Stop();
        _bar.Visibility = Visibility.Visible;
        SetBar(100);
        _percent.Text = "100%";
        _status.Text = _text("UpdateInstalling");
        _detail.Text = _text("UpdateInstallingHint");
        _cancel.IsEnabled = false;
    }

    public void Close()
    {
        _finished = true;
        _timer.Stop();
        _dialog.Close();
    }

    public void Refresh()
    {
        if (_finished || _latest is not { } latest) return;
        var speed = _rate.Update(_clock.Elapsed, latest.ReceivedBytes);
        var received = Megabytes(latest.ReceivedBytes);
        if (latest.TotalBytes is > 0 and var total)
        {
            // Rounded down, so 100% never shows before the last byte.
            var percent = Math.Clamp(latest.ReceivedBytes * 100 / total, 0, 100);
            _percent.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
            SetBar(percent);
            received += " / " + Megabytes(total);
        }
        else _bar.Visibility = Visibility.Collapsed;
        _detail.Text = received + " MB · " + (speed > 0 ? FormatSpeed(speed) : _text("UpdateWaitingForData"));
    }

    private void SetBar(double value)
    {
        if (!MotionPolicy.Current.IsEnabled) _bar.Value = value;
        else _bar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new DoubleAnimation(value, RefreshInterval));
    }

    private static string Megabytes(long bytes) => (bytes / 1048576d).ToString("0.0", CultureInfo.InvariantCulture);

    public static string FormatSpeed(double bytesPerSecond) => bytesPerSecond >= 1048576
        ? (bytesPerSecond / 1048576).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s"
        : (bytesPerSecond / 1024).ToString("0", CultureInfo.InvariantCulture) + " KB/s";
}

/// <summary>Average speed over the last few seconds; falls to zero when no data arrives.</summary>
public sealed class DownloadRateMeter
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
    private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();

    public double Update(TimeSpan at, long totalBytes)
    {
        _samples.Enqueue((at, totalBytes));
        while (_samples.Count > 2 && at - _samples.Peek().At > Window) _ = _samples.Dequeue();
        var (firstAt, firstBytes) = _samples.Peek();
        var seconds = (at - firstAt).TotalSeconds;
        // The first moments have nothing to compare with: count from the start of the download.
        if (seconds <= 0) return at.TotalSeconds > 0 ? totalBytes / at.TotalSeconds : 0;
        return Math.Max(0, totalBytes - firstBytes) / seconds;
    }
}
