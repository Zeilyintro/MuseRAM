using System.Windows;
using MuseRAM.Core;

namespace MuseRAM.App;

public partial class MainWindow : IEngineSubsystemHooks
{
    void IEngineSubsystemHooks.AfterThaw(IReadOnlyList<ThawResult> results, bool announce)
    {
        var shown = results.Where(result => result.Reason != ThawReason.ProcessGone).ToArray();
        if (shown.Length > 0 && (announce || shown.Any(result => result.Reason is ThawReason.Foreground or ThawReason.NewProcess)))
        {
            var failures = shown.Sum(result => result.ResumeFailures);
            var names = string.Join(", ", shown.Select(result => result.Application.DisplayName).Distinct());
            _state.Status = failures > 0
                ? TF("ThawPartialFormat", names, failures)
                : TF("ThawDoneFormat", names);
        }
        if (!_exitRequested)
        {
            UpdateProcessRows();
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
