using System.IO;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private readonly HealthAccumulator _healthAccumulator = new();
    private readonly HealthDataStore _healthStore = new(AppDataPaths.HealthDirectory);
    private readonly object _healthStoreGate = new();
    internal HealthAccumulator HealthAccumulator => _healthAccumulator;

    internal void ObserveHealth()
    {
        if (_currentMemory.TotalPhysicalBytes == 0) return;
        _subsystemHooks?.KeepHealthSelfReading();
        HealthHour? finished;
        try
        {
            finished = _healthAccumulator.Observe(
                DateTimeOffset.Now,
                _currentMemory,
                _families,
                _subsystemHooks?.ReadComposition(),
                _processSampler.LastSelfPrivateWorkingSetBytes,
                _subsystemHooks?.IsHealthWindowVisible ?? false);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Health sample was skipped.", exception);
            return;
        }
        if (finished is null) return;
        _ = Task.Run(() =>
        {
            RunHealthStore(store =>
            {
                store.Append(finished);
                store.Prune(DateTimeOffset.Now);
            }, "append");
            _subsystemHooks?.AfterHealthStored();
        });
    }

    internal void FlushHealth()
    {
        if (_healthAccumulator.Snapshot() is not { } partial) return;
        RunHealthStore(store => store.Append(partial), "flush");
        _healthAccumulator.Reset();
    }

    internal void RunHealthStore(Action<HealthDataStore> action, string operation)
    {
        try
        {
            lock (_healthStoreGate) action(_healthStore);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _diagnosticLog.Warning($"Health data {operation} failed.", exception);
        }
    }

    internal IReadOnlyList<HealthHour> LoadHealthHours(DateTimeOffset now, HealthHour? live)
    {
        IReadOnlyList<HealthHour> stored = Array.Empty<HealthHour>();
        try
        {
            lock (_healthStoreGate) stored = _healthStore.Load(now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _diagnosticLog.Warning("Health data could not be read.", exception);
        }
        return live is null ? stored : HealthDataStore.Merge(stored.Append(live));
    }
}
