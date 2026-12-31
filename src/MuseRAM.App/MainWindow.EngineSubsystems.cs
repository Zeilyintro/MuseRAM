using System.Windows;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private void ApplyThawed(EngineThawed notification)
    {
        var shown = notification.Results.Where(result => result.Reason != ThawReason.ProcessGone).ToArray();
        if (shown.Length > 0 && notification.NeedsPrompt)
        {
            var failures = shown.Sum(result => result.ResumeFailures);
            var names = string.Join(", ", shown.Select(result => result.DisplayName).Distinct());
            _state.Status = failures > 0
                ? TF("ThawPartialFormat", names, failures)
                : TF("ThawDoneFormat", names);
        }
        if (!_exitRequested)
        {
            RequestProcessRefresh();
        }
    }

    private void ApplyHealthSample(HealthSampleData sample)
    {
        KeepHealthSelfReading(sample.At, sample.SelfPrivateWorkingSetBytes);
        _currentComposition = sample.Composition;
        if (!_compositionAverage && HealthPage.IsVisible) RenderComposition();
        if (HealthPage.IsVisible) RefreshSystemCleanStatus();
    }
}
