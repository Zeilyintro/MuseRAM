using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

// Construct and dispose on the engine owner thread. PoC does not create this component.
public sealed class EngineProtocolServer : IDisposable
{
    private readonly EngineHost _engine;
    private readonly EngineRuntime _runtime;
    private readonly LoopbackEngineChannel _channel;
    private bool _subscribed;
    private long _revision;
    private long _processRevision;
    private ProcessSubscription _processSubscription = new();
    public long ProcessSnapshotsBuilt { get; private set; }
    public long ProcessSnapshotsEncoded { get; private set; }
    public long SnapshotsBuilt { get; private set; }

    public EngineProtocolServer(EngineHost engine, EngineRuntime runtime, LoopbackEngineChannel channel)
    {
        _engine = engine;
        _runtime = runtime;
        _channel = channel;
        channel.HostReceived += Receive;
        channel.HostClosed += OnClosed;
        engine.CoreSnapshotChanged += Publish;
        runtime.RunEvent += PublishEvent;
    }

    private async void Receive(EngineDecodeResult decoded)
    {
        if (decoded.Status == EngineDecodeStatus.ProtocolMismatch)
        {
            _channel.SendToClient(new() { Kind = EngineMessageKind.Hello,
                Hello = new(EngineResponseStatus.ProtocolMismatch) });
            return;
        }
        if (decoded.Status != EngineDecodeStatus.Success || decoded.Message is not { } message) return;
        if (message.Kind == EngineMessageKind.Hello)
        {
            _subscribed = true;
            _engine.EnsureProtocolMemory();
            _channel.SendToClient(new() { Kind = EngineMessageKind.Hello, Hello = new() });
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
            if (message.Request?.Command is EngineRequestKind.Optimize or EngineRequestKind.GlobalReclaim)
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
                var snapshot = BuildSnapshot(EngineSnapshotReason.StateChanged);
                _channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = message.RequestId,
                    Revision = snapshot.Revision, Response = new(EngineResponseStatus.Success, snapshot) });
            }
        }
    }

    public long EventsBuilt { get; private set; }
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

    private EngineCoreSnapshot BuildSnapshot(EngineSnapshotReason reason)
    {
        SnapshotsBuilt++;
        var memory = _engine.ProtocolMemory;
        var result = _engine.LastOptimizationResult;
        return new()
        {
            SampledAt = _engine.MemorySampledAt,
            Revision = ++_revision,
            Reason = reason,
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
            Settings = EngineMessageCodec.CopySettings(_engine.Settings),
            SettingsRevision = _engine.SettingsRevision,
            MemoryCapCount = _engine.MemoryCaps.CappedProcesses.Count,
            FrozenCount = _engine.Freezes.FrozenApplications.Count
        };
    }

    public void Dispose()
    {
        _subscribed = false;
        _engine.CoreSnapshotChanged -= Publish;
        _runtime.RunEvent -= PublishEvent;
        _channel.HostReceived -= Receive;
        _channel.HostClosed -= OnClosed;
        _channel.Dispose();
    }
}
