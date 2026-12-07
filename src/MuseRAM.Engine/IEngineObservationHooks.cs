namespace MuseRAM.Engine;

// Engine-owned settings transaction and session clock used by observation/persistence.
public interface IEngineObservationHooks
{
    bool TryUpdateSettings(Action<LocalSettings> mutate);
    TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Runtime owns the session clock.");
}
