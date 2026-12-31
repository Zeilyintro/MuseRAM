using System.IO;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private readonly HealthAccumulator _healthAccumulator = new();
    private readonly HealthDataStore _healthStore = new(AppDataPaths.HealthDirectory);
    private readonly object _healthStoreGate = new();
    private readonly MemoryCompositionReader _healthCompositionReader = new();
    internal Func<MemoryComposition?>? ReadHealthCompositionForTest { get; set; }
    internal Action<string>? HealthSamplingStep { get; set; }
    internal Action? HealthPersistedForTest { get; set; }
    internal bool HealthWindowVisible { get; set; }
    internal Action<Action>? PostToOwner { get; set; }
    internal HealthAccumulator HealthAccumulator => _healthAccumulator;

    internal void ObserveHealth()
    {
        if (_currentMemory.TotalPhysicalBytes == 0) return;
        ObserveSystemClean();
        HealthSamplingStep?.Invoke("keep");
        MemoryComposition? composition;
        HealthSamplingStep?.Invoke("composition");
        if (ReadHealthCompositionForTest is { } read) composition = read();
        else
        {
            try { composition = _healthCompositionReader.Read(_currentMemory, _processSampler.LastCaptureTotals); }
            catch (Exception exception)
            {
                _diagnosticLog.Warning("Memory composition could not be read.", exception);
                composition = null;
            }
        }
        var sampledAt = DateTimeOffset.UtcNow;
        var selfBytes = _processSampler.LastSelfPrivateWorkingSetBytes;
        StateEvent?.Invoke(() => new(Protocol.EngineEventKind.HealthSampled,
            HealthSample: new(sampledAt, selfBytes, composition)));
        HealthSamplingStep?.Invoke("visible");
        HealthHour? finished;
        try
        {
            finished = _healthAccumulator.Observe(
                DateTimeOffset.Now,
                _currentMemory,
                _families,
                composition,
                _processSampler.LastSelfPrivateWorkingSetBytes,
                HealthWindowVisible);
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
            HealthPersistedForTest?.Invoke();
            PostToOwner?.Invoke(() => NotifyStateEvent(Protocol.EngineEventKind.HealthStored));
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
