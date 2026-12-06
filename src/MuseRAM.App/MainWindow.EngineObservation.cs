using MuseRAM.Core;

namespace MuseRAM.App;

public partial class MainWindow
{
    void IEngineObservationHooks.AfterRuleStatesObserved()
    {
        RefreshProtectedList();
        RefreshApplicationRuleList();
    }

    void IEngineObservationHooks.AfterReboundHistoryObserved() => UpdateApplicationReboundSummary();

    void IEngineObservationHooks.AfterBenefitLearningObserved()
    {
        UpdateBenefitLearningStatus();
        if (SmoothScroll.IsGliding) _sampleRefreshDeferred = true;
        else RefreshProtectedList();
    }

    // Core metrics and the following list projection run together in the posted snapshot handler.
    void IEngineObservationHooks.AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory) { }

    bool IEngineObservationHooks.TryUpdateSettings(Action<LocalSettings> mutate) => TryUpdateSettings(mutate);
    TimeSpan IEngineObservationHooks.CurrentSessionUptime() => CurrentSessionUptime();
}
