using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

// Construct and dispose on the engine owner thread. PoC does not create this component.
public sealed class EngineProtocolServer : IDisposable
{
    private readonly EngineHost _engine;
    private readonly EngineRuntime _runtime;
    private readonly IEngineHostTransport _channel;
    private readonly Func<string?, StateCommandResult>? _installUpdate;
    private bool _subscribed;
    public bool IsConnected => _subscribed && !_channel.IsClosed;
    public event Action? ExitRequested;
    public event Action? InterfaceReady;
    public event Action<InterfaceOpenReport>? InterfaceOpened;
    public event Action? InterfaceOpenRequested;
    public event Action? FlyoutHidden;
    public event Action<bool>? WindowVisibilityChanged;
    public event Action<EngineNotification>? NotificationRequested;
    public void SendEvent(EngineEvent notification) => PublishEvent(() => notification);
    private long _sentSettingsRevision = -1;
    private long _revision;
    private long _processRevision;
    private ProcessSubscription _processSubscription = new();
    public long ProcessSnapshotsBuilt { get; private set; }
    public long ProcessSnapshotsEncoded { get; private set; }
    public long SnapshotsBuilt { get; private set; }

    public EngineProtocolServer(EngineHost engine, EngineRuntime runtime, IEngineHostTransport channel,
        Func<string?, StateCommandResult>? installUpdate = null)
    {
        _engine = engine;
        _runtime = runtime;
        _channel = channel;
        _installUpdate = installUpdate;
        channel.HostReceived += Receive;
        channel.HostClosed += OnClosed;
        engine.CoreSnapshotChanged += Publish;
        runtime.RunEvent += PublishEvent;
        engine.FreezeEvent += PublishEvent;
        engine.StateEvent += PublishEvent;
    }

