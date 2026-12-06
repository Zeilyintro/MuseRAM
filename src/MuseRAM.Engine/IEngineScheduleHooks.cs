namespace MuseRAM.Engine;

// Scheduling keeps the caller's observation context and creates a fresh run context per run.
public interface IEngineScheduleHooks
{
    bool IsBusy { get; }
    IEngineObservationHooks ObservationHooks { get; }
    IEngineRunHooks CreateRunHooks();
    DateTimeOffset ApplicationRuleMuseRamStartedAt();
}
