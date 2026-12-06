using MuseRAM.Core;

namespace MuseRAM.App;

public partial class MainWindow
{
    void IEngineObservationHooks.AfterFamiliesCaptured(IReadOnlyList<ProcessSnapshot> processes)
    {
        ObserveHealth();
        UpdateMemoryCaps(processes);
        ReconcileFreezes();
    }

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

    IReadOnlySet<string> IEngineObservationHooks.CappedComponentKeys => _memoryCaps.CappedComponentKeys;
    IReadOnlySet<string> IEngineObservationHooks.FrozenComponentKeys => _freezes.FrozenComponentKeys;
    bool IEngineObservationHooks.TryUpdateSettings(Action<LocalSettings> mutate) => TryUpdateSettings(mutate);
    TimeSpan IEngineObservationHooks.CurrentSessionUptime() => CurrentSessionUptime();
}
