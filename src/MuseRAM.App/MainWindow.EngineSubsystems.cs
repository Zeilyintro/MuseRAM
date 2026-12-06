using System.Windows;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow : IEngineSubsystemHooks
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

    void IEngineSubsystemHooks.KeepHealthSelfReading() => KeepHealthSelfReading();
    MemoryComposition? IEngineSubsystemHooks.ReadComposition() => ReadComposition();
    bool IEngineSubsystemHooks.IsHealthWindowVisible => IsVisible && WindowState != WindowState.Minimized;

    void IEngineSubsystemHooks.AfterHealthStored()
    {
        Dispatcher.BeginInvoke(() =>
        {
            RefreshHealthBadge();
            if (HealthPage.IsVisible) RefreshHealthReport();
        });
    }
}
