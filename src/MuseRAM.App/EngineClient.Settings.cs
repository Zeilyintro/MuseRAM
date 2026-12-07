using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public sealed partial class EngineClient
{
    private Task _settingsTail = Task.CompletedTask;
    private int _pendingSettingsCommands;
    private readonly HashSet<TaskCompletionSource<EngineResponse>> _settingsCompletions = new();
    private void CancelSettings(EngineResponseStatus status)
    {
        foreach (var completion in _settingsCompletions) completion.TrySetResult(new(status));
        _settingsCompletions.Clear();
        _settingsTail = Task.CompletedTask;
        _pendingSettingsCommands = 0;
    }
    public bool HasPendingSettingsCommands => _pendingSettingsCommands > 0;

    // All settings commands share one FIFO on the client context; no locks or worker threads.
    private Task<EngineResponse> QueueSettings(Func<EngineRequest> prepare)
    {
        if (_closed || _channel.IsClosed || State == EngineConnectionState.Disconnected) return Task.FromResult(new EngineResponse(EngineResponseStatus.ChannelClosed));
        if (ConnectionStatus == EngineResponseStatus.ProtocolMismatch) return Task.FromResult(new EngineResponse(EngineResponseStatus.ProtocolMismatch));
        var generation = _generation;
        var preceding = _settingsTail;
        var completion = new TaskCompletionSource<EngineResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _settingsTail = completion.Task;
        _pendingSettingsCommands++;
        _settingsCompletions.Add(completion);
        _ = ExecuteAsync();
        return completion.Task;

        async Task ExecuteAsync()
        {
            try
            {
                await preceding;
                if (State == EngineConnectionState.Connecting) await _handshake.Task;
                if (generation != _generation || completion.Task.IsCompleted) return;
                completion.TrySetResult(await SendAsync(prepare(), Timeout.InfiniteTimeSpan));
            }
            catch (Exception exception)
            {
                completion.TrySetResult(new(EngineResponseStatus.InvalidMessage, SettingsResult:
                    new(SettingsResultCode.InvalidRequest, LatestSnapshot?.SettingsRevision ?? 0, Error: exception.Message)));
            }
            finally { if (_settingsCompletions.Remove(completion)) _pendingSettingsCommands--; }
        }
    }

    public Task<EngineResponse> UpdateSettingsAsync(Action<LocalSettings> mutate, params SettingsEffect[] effects) =>
        QueueSettings(() =>
        {
            var snapshot = LatestSnapshot ?? throw new InvalidOperationException("Settings snapshot is unavailable.");
            var before = _settingsView.Settings;
            var draft = before.DeepClone();
            mutate(draft);
            return new(EngineRequestKind.UpdateSettings, SettingsUpdate:
                new(_settingsView.Revision, SettingsMergePatch.Create(before, draft), effects));
        });

    public Task<EngineResponse> GetLongIdleStatusAsync() => SendAsync(new(EngineRequestKind.GetLongIdleStatus), TimeSpan.FromSeconds(5));
    public Task<EngineResponse> SynchronizeStartupRegistrationAsync() =>
        QueueSettings(() => new(EngineRequestKind.SynchronizeStartupRegistration));

    public Task<EngineResponse> SetStartWithWindowsAsync(bool enabled) =>
        QueueSettings(() => new(EngineRequestKind.SetStartWithWindows, StartWithWindows: enabled));
    public Task<EngineResponse> ReplaceSettingsAsync(LocalSettings settings, string? importBackupPath = null)
    {
        var document = settings.DeepClone();
        return QueueSettings(() => new(EngineRequestKind.ReplaceSettings,
            SettingsReplacement: new(document, importBackupPath)));
    }
}
