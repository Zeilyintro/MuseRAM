using MuseRAM.Core;

namespace MuseRAM.Engine;

// Called synchronously at the same points as the original UI-thread observation loop.
public interface IEngineObservationHooks
{
    void AfterFamiliesCaptured(IReadOnlyList<ProcessSnapshot> processes);
    void AfterRuleStatesObserved();
    void AfterReboundHistoryObserved();
    void AfterBenefitLearningObserved();
    void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory);
    IReadOnlySet<string> CappedComponentKeys { get; }
    IReadOnlySet<string> FrozenComponentKeys { get; }
    bool TryUpdateSettings(Action<LocalSettings> mutate);
    TimeSpan CurrentSessionUptime();
}