    private async void Receive(EngineDecodeResult decoded)
    {
        if (decoded.Status == EngineDecodeStatus.ProtocolMismatch)
        {
            _engine.DiagnosticLog.Warning("Engine protocol version mismatch; restart MuseRAM.");
            OnClosed();
            _channel.SendToClient(new() { Kind = EngineMessageKind.Hello,
                Hello = new(EngineResponseStatus.ProtocolMismatch) });
            return;
        }
        if (decoded.Status != EngineDecodeStatus.Success || decoded.Message is not { } message) return;
        if (message.Kind == EngineMessageKind.Hello)
        {
            if (!string.Equals(message.BuildId, _runtime.CurrentBuildId, StringComparison.Ordinal))
            {
                _engine.DiagnosticLog.Warning("Engine build mismatch; restart MuseRAM.");
                OnClosed();
                _channel.SendToClient(new() { Kind = EngineMessageKind.Hello, BuildId = _runtime.CurrentBuildId,
                    Hello = new(EngineResponseStatus.ProtocolMismatch) });
                return;
            }
            _subscribed = true;
            _engine.EnsureProtocolMemory();
            _channel.SendToClient(new() { Kind = EngineMessageKind.Hello, BuildId = _runtime.CurrentBuildId, Hello = new() });
            Publish(EngineSnapshotReason.Connected);
        }
        else if (message.Kind == EngineMessageKind.Request)
        {
            if (!_subscribed)
            {
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.InvalidMessage) });
                return;
            }
            if (message.Request?.Command == EngineRequestKind.InstallUpdate)
            {
                var result = _installUpdate?.Invoke(message.Request.StagedExecutable) ?? new(StateResultCode.InvalidRequest);
                // Queue the response before ConnectionClosing so the ordered writer delivers both.
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success, StateResult: result) });
                if (result.Code == StateResultCode.Success) ExitRequested?.Invoke();
            }
            else if (message.Request?.Command is EngineRequestKind.ExitEngine or EngineRequestKind.ShowNotification or EngineRequestKind.InterfaceReady or EngineRequestKind.InterfaceOpened or EngineRequestKind.OpenInterface or EngineRequestKind.FlyoutHidden)
            {
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success) });
                if (message.Request.Command == EngineRequestKind.ExitEngine) ExitRequested?.Invoke();
                else if (message.Request.Command == EngineRequestKind.InterfaceReady) InterfaceReady?.Invoke();
                else if (message.Request.Command == EngineRequestKind.InterfaceOpened && message.Request.InterfaceOpen is { } report) InterfaceOpened?.Invoke(report);
                else if (message.Request.Command == EngineRequestKind.OpenInterface) InterfaceOpenRequested?.Invoke();
                else if (message.Request.Command == EngineRequestKind.FlyoutHidden) FlyoutHidden?.Invoke();
                else if (message.Request.Notification is { } notification) NotificationRequested?.Invoke(notification);
            }
            else if (message.Request is { Command: EngineRequestKind.TransferConfiguration, ConfigTransfer: { } transfer })
            {
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success, ConfigTransfer: _engine.TransferConfiguration(transfer)) });
            }
            else if (message.Request?.Command == EngineRequestKind.ClearDiagnosticData)
            {
                var result = await _engine.ClearDiagnosticDataAsync();
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success, StateResult: result) });
            }
            else if (message.Request is { Command: EngineRequestKind.RefreshObservation or EngineRequestKind.SampleMemory or
                EngineRequestKind.ForegroundProcessChanged or EngineRequestKind.SessionEnding or EngineRequestKind.SetWindowVisible } runtimeRequest)
            {
                var code = StateResultCode.Success;
                switch (runtimeRequest.Command)
                {
                    case EngineRequestKind.RefreshObservation:
                        if (!await _runtime.RefreshSnapshotAsync(runtimeRequest.WaitForRefresh)) code = StateResultCode.NoChange;
                        break;
                    case EngineRequestKind.SampleMemory: _runtime.SampleMemory(); break;
                    case EngineRequestKind.ForegroundProcessChanged when runtimeRequest.ProcessId is > 0:
                        _runtime.OnForegroundProcess(runtimeRequest.ProcessId.Value); break;
                    case EngineRequestKind.SetWindowVisible:
                        _runtime.IsVisible = runtimeRequest.WindowVisible == true;
                        WindowVisibilityChanged?.Invoke(_runtime.IsVisible);
                        break;
                    case EngineRequestKind.SessionEnding: _runtime.OnSessionEnding(); break;
                    default: code = StateResultCode.InvalidRequest; break;
                }
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success, StateResult: new(code)) });
            }
            else if (message.Request is { Command: EngineRequestKind.ChangeLearning or EngineRequestKind.ClearDiagnosticData or
                EngineRequestKind.ClearHealthData or EngineRequestKind.GetLearning or EngineRequestKind.GetHealthHours or
                EngineRequestKind.GetActivityHistory or EngineRequestKind.AddActivityHistory or EngineRequestKind.RecordUiCalibration or EngineRequestKind.GetRuleStates or EngineRequestKind.GetReboundData or EngineRequestKind.ObserveReboundRate or EngineRequestKind.WriteUiLog or EngineRequestKind.GetRecentLog or EngineRequestKind.GetSystemClean or EngineRequestKind.SetHealthWindowVisible } stateRequest)
            {
                var response = ExecuteStateRequest(stateRequest);
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId, Response = response });
            }
            else if (message.Request?.Command == EngineRequestKind.GetLongIdleStatus)
            {
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success, LongIdleStatus: _engine.GetLongIdleStatus()) });
            }
            else if (message.Request?.Command == EngineRequestKind.SynchronizeStartupRegistration)
            {
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success, SettingsResult: _engine.SynchronizeStartupRegistration()) });
            }
            else if (message.Request is { Command: EngineRequestKind.UpdateSettings or EngineRequestKind.SetStartWithWindows or EngineRequestKind.ReplaceSettings } settingsRequest)
            {
                var result = settingsRequest.Command switch
                {
                    EngineRequestKind.UpdateSettings when settingsRequest.SettingsUpdate is { } update => _engine.UpdateSettings(update, _runtime),
                    EngineRequestKind.SetStartWithWindows when settingsRequest.StartWithWindows is { } enabled => _engine.SetStartWithWindows(enabled),
                    EngineRequestKind.ReplaceSettings when settingsRequest.SettingsReplacement is { } replacement => _engine.ReplaceSettings(replacement, _runtime),
                    _ => new SettingsCommandResult(SettingsResultCode.InvalidRequest, _engine.SettingsRevision, Error: "Invalid settings command.")
                };
                var snapshot = BuildSnapshot(EngineSnapshotReason.StateChanged);
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Revision = snapshot.Revision, Response = new(EngineResponseStatus.Success, Snapshot: snapshot, SettingsResult: result) });
            }
            else if (message.Request is { Command: EngineRequestKind.AcquireBusyLease or EngineRequestKind.ReleaseBusyLease or
                EngineRequestKind.PrepareDeepRelease or EngineRequestKind.ExecuteDeepRelease or EngineRequestKind.CompleteDeepRelease or
                EngineRequestKind.CheckFreeze or EngineRequestKind.Freeze or EngineRequestKind.Thaw or EngineRequestKind.ThawAll } interaction)
            {
                EngineResponse response;
                try { response = await ExecuteInteractionAsync(interaction); }
                catch (Exception exception)
                {
                    _engine.DiagnosticLog.Warning("Engine interaction failed.", exception);
                    response = new(EngineResponseStatus.InvalidMessage);
                }
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId, Response = response });
            }
            else if (message.Request?.Command is EngineRequestKind.Optimize or EngineRequestKind.GlobalReclaim)
            {
                var result = message.Request.Command == EngineRequestKind.Optimize
                    ? await _runtime.OptimizeAsync(message.Request.Optimize ?? new())
                    : await _runtime.GlobalReclaimAsync();
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Response = new(EngineResponseStatus.Success, Run: result) });
            }
            else if (message.Request?.Command == EngineRequestKind.SetProcessSubscription)
            {
                _processSubscription = message.Request.ProcessSubscription ?? new();
                ReplyProcesses(message.RequestId, recordTransitions: message.Request.RecordPreviewTransitions);
            }
            else if (message.Request?.Command == EngineRequestKind.RefreshPreview)
            {
                ReplyProcesses(message.RequestId, recordTransitions: message.Request.RecordPreviewTransitions);
            }
            else
            {
                var snapshot = BuildSnapshot(EngineSnapshotReason.StateChanged, forceSettings: true);
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Revision = snapshot.Revision, Response = new(EngineResponseStatus.Success, snapshot) });
            }
        }
    }

    private StateCommandResult SetHealthWindowVisible(bool visible)
    {
        _engine.HealthWindowVisible = visible;
        return new(StateResultCode.Success);
    }

    private StateCommandResult WriteUiLog(UiLogCommand command)
    {
        _engine.DiagnosticLog.WriteUiLog(command);
        return new(StateResultCode.Success);
    }

    private EngineResponse ExecuteStateRequest(EngineRequest request)
    {
        var now = request.QueryTime ?? DateTimeOffset.Now;
        var result = request.Command switch
        {
            EngineRequestKind.ChangeLearning when request.Learning is { } learning => _engine.ChangeLearning(learning),
            EngineRequestKind.ClearDiagnosticData => _engine.ClearDiagnosticData(),
            EngineRequestKind.SetHealthWindowVisible when request.HealthWindowVisible is { } visible => SetHealthWindowVisible(visible),
            EngineRequestKind.ClearHealthData => _engine.ClearHealthData(),
            EngineRequestKind.WriteUiLog when request.UiLog is { } log && Enum.IsDefined(log.Level) => WriteUiLog(log),
            EngineRequestKind.AddActivityHistory when request.HistoryEntry is { } entry && request.HistoryLogText is { } log => _engine.AddActivityHistory(entry, log),
            EngineRequestKind.RecordUiCalibration when request.UiCalibration is { } calibration => _engine.RecordUiCalibration(calibration),
            EngineRequestKind.GetLearning or EngineRequestKind.GetHealthHours or EngineRequestKind.GetActivityHistory or EngineRequestKind.GetRuleStates or EngineRequestKind.GetReboundData or EngineRequestKind.GetRecentLog or EngineRequestKind.GetSystemClean => null,
            EngineRequestKind.ObserveReboundRate when request.ReboundRate is not null => null,
            _ => new StateCommandResult(StateResultCode.InvalidRequest)
        };
        return new(EngineResponseStatus.Success, StateResult: result,
            Learning: request.Command is EngineRequestKind.GetLearning or EngineRequestKind.ChangeLearning ? _engine.GetLearning(now) : null,
            HealthHours: request.Command == EngineRequestKind.GetHealthHours ? _engine.LoadHealthHours(now, _engine.HealthAccumulator.Snapshot()).ToArray() : null,
            Rate: request.Command == EngineRequestKind.ObserveReboundRate && request.ReboundRate is { } rate ? _engine.ObserveReboundRate(rate) : null,
            Rebound: request.Command == EngineRequestKind.GetReboundData ? _engine.GetReboundData(now, request.IncludeGlobalReclaim) : null,
            Rules: request.Command == EngineRequestKind.GetRuleStates ? _engine.GetRuleStates(now) : null,
            History: request.Command is EngineRequestKind.GetActivityHistory or EngineRequestKind.AddActivityHistory ? _engine.ActivityHistory.ToArray() : null,
            RecentLog: request.Command == EngineRequestKind.GetRecentLog ? _engine.DiagnosticLog.RecentEntries() : null,
            SystemClean: request.Command == EngineRequestKind.GetSystemClean ? _engine.GetSystemCleanStatus(now) : null);
    }

    public long EventsBuilt { get; private set; }
    private async Task<EngineResponse> ExecuteInteractionAsync(EngineRequest request)
    {
        switch (request.Command)
        {
            case EngineRequestKind.AcquireBusyLease when request.BusyLease is { } lease:
                return new(EngineResponseStatus.Success, BusyLease: _runtime.AcquireBusyLease(lease.Reason, lease.MaxDuration));
            case EngineRequestKind.ReleaseBusyLease when request.LeaseId is { } releaseId:
                await _runtime.ReleaseBusyLeaseAsync(releaseId);
                return new(EngineResponseStatus.Success, BusyLease: new(BusyLeaseCode.Released, releaseId));
            case EngineRequestKind.PrepareDeepRelease:
                return new(EngineResponseStatus.Success, DeepRelease: await _runtime.PrepareDeepReleaseAsync());
            case EngineRequestKind.ExecuteDeepRelease when request.DeepRelease is { } execute:
                return new(EngineResponseStatus.Success, DeepRelease: await _runtime.ExecuteDeepReleaseAsync(execute));
            case EngineRequestKind.CompleteDeepRelease when request.LeaseId is { } completeId:
                return new(EngineResponseStatus.Success, DeepRelease: await _runtime.CompleteDeepReleaseAsync(completeId, request.Force));
            case EngineRequestKind.CheckFreeze when request.Identity is { } check:
                return new(EngineResponseStatus.Success, Freeze: _runtime.CheckFreeze(check));
            case EngineRequestKind.Freeze when request.Identity is { } freeze:
                return new(EngineResponseStatus.Success, Freeze: _runtime.Freeze(freeze));
            case EngineRequestKind.Thaw when request.Identity is { } thaw:
                return new(EngineResponseStatus.Success, Run: _runtime.Thaw(thaw));
            case EngineRequestKind.ThawAll:
                return new(EngineResponseStatus.Success, Run: _runtime.ThawAll());
            default: return new(EngineResponseStatus.InvalidMessage);
        }
    }

    private void PublishEvent(Func<EngineEvent> create)
    {
        if (!_subscribed || _channel.IsClosed) return;
        EventsBuilt++;
        _channel.SendToClient(new() { Kind = EngineMessageKind.Event, Event = create() });
    }

    private void OnClosed()
    {
        _subscribed = false;
        _processSubscription = new();
        _engine.HealthWindowVisible = false;
        _runtime.IsVisible = false;
        _ = _runtime.ClientDisconnectedAsync();
    }

    private EngineProcessSnapshot? BuildProcesses(bool recordTransitions)
    {
        if (!_subscribed || _channel.IsClosed || !_processSubscription.Processes && !_processSubscription.Preview) return null;
        ProcessSnapshotsBuilt++;
        return _engine.BuildProcessSnapshot(++_processRevision, _processSubscription, recordTransitions);
    }

    private void ReplyProcesses(long? requestId, bool recordTransitions)
    {
        var snapshot = BuildProcesses(recordTransitions);
        if (snapshot is not null) ProcessSnapshotsEncoded++;
        _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = requestId,
            Revision = snapshot?.Revision ?? 0,
            Response = new(EngineResponseStatus.Success, ProcessSnapshot: snapshot) });
    }

    private void Publish(EngineSnapshotReason reason)
    {
        if (!_subscribed || _channel.IsClosed) return;
        var snapshot = BuildSnapshot(reason);
        _channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = snapshot.Revision, Snapshot = snapshot });
        if (reason == EngineSnapshotReason.Observation && BuildProcesses(recordTransitions: true) is { } processes)
        {
            ProcessSnapshotsEncoded++;
            _channel.SendToClient(new() { Kind = EngineMessageKind.ProcessSnapshot, Revision = processes.Revision, ProcessSnapshot = processes });
        }
    }

    internal EngineCoreSnapshot BuildSnapshot(EngineSnapshotReason reason, bool forceSettings = false)
    {
        SnapshotsBuilt++;
        var includeSettings = forceSettings || reason == EngineSnapshotReason.Connected || _sentSettingsRevision != _engine.SettingsRevision;
        if (includeSettings) _sentSettingsRevision = _engine.SettingsRevision;
        var memory = _engine.ProtocolMemory;
        var result = _engine.LastOptimizationResult;
        return new()
        {
            SampledAt = _engine.MemorySampledAt,
            Revision = ++_revision,
            Reason = reason,
            EnginePrivateWorkingSetBytes = _engine.ProcessSampler.LastSelfPrivateWorkingSetBytes,
            EngineOverhead = _engine.ProtocolOverhead,
            AvailablePhysicalBytes = memory.AvailablePhysicalBytes,
            UsedPhysicalBytes = memory.UsedPhysicalBytes,
            TotalPhysicalBytes = memory.TotalPhysicalBytes,
            LoadPercent = memory.LoadPercent,
            CommittedBytes = memory.CommittedBytes,
            CommitLimitBytes = memory.CommitLimitBytes,
            CommitLoadPercent = memory.CommitLoadPercent,
            IsBusy = _runtime.IsBusy,
            ActiveOptimizationRunId = _engine.ActiveOptimizationRunId,
            SessionUptime = _runtime.CurrentSessionUptime(),
            MonitoringInterval = _runtime.MonitoringInterval,
            LastResult = result is null ? null : new(result.WorkingSetReductionBytes, result.NetAvailableBytes),
            LastResultFallbackKey = _engine.LastResultFallbackKey,
            RecentTrimBytes = _engine.RecentTrimBytes,
            RecentNetGainBytes = _engine.RecentNetGainBytes,
            CumulativeTrimBytes = _engine.CumulativeTrimBytes,
            CumulativeNetGainBytes = _engine.CumulativeNetGainBytes,
            Settings = includeSettings ? EngineMessageCodec.CopySettings(_engine.Settings) : null,
            SettingsRevision = _engine.SettingsRevision,
            SettingsLoadError = _engine.SettingsLoad.ErrorMessage,
            SettingsMigrated = _engine.SettingsLoad.Migrated,
            SettingsWriteAvailable = _engine.SettingsWriteAvailable,
            StartupRegistrationError = _engine.StartupRegistrationError,
            ScheduledOptimizationUnavailable = _engine.IsScheduledOptimizationUnavailable(),
            CanRunUnattendedOptimization = _engine.CanRunUnattendedOptimization(),
            ScheduledOptimizationAnchor = _engine.ScheduledOptimizationAnchor,
            GlobalReclaimIntervalAnchor = _engine.GlobalReclaimIntervalAnchor,
            GlobalReclaimStartupDelayCompleted = _engine.GlobalReclaimStartupDelayCompleted,
            LastSuccessfulOptimizationAt = _engine.LastSuccessfulOptimizationAt,
            LastLongIdleEvaluationAt = _engine.LastLongIdleEvaluationAt,
            MemoryCapCount = _engine.MemoryCaps.CappedProcesses.Count,
            BenefitLearningLoadError = _engine.BenefitLearningLoad.ErrorMessage,
            BenefitLearningMigrated = _engine.BenefitLearningLoad.Migrated,
            CaptureDurationMilliseconds = _engine.LastProcessCaptureDuration.TotalMilliseconds,
            CaptureDiagnostics = _engine.LastProcessCaptureDiagnostics,
            AvailableUpdate = _engine.AvailableUpdate,
            EngineStartedAt = _runtime.MuseRamStartedAt,
            FrozenCount = _engine.Freezes.FrozenApplications.Count
        };
    }

    public void Dispose()
    {
        OnClosed();
        _engine.CoreSnapshotChanged -= Publish;
        _runtime.RunEvent -= PublishEvent;
        _engine.FreezeEvent -= PublishEvent;
        _engine.StateEvent -= PublishEvent;
        _channel.HostReceived -= Receive;
        _channel.HostClosed -= OnClosed;
        _channel.Dispose();
    }
}
