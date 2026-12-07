using MuseRAM.Core;

namespace MuseRAM.Engine;

// Called synchronously at the same points as the original UI-thread observation loop.
public interface IEngineObservationHooks
{
    // Compatibility for direct host/runtime consumers. The window uses protocol events.
    void AfterRuleStatesObserved() { }
    void AfterReboundHistoryObserved() { }
    void AfterBenefitLearningObserved() { }
    void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory);
    bool TryUpdateSettings(Action<LocalSettings> mutate);
    TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Runtime owns the session clock.");
}
