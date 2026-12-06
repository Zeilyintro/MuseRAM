using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineRuntime
{
    public void LoadProgressAndReboundHistory(Action<string, long>? reportMetric = null)
    {
        if (_engine.Settings.RuntimeProgressPersistenceEnabled)
        {
            var loaded = _engine.RuntimeProgressStore.LoadWithStatus(DateTimeOffset.UtcNow);
            if (loaded.Progress is { } progress) LoadRuntimeProgress(progress, DateTimeOffset.UtcNow, reportMetric);
            if (!string.IsNullOrWhiteSpace(loaded.ErrorMessage))
                _engine.DiagnosticLog.Warning($"Runtime progress was ignored: {loaded.ErrorMessage}");
        }
        var rebound = _engine.ReboundHistoryStore.LoadWithStatus(DateTimeOffset.UtcNow);
        if (rebound.History is { } history) _engine.LoadReboundHistory(history);
        if (!string.IsNullOrWhiteSpace(rebound.ErrorMessage))
            _engine.DiagnosticLog.Warning($"Rebound history was ignored: {rebound.ErrorMessage}");
        _engine.LastRuntimeProgressSaveAt = DateTimeOffset.UtcNow;
    }

    public void LoadRuntimeProgress(RuntimeProgressDocument progress, DateTimeOffset now,
        Action<string, long>? reportMetric = null) =>
        _engine.LoadRuntimeProgress(progress, now, ref _restoredSessionUptime, reportMetric);

    public void LoadActivityHistory() => _engine.ActivityHistory.AddRange(_engine.HistoryStore.Load());
    public void LiftCapsLeftByPreviousRun() => _engine.LiftCapsLeftByPreviousRun();
    public void ResumeFreezesLeftByPreviousRun() => _engine.ResumeFreezesLeftByPreviousRun();
    public void PruneHealth() =>
        _ = Task.Run(() => _engine.RunHealthStore(store => store.Prune(DateTimeOffset.Now), "prune"));
    public void OnSessionEnding() => _engine.ReportThaw(_engine.Freezes.ThawAll(ThawReason.SessionEnding));

    public void OnForegroundProcess(int pid)
    {
        _engine.ThawOnForeground(pid);
        var action = _engine.MemoryCaps.LiftProcess(pid, MemoryCapLiftReason.Foreground);
        if (action is not null) _engine.ReportMemoryCapActions(new[] { action });
    }

    public async Task DrainRefreshAsync()
    {
        _shutdownRequested = true;
        // Wait for every waiter too, rather than only the last task registered by a caller.
        await _activeCommand;
        await ClientDisconnectedAsync();
        await _activeRefresh;
        await _refreshGate.WaitAsync();
        _refreshGate.Release();
    }

    // Split at the host's foreground-hook removal and UI timer shutdown boundaries.
    public void BeginShutdown() => _engine.ShutdownFreeze();
    public void SaveShutdownState()
    {
        if (_shutdownPrepared) return;
        _shutdownPrepared = true;
        _engine.ReportMemoryCapActions(_engine.MemoryCaps.LiftAll(MemoryCapLiftReason.Exit));
        _engine.SynchronizeReboundRunHistory(DateTimeOffset.Now);
        _engine.SaveReboundHistoryIfDue(DateTimeOffset.Now, force: true);
        _engine.SaveRuntimeProgressIfDue(this, force: true);
        _engine.FlushHealth();
    }
    public void StopMonitoring() => _monitorTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    public void CompleteShutdown() => _engine.FlushCalibrationWrites();

    public async Task ShutdownAsync()
    {
        await DrainRefreshAsync();
        BeginShutdown();
        SaveShutdownState();
        StopMonitoring();
        CompleteShutdown();
    }

    public void Dispose()
    {
        _disposed = true;
        _monitorTimer?.Dispose();
        _busyLease?.Timer?.Dispose();
        _refreshGate.Dispose();
    }
}
