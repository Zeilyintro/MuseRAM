using System.Diagnostics;
using System.Text.Json;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

// System-level clean items (see SystemClean.cs in Core). Called by optimization and by global
// reclaim; its figures are never added to the working-set totals.
public sealed partial class EngineHost
{
    private static readonly TimeSpan FileCacheRetainedDelay = TimeSpan.FromMinutes(2);
    private readonly SystemCleanStore _systemCleanStore = new();
    private Dictionary<SystemCleanItems, SystemCleanHistory>? _systemCleanHistory;
    // Registry: the outcome shows in the next process capture, which reads its size anyway.
    private long? _registryBytesBeforeClean;
    private DateTimeOffset? _fileCacheRetainedCheckAt;
    /// <summary>
    /// A new installation starts with the suggested items on. Someone who already has settings
    /// keeps theirs and sees the suggestion in the interface instead.
    /// </summary>
    internal void ApplyFirstRunDefaults()
    {
        if (SettingsLoad.FirstRun) _settings.SystemCleanEnabled = SystemCleanPolicy.Recommended;
    }

    internal ISystemCleaner SystemCleaner { get; set; } = new SystemCleaner();
    internal Func<ProcessCaptureTotals>? ReadCaptureTotalsForTest { get; set; }

    internal readonly record struct SystemCleanOutcome(int Succeeded, int Failed, long AvailableBytes, long FreedToIdleBytes)
    {
        public bool Ran => Succeeded + Failed > 0;
    }

    private ProcessCaptureTotals CaptureTotals() => ReadCaptureTotalsForTest?.Invoke() ?? _processSampler.LastCaptureTotals;

    private Dictionary<SystemCleanItems, SystemCleanHistory> SystemCleanHistories()
    {
        if (_systemCleanHistory is { } loaded) return loaded;
        var histories = SystemCleanPolicy.Order.ToDictionary(item => item, item => new SystemCleanHistory(item));
        try
        {
            foreach (var record in _systemCleanStore.Load())
                if (histories.ContainsKey(record.Item)) histories[record.Item] = record;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _diagnosticLog.Warning("System clean records could not be read.", exception);
        }
        return _systemCleanHistory = histories;
    }

    private void SaveSystemCleanHistory()
    {
        try { _systemCleanStore.Save(SystemCleanHistories().Values.Where(record => record.LastRunAt is not null).ToArray()); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _diagnosticLog.Warning("System clean records could not be saved.", exception);
        }
    }

