using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MuseRAM.Engine;
using Clipboard = System.Windows.Clipboard;

namespace MuseRAM.App;

// Settings > Report a problem. The report is only ever sent by the user: "Submit" opens a
// prefilled GitHub issue in the browser, "Copy" puts the same text on the clipboard.
public partial class MainWindow
{
    private string[] _feedbackLog = [];

    private void InitializeFeedback() =>
        SettingsFeedbackSection.IsVisibleChanged += async (_, _) =>
        {
            if (SettingsFeedbackSection.IsVisible) await RefreshFeedbackLogAsync();
        };

    /// <summary>Opens the page; the subject is filled in only when the user has not typed anything yet.</summary>
    private void OpenFeedback(string? subject = null)
    {
        OpenSettings("Feedback");
        if (subject is not null && string.IsNullOrWhiteSpace(FeedbackDescriptionBox.Text))
            FeedbackDescriptionBox.Text = subject + Environment.NewLine;
        _ = Dispatcher.BeginInvoke(() =>
        {
            FeedbackDescriptionBox.Focus();
            FeedbackDescriptionBox.CaretIndex = FeedbackDescriptionBox.Text.Length;
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private async Task RefreshFeedbackLogAsync()
    {
        if (_engineClient is { } client && (await client.GetRecentLogAsync()).RecentLog is { } log) _feedbackLog = log;
        RefreshFeedbackPreview();
    }

    private void FeedbackDescriptionBox_OnTextChanged(object sender, TextChangedEventArgs e) => RefreshFeedbackPreview();

    private void FeedbackOption_OnClick(object sender, RoutedEventArgs e)
    {
        FeedbackNamesCheckBox.IsEnabled = FeedbackLogCheckBox.IsChecked == true;
        RefreshFeedbackPreview();
    }

    private async void FeedbackPreviewToggle_OnClick(object sender, RoutedEventArgs e)
    {
        var show = FeedbackPreviewBox.Visibility != Visibility.Visible;
        FeedbackPreviewBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        FeedbackPreviewToggle.SetResourceReference(ContentProperty, show ? "FeedbackHideContent" : "FeedbackShowContent");
        if (show) await RefreshFeedbackLogAsync();
    }

    private void RefreshFeedbackPreview()
    {
        if (FeedbackPreviewBox.Visibility == Visibility.Visible)
            FeedbackPreviewBox.Text = FeedbackReport.Compose(CreateFeedbackContent(), FeedbackLabels());
    }

    private void FeedbackSubmit_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FeedbackDescriptionBox.Text))
        {
            ShowToast(T("FeedbackEmpty"));
            FeedbackDescriptionBox.Focus();
            return;
        }
        SubmitFeedback(CreateFeedbackContent());
    }

    private void SubmitFeedback(FeedbackReport.Content content)
    {
        var labels = FeedbackLabels();
        var link = FeedbackReport.CreateIssueLink(UpdateConfiguration.RepositoryUrl, content, labels);
        // Only a description too long for a link touches the clipboard; dropped old log lines do not.
        var copied = link.DescriptionTruncated && TryCopyFeedback(content, labels);
        try { OpenExternal(link.Url); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            _diagnosticLog.Warning("Unable to open the feedback page.", exception);
            ShowToast(T("FeedbackOpenFailed"), T("FeedbackOpenFailedHint"), ToastKind.Warning);
            return;
        }
        if (copied) ShowToast(T("FeedbackTooLong"), T("FeedbackTooLongHint"));
    }

    private void FeedbackCopy_OnClick(object sender, RoutedEventArgs e)
    {
        if (TryCopyFeedback(CreateFeedbackContent(), FeedbackLabels())) ShowToast(T("FeedbackCopied"), kind: ToastKind.Success);
        else ShowToast(T("HealthReportCopyFailed"), kind: ToastKind.Warning);
    }

    private static bool TryCopyFeedback(FeedbackReport.Content content, FeedbackReport.Labels labels)
    {
        try
        {
            Clipboard.SetText(FeedbackReport.Compose(content, labels));
            return true;
        }
        catch (ExternalException) { return false; }
    }

    private FeedbackReport.Content CreateFeedbackContent()
    {
        string[]? log = null;
        if (FeedbackLogCheckBox.IsChecked == true)
        {
            var keep = FeedbackNamesCheckBox.IsChecked == true;
            var names = keep ? [] : KnownApplicationNames();
            log = _feedbackLog.Select(line => FeedbackReport.Redact(line, keep, names, Environment.UserName, Environment.MachineName)).ToArray();
        }
        return new(FeedbackDescriptionBox.Text, FeedbackSystemCheckBox.IsChecked == true ? FeedbackSystemInfo() : null, log);
    }

    private string[] KnownApplicationNames() => _families
        .SelectMany(family => family.Processes.Select(process => process.Name).Append(family.DisplayName))
        .Concat(_learningData.Records.Select(record => Path.GetFileNameWithoutExtension(record.ExecutablePath) ?? string.Empty))
        .Where(name => !string.IsNullOrWhiteSpace(name))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private string FeedbackSystemInfo()
    {
        var total = _engineClient?.LatestSnapshot?.TotalPhysicalBytes ?? 0;
        var lines = new List<string>
        {
            $"- MuseRAM {AppVersion.Current}",
            $"- {RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})",
            $"- {RuntimeInformation.FrameworkDescription}"
        };
        if (total > 0) lines.Add(string.Create(CultureInfo.InvariantCulture, $"- RAM {total / 1073741824d:0.#} GB"));
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"- DPI {VisualTreeHelper.GetDpi(this).DpiScaleX * 100:0}%"));
        return string.Join('\n', lines);
    }

    private FeedbackReport.Labels FeedbackLabels() => new(T("FeedbackReportDescription"), T("FeedbackReportSystem"),
        T("FeedbackReportLog"), T("FeedbackReportNoLog"), T("FeedbackReportOmittedFormat"), T("FeedbackReportTruncated"));
}
