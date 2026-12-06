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

    void IEngineObservationHooks.AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory)
    {
        UpdateMemoryMetricsIfDue(memory);
        if (SmoothScroll.IsGliding) _sampleRefreshDeferred = true;
        else UpdateVisibleProcessCollections();
    }

    bool IEngineObservationHooks.TryUpdateSettings(Action<LocalSettings> mutate) => TryUpdateSettings(mutate);
    TimeSpan IEngineObservationHooks.CurrentSessionUptime() => CurrentSessionUptime();
}