    private void ClearSystemCleanHistory()
    {
        _systemCleanHistory = null;
        _registryBytesBeforeClean = null;
        _fileCacheRetainedCheckAt = null;
        try { _systemCleanStore.Delete(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _diagnosticLog.Warning("System clean records could not be deleted.", exception);
        }
    }

    /// <summary>Runs the items turned on that are due. Sets busy only when something runs, unless the caller already did.</summary>
    internal async Task<SystemCleanOutcome> RunSystemCleanAsync(SystemCleanTrigger trigger, IEngineRunHooks hooks)
    {
        var automatic = trigger == SystemCleanTrigger.Automatic;
        var enabled = trigger is SystemCleanTrigger.Automatic or SystemCleanTrigger.ManualOptimization
            ? _settings.SystemCleanEnabled & SystemCleanPolicy.OptimizationAllowed
            : _settings.SystemCleanEnabled;
        if (enabled == SystemCleanItems.None || automatic && hooks.IsBusy) return default;
        var now = DateTimeOffset.UtcNow;
        var histories = SystemCleanHistories();
        var rules = _settings.SystemCleanRules;
        var candidates = SystemCleanPolicy.Order.Where(item => enabled.HasFlag(item) &&
            (SystemCleanPolicy.RunsAtOnce(item, trigger) || SystemCleanPolicy.CooldownEnd(histories[item], now, rules) is null)).ToArray();
        // Every item still waiting: nothing is even read.
        if (candidates.Length == 0) return default;

        var readings = SystemCleaner.Read((long)_currentMemory.TotalPhysicalBytes, CaptureTotals().RegistryBytes);
        var pressure = !automatic || HasAutomaticMemoryPressure();
        var due = candidates.Where(item =>
            SystemCleanPolicy.Decide(item, trigger, readings, histories[item], pressure, now, rules) == SystemCleanDecision.Run).ToList();
        // Purging the whole list covers its lowest priority.
        if (due.Contains(SystemCleanItems.AllStandby)) due.Remove(SystemCleanItems.LowPriorityStandby);
        if (due.Count == 0) return default;

        if (automatic) hooks.SetBusy(true);
        try
        {
            var cleaner = SystemCleaner;
            var before = _currentMemory;
            var elapsed = new double[due.Count];
            var results = await Task.Run(() => due.Select((item, index) =>
            {
                var started = Stopwatch.GetTimestamp();
                var result = cleaner.Clean(item);
                elapsed[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                return result;
            }).ToArray());
            var finishedAt = DateTimeOffset.UtcNow;
            for (var index = 0; index < results.Length; index++)
            {
                var result = results[index];
                histories[result.Item] = histories[result.Item].Ran(finishedAt, result.Success, result.Bytes);
                if (!result.Success) _diagnosticLog.Warning($"System clean {result.Item} failed: {result.Error}");
                else
                {
                    _diagnosticLog.Info($"System clean {result.Item} ({trigger}): size {Size(readings.For(result.Item))}, " +
                        $"cleaned {Size(result.Bytes)}, {elapsed[index]:0} ms.");
                    if (result.Item == SystemCleanItems.Registry) _registryBytesBeforeClean = readings.Registry;
                    if (result.Item == SystemCleanItems.FileCache) _fileCacheRetainedCheckAt = finishedAt + FileCacheRetainedDelay;
                }
            }
            SaveSystemCleanHistory();
            // What follows (a trim's before/after, the pressure check) must start from the new state.
            if (_memoryStatus.TryGetSnapshot(out var memory))
            {
                _currentMemory = memory;
                _diagnosticLog.Info($"System clean finished: available {Size((long)before.AvailablePhysicalBytes)} to " +
                    $"{Size((long)memory.AvailablePhysicalBytes)}, free before {Size(readings.Free)}.");
                RecordProtocolMemory(memory);
                NotifyCoreSnapshot(EngineSnapshotReason.MemorySample);
            }
            long Sum(SystemCleanItems items) => results.Where(result => items.HasFlag(result.Item)).Sum(result => result.Bytes ?? 0);
            return new(results.Count(result => result.Success), results.Count(result => !result.Success),
                Sum(SystemCleanItems.FileCache | SystemCleanItems.CombinePages | SystemCleanItems.ModifiedPages),
                Sum(SystemCleanItems.LowPriorityStandby | SystemCleanItems.AllStandby));
        }
        finally
        {
            if (automatic) hooks.SetBusy(false);
        }
    }

    private static string Size(long? bytes) => bytes is { } known ? DisplayFormat.Bytes(known) : "unknown";

    private static void ReportSystemClean(IEngineRunHooks hooks, SystemCleanOutcome clean, int succeeded, int skipped, int failed) =>
        hooks.ReportStatus(clean.Failed > 0 ? "GlobalReclaimSystemCleanFailedFormat" : "GlobalReclaimSystemCleanFormat",
            succeeded, skipped, failed, DisplayFormat.Bytes(clean.AvailableBytes), DisplayFormat.Bytes(clean.FreedToIdleBytes), clean.Failed);

    private static void ReportSystemClean(IEngineRunHooks hooks, SystemCleanOutcome clean) =>
        hooks.ReportStatus(clean.Failed > 0 ? "OptimizationSystemCleanFailedFormat" : "OptimizationSystemCleanFormat",
            DisplayFormat.Bytes(clean.AvailableBytes), DisplayFormat.Bytes(clean.FreedToIdleBytes), clean.Failed);

    private bool HasAutomaticMemoryPressure()
    {
        var settings = _settings.ResolveOptimizationSettings(manual: false);
        return settings.IgnoreMemoryPressureThreshold || OptimizationPlanner.HasMemoryPressure(_currentMemory, settings);
    }

    /// <summary>Completes the outcomes that only show some time after the run.</summary>
    private void ObserveSystemClean()
    {
        if (_registryBytesBeforeClean is null && _fileCacheRetainedCheckAt is null) return;
        var now = DateTimeOffset.UtcNow;
        var histories = SystemCleanHistories();
        var changed = false;
        if (_registryBytesBeforeClean is { } before && CaptureTotals().RegistryBytes is { } after)
        {
            _registryBytesBeforeClean = null;
            histories[SystemCleanItems.Registry] = histories[SystemCleanItems.Registry].Measured(before - after);
            changed = true;
        }
        if (_fileCacheRetainedCheckAt is { } checkAt && now >= checkAt)
        {
            _fileCacheRetainedCheckAt = null;
            var history = histories[SystemCleanItems.FileCache];
            // After a sleep the figure would no longer mean "two minutes later".
            if (now - checkAt < TimeSpan.FromMinutes(2) && history.LastBytes is { } cleaned &&
                SystemCleaner.Read((long)_currentMemory.TotalPhysicalBytes, null).FileCache is { } current)
            {
                histories[SystemCleanItems.FileCache] = history.Retained(Math.Max(0, cleaned - current));
                changed = true;
            }
        }
        if (changed) SaveSystemCleanHistory();
    }

    /// <summary>For the health page; read only while it is open.</summary>
    internal SystemCleanStatus[] GetSystemCleanStatus(DateTimeOffset now)
    {
        var readings = SystemCleaner.Read((long)_currentMemory.TotalPhysicalBytes, CaptureTotals().RegistryBytes);
        var histories = SystemCleanHistories();
        var rules = _settings.SystemCleanRules;
        var pressure = HasAutomaticMemoryPressure();
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        return SystemCleanPolicy.Order.Select(item =>
        {
            var history = histories[item];
            var globalOnly = !SystemCleanPolicy.OptimizationAllowed.HasFlag(item);
            var trigger = globalOnly || !_settings.AutoOptimization ? SystemCleanTrigger.ManualGlobalReclaim : SystemCleanTrigger.Automatic;
            var decision = !_settings.SystemCleanEnabled.HasFlag(item)
                ? SystemCleanDecision.Off
                : SystemCleanPolicy.Decide(item, trigger, readings, history, pressure, now, rules);
            if (decision == SystemCleanDecision.Run && trigger == SystemCleanTrigger.ManualGlobalReclaim)
                decision = globalOnly ? SystemCleanDecision.OnGlobalReclaim : SystemCleanDecision.AutomaticOptimizationOff;
            return new SystemCleanStatus(item, readings.For(item), decision, SystemCleanPolicy.CooldownEnd(history, now, rules),
                history.LastRunAt, history.LastFailed, history.LastBytes, history.RetainedBytes,
                history.Day == today ? history.DayBytes : 0, history.Day == today ? history.DayCount : 0, history.Recent ?? []);
        }).ToArray();
    }
}
