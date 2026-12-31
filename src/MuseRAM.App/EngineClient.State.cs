using MuseRAM.Engine.Protocol;
using MuseRAM.Core;

namespace MuseRAM.App;

public sealed partial class EngineClient
{
    internal async Task DrainStateRequestsAsync()
    {
        await _settingsTail;
        await _stateQueue;
        // A round trip also drains previously posted telemetry and UI log messages.
        await GetCoreSnapshotAsync();
        // A diagnostic clear can still be awaiting its old write queue after that barrier.
        await Task.WhenAll(_pending.Values.Select(pending => pending.Task).ToArray());
    }

    public Task<EngineResponse> RefreshObservationAsync(bool waitForRefresh) =>
        SendAsync(new(EngineRequestKind.RefreshObservation, WaitForRefresh: waitForRefresh), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> SampleMemoryAsync() => SendAsync(new(EngineRequestKind.SampleMemory), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> ForegroundProcessChangedAsync(int processId) =>
        SendAsync(new(EngineRequestKind.ForegroundProcessChanged, ProcessId: processId), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> SessionEndingAsync() => SendAsync(new(EngineRequestKind.SessionEnding), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> SetHealthWindowVisibleAsync(bool visible) =>
        SendAsync(new(EngineRequestKind.SetHealthWindowVisible, HealthWindowVisible: visible), Timeout.InfiniteTimeSpan);
    public UiLogWriter DiagnosticLog => new(this);
    public sealed class UiLogWriter(EngineClient client) : IDiagnosticWriter
    {
        public void Info(string message) => Write(UiLogLevel.Info, message, null);
        public void Warning(string message, Exception? exception = null) => Write(UiLogLevel.Warning, message, exception);
        public void Error(string message, Exception? exception = null) => Write(UiLogLevel.Error, message, exception);
        private void Write(UiLogLevel level, string message, Exception? exception) =>
            _ = client.SendAsync(new(EngineRequestKind.WriteUiLog,
                UiLog: new(level, message, exception is EngineTransferException transfer ? transfer.RemoteType : exception?.GetType().Name, exception?.Message)), Timeout.InfiniteTimeSpan);
    }

    private Task _stateQueue = Task.CompletedTask;
    private Task<EngineResponse> QueueStateAsync(EngineRequest request)
    {
        var generation = _generation;
        var previous = _stateQueue;
        var next = ExecuteAsync();
        _stateQueue = next;
        return next;
        async Task<EngineResponse> ExecuteAsync()
        {
            try { await previous; } catch { /* A failed transport must not stall later requests. */ }
            if (generation != _generation) return new(EngineResponseStatus.ChannelClosed);
            return await SendAsync(request, Timeout.InfiniteTimeSpan);
        }
    }

    public Task<EngineResponse> ChangeLearningAsync(LearningCommand command) =>
        QueueStateAsync(new(EngineRequestKind.ChangeLearning, Learning: command));
    public Task<EngineResponse> ObserveReboundRateAsync(MemorySnapshot memory, DateTimeOffset at) =>
        SendAsync(new(EngineRequestKind.ObserveReboundRate, ReboundRate: new(memory, at)), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GetReboundDataAsync(DateTimeOffset now, bool includeGlobal = false) =>
        SendAsync(new(EngineRequestKind.GetReboundData, QueryTime: now, IncludeGlobalReclaim: includeGlobal), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GetRuleStatesAsync() => SendAsync(new(EngineRequestKind.GetRuleStates), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GetSystemCleanAsync() => SendAsync(new(EngineRequestKind.GetSystemClean), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GetLearningAsync() => SendAsync(new(EngineRequestKind.GetLearning), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GetRecentLogAsync() => SendAsync(new(EngineRequestKind.GetRecentLog), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> ClearDiagnosticDataAsync() => SendAsync(new(EngineRequestKind.ClearDiagnosticData), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> ClearHealthDataAsync() => SendAsync(new(EngineRequestKind.ClearHealthData), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GetHealthHoursAsync(DateTimeOffset now) => SendAsync(new(EngineRequestKind.GetHealthHours, QueryTime: now), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GetActivityHistoryAsync() => SendAsync(new(EngineRequestKind.GetActivityHistory), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> AddActivityHistoryAsync(ActivityHistoryEntry entry, string logText) =>
        QueueStateAsync(new(EngineRequestKind.AddActivityHistory, HistoryEntry: entry, HistoryLogText: logText));
    public Task<EngineResponse> RecordUiCalibrationAsync(UiCalibrationCommand command) =>
        SendAsync(new(EngineRequestKind.RecordUiCalibration, UiCalibration: command), Timeout.InfiniteTimeSpan);
}
