using MuseRAM.Engine.Protocol;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MuseRAM.App.Tests")]

namespace MuseRAM.App;

public enum EngineConnectionState { Disconnected, Connecting, Connected, VersionMismatch }

// All state belongs to the supplied client context. Timeout continuations return to that context.
public sealed partial class EngineClient : IDisposable
{
    private IEngineClientTransport _channel;
    private readonly SynchronizationContext _context;
    private readonly Dictionary<long, TaskCompletionSource<EngineResponse>> _pending = new();
    private long _nextRequestId;
    private bool _closed;
    private bool _disposed;
    private int _generation;
    private TaskCompletionSource<EngineResponseStatus> _handshake = NewHandshake();
    private static TaskCompletionSource<EngineResponseStatus> NewHandshake() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal long HandshakeAt { get; private set; }
    internal long FirstSnapshotAt { get; private set; }
    public EngineConnectionState State { get; private set; }
    public event Action<EngineResponseStatus>? ConnectionChanged;
    public LocalSettings CurrentSettings => _settingsView.Settings;
    public long SettingsRevision => _settingsView.Revision;
    private string _expectedBuildId = EngineMessage.DefaultBuildId;
    private bool _queryingSettings;
    private EngineCoreSnapshot? _queuedCore;
    private EngineProcessSnapshot? _queuedProcesses;
    private bool _corePosted;
    private bool _processPosted;
    private readonly SettingsView _settingsView = new();
    public EngineCoreSnapshot? LatestSnapshot { get; private set; }
    public EngineProcessSnapshot? LatestProcessSnapshot { get; private set; }
    public event Action<EngineProcessSnapshot>? ProcessSnapshotReceived;
    public EngineResponseStatus ConnectionStatus { get; private set; } = EngineResponseStatus.ChannelClosed;
    public event Action<EngineCoreSnapshot>? SnapshotReceived;
    public event Action<EngineEvent>? EventReceived;

    public EngineClient(IEngineClientTransport channel, SynchronizationContext context)
    {
        _channel = channel;
        _context = context;
        AttachChannel(channel);
    }

    private void AttachChannel(IEngineClientTransport channel)
    {
        var generation = ++_generation;
        channel.Connect(_context, decoded => { if (generation == _generation) Receive(decoded); },
            () => { if (generation == _generation) ClosePending(); });
    }

    public void Connect() => _ = ConnectAsync();
    public Task<EngineResponseStatus> ConnectAsync(int protocolVersion = EngineMessage.CurrentProtocolVersion, string? buildId = null)
    {
        State = EngineConnectionState.Connecting;
        _expectedBuildId = buildId ?? EngineMessage.DefaultBuildId;
        if (!_channel.SendToHost(new() { Kind = EngineMessageKind.Hello, Hello = new(),
            ProtocolVersion = protocolVersion, BuildId = _expectedBuildId })) ClosePending();
        return _handshake.Task;
    }

    public Task<EngineResponseStatus> ReconnectAsync(IEngineClientTransport channel)
    {
        if (_disposed) return Task.FromResult(EngineResponseStatus.ChannelClosed);
        ClosePending();
        _channel.Dispose();
        _channel = channel;
        _closed = false;
        _handshake = NewHandshake();
        LatestSnapshot = null;
        LatestProcessSnapshot = null;
        _settingsView.Reset();
        _queuedCore = null;
        _queuedProcesses = null;
        _corePosted = _processPosted = false;
        _queryingSettings = false;
        AttachChannel(channel);
        return ReconnectCoreAsync();

        async Task<EngineResponseStatus> ReconnectCoreAsync()
        {
            var status = await ConnectAsync(buildId: _expectedBuildId);
            if (status == EngineResponseStatus.Success)
                await SetProcessSubscriptionAsync(_desiredProcessSubscription);
            return status;
        }
    }

    private void Receive(EngineDecodeResult decoded)
    {
        if (_closed) return;
        if (decoded.Status != EngineDecodeStatus.Success)
        {
            if (decoded.Status == EngineDecodeStatus.ProtocolMismatch) FailPending(EngineResponseStatus.ProtocolMismatch);
            return;
        }
        var message = decoded.Message!;
        if (State == EngineConnectionState.VersionMismatch) return;
        if (message.Hello is { } hello)
        {
            if (hello.Status == EngineResponseStatus.Success && message.BuildId != _expectedBuildId)
            {
                FailPending(EngineResponseStatus.ProtocolMismatch);
                return;
            }
            HandshakeAt = System.Diagnostics.Stopwatch.GetTimestamp();
            ConnectionStatus = hello.Status;
            if (hello.Status != EngineResponseStatus.Success) FailPending(hello.Status);
        }
        if (message.Event is { } notification) EventReceived?.Invoke(notification);
        if (message.ProcessSnapshot is { } processes) QueueProcesses(processes);
        if (message.Snapshot is { } snapshot) QueueCore(snapshot);
        if (message.Response is { } response && message.RequestId is { } id && _pending.Remove(id, out var pending))
        {
            if (response.ProcessSnapshot is { } queriedProcesses) AcceptProcessSnapshot(queriedProcesses);
            if (response.Snapshot is { } queried) AcceptSnapshot(queried);
            pending.TrySetResult(response);
        }
    }

    private void AcceptProcessSnapshot(EngineProcessSnapshot snapshot)
    {
        if (LatestProcessSnapshot is not null && snapshot.Revision <= LatestProcessSnapshot.Revision) return;
        LatestProcessSnapshot = snapshot;
        ProcessSnapshotReceived?.Invoke(snapshot);
    }

    private ProcessSubscription _desiredProcessSubscription = new();
    public Task<EngineResponse> SetProcessSubscriptionAsync(ProcessSubscription subscription, bool recordTransitions = true)
    {
        _desiredProcessSubscription = subscription;
        return SendAsync(new(EngineRequestKind.SetProcessSubscription, ProcessSubscription: subscription,
            RecordPreviewTransitions: recordTransitions), TimeSpan.FromSeconds(5));
    }
    public Task<EngineResponse> RefreshPreviewAsync() =>
        SendAsync(new(EngineRequestKind.RefreshPreview), TimeSpan.FromSeconds(5));

    private void AcceptSnapshot(EngineCoreSnapshot snapshot)
    {
        if (snapshot.Settings is { } recovered) _settingsView.Accept(snapshot.SettingsRevision, recovered);
        if (LatestSnapshot is not null && snapshot.Revision <= LatestSnapshot.Revision) return;
        // Reuse the client-owned settings view; the wire snapshot stays revision-only.
        if (snapshot.Settings is null && snapshot.SettingsRevision == _settingsView.Revision)
            snapshot.Settings = _settingsView.Settings;
        LatestSnapshot = snapshot;
        SnapshotReceived?.Invoke(snapshot);
        if (snapshot.Reason == EngineSnapshotReason.Connected && snapshot.Settings is not null)
        {
            FirstSnapshotAt = System.Diagnostics.Stopwatch.GetTimestamp();
            State = EngineConnectionState.Connected;
            _handshake.TrySetResult(EngineResponseStatus.Success);
            ConnectionChanged?.Invoke(ConnectionStatus);
        }
        if (snapshot.Settings is null && snapshot.SettingsRevision > _settingsView.Revision && !_queryingSettings)
            _ = QueryMissingSettingsAsync();
    }

    private void QueueCore(EngineCoreSnapshot snapshot)
    {
        // Accept the full bootstrap before coalescing subsequent sampled state.
        if (snapshot.Reason == EngineSnapshotReason.Connected) { AcceptSnapshot(snapshot); return; }
        if (snapshot.Settings is { } settings) _settingsView.Accept(snapshot.SettingsRevision, settings);
        if (_queuedCore is null || snapshot.Revision > _queuedCore.Revision) _queuedCore = snapshot;
        if (_corePosted) return;
        _corePosted = true;
        var generation = _generation;
        _context.Post(_ =>
        {
            if (generation != _generation || _closed) return;
            _corePosted = false;
            var latest = _queuedCore;
            _queuedCore = null;
            if (latest is not null) AcceptSnapshot(latest);
        }, null);
    }

    private void QueueProcesses(EngineProcessSnapshot snapshot)
    {
        if (_queuedProcesses is null || snapshot.Revision > _queuedProcesses.Revision) _queuedProcesses = snapshot;
        if (_processPosted) return;
        _processPosted = true;
        var generation = _generation;
        _context.Post(_ =>
        {
            if (generation != _generation || _closed) return;
            _processPosted = false;
            var latest = _queuedProcesses;
            _queuedProcesses = null;
            if (latest is not null) AcceptProcessSnapshot(latest);
        }, null);
    }

    private async Task QueryMissingSettingsAsync()
    {
        var generation = _generation;
        _queryingSettings = true;
        try { await GetCoreSnapshotAsync(); }
        finally { if (generation == _generation) _queryingSettings = false; }
    }

    public Task<EngineResponse> ExitEngineAsync() =>
        SendAsync(new(EngineRequestKind.ExitEngine), TimeSpan.FromSeconds(5));
    public Task<EngineResponse> InstallUpdateAsync(string stagedExecutable) =>
        SendAsync(new(EngineRequestKind.InstallUpdate, StagedExecutable: stagedExecutable), TimeSpan.FromSeconds(30));
    public Task<EngineResponse> RequestInterfaceOpenAsync() =>
        SendAsync(new(EngineRequestKind.OpenInterface), TimeSpan.FromSeconds(5));
    public Task<EngineResponse> FlyoutHiddenAsync() =>
        SendAsync(new(EngineRequestKind.FlyoutHidden), TimeSpan.FromSeconds(5));
    public Task<EngineResponse> InterfaceOpenedAsync(InterfaceOpenReport report) =>
        SendAsync(new(EngineRequestKind.InterfaceOpened, InterfaceOpen: report), TimeSpan.FromSeconds(5));
    public Task<EngineResponse> InterfaceReadyAsync() =>
        SendAsync(new(EngineRequestKind.InterfaceReady), TimeSpan.FromSeconds(5));
    public Task<EngineResponse> ShowNotificationAsync(EngineNotification notification) =>
        SendAsync(new(EngineRequestKind.ShowNotification, Notification: notification), TimeSpan.FromSeconds(5));

    public Task<EngineResponse> SetWindowVisibleAsync(bool visible) =>
        SendAsync(new(EngineRequestKind.SetWindowVisible, WindowVisible: visible), Timeout.InfiniteTimeSpan);

    public Task<EngineResponse> GetCoreSnapshotAsync(TimeSpan? timeout = null) =>
        SendAsync(new(EngineRequestKind.GetCoreSnapshot), timeout ?? TimeSpan.FromSeconds(5));

    // Execution has no short timer. A closed channel still completes every pending request.
    public Task<EngineResponse> OptimizeAsync(OptimizeCommand command) =>
        SendAsync(new(EngineRequestKind.Optimize, command), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GlobalReclaimAsync() =>
        SendAsync(new(EngineRequestKind.GlobalReclaim), Timeout.InfiniteTimeSpan);

    private Task<EngineResponse> SendAsync(EngineRequest request, TimeSpan timeout)
    {
        if (_closed || _channel.IsClosed || State == EngineConnectionState.Disconnected) return Task.FromResult(new EngineResponse(EngineResponseStatus.ChannelClosed));
        var generation = _generation;
        // UI responsiveness and update logging may originate on a worker. Pending requests
        // still belong exclusively to the client context, just like responses and timeouts.
        var completion = new TaskCompletionSource<EngineResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _context.Post(async _ =>
        {
            try { completion.TrySetResult(generation == _generation
                ? await SendOnContextAsync(request, timeout) : new(EngineResponseStatus.ChannelClosed)); }
            catch (Exception exception) { completion.TrySetException(exception); }
        }, null);
        return completion.Task;
    }

    private async Task<EngineResponse> SendOnContextAsync(EngineRequest request, TimeSpan timeout)
    {
        if (_closed || _channel.IsClosed) return new(EngineResponseStatus.ChannelClosed);
        if (State == EngineConnectionState.Connecting)
        {
            var status = await _handshake.Task;
            if (status != EngineResponseStatus.Success) return new(status);
        }
        if (_closed || _channel.IsClosed || ConnectionStatus == EngineResponseStatus.ChannelClosed) return new(EngineResponseStatus.ChannelClosed);
        if (ConnectionStatus == EngineResponseStatus.ProtocolMismatch) return new(EngineResponseStatus.ProtocolMismatch);
        var id = ++_nextRequestId;
        var pending = new TaskCompletionSource<EngineResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(id, pending);
        if (!_channel.SendToHost(new() { Kind = EngineMessageKind.Request, RequestId = id,
            Request = request }))
        {
            _pending.Remove(id);
            return new(EngineResponseStatus.ChannelClosed);
        }
        using var timer = new System.Threading.Timer(_ => _context.Post(_ =>
        {
            if (_pending.Remove(id, out var expired)) expired.TrySetResult(new(EngineResponseStatus.Timeout));
        }, null), null, timeout, Timeout.InfiniteTimeSpan);
        return await pending.Task;
    }

    public Task<EngineResponse> AcquireBusyLeaseAsync(string reason, TimeSpan maxDuration) =>
        SendAsync(new(EngineRequestKind.AcquireBusyLease, BusyLease: new(reason, maxDuration)), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> ReleaseBusyLeaseAsync(string id) =>
        SendAsync(new(EngineRequestKind.ReleaseBusyLease, LeaseId: id), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> PrepareDeepReleaseAsync() =>
        SendAsync(new(EngineRequestKind.PrepareDeepRelease), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> ExecuteDeepReleaseAsync(ExecuteDeepReleaseCommand command) =>
        SendAsync(new(EngineRequestKind.ExecuteDeepRelease, DeepRelease: command), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> CompleteDeepReleaseAsync(string id, bool force) =>
        SendAsync(new(EngineRequestKind.CompleteDeepRelease, LeaseId: id, Force: force), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> CheckFreezeAsync(EngineApplicationIdentity identity) =>
        SendAsync(new(EngineRequestKind.CheckFreeze, Identity: identity), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> FreezeAsync(EngineApplicationIdentity identity) =>
        SendAsync(new(EngineRequestKind.Freeze, Identity: identity), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> ThawAsync(EngineApplicationIdentity identity) =>
        SendAsync(new(EngineRequestKind.Thaw, Identity: identity), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> ThawAllAsync() =>
        SendAsync(new(EngineRequestKind.ThawAll), Timeout.InfiniteTimeSpan);

    private void FailPending(EngineResponseStatus status)
    {
        ConnectionStatus = status;
        State = status == EngineResponseStatus.ProtocolMismatch ? EngineConnectionState.VersionMismatch : EngineConnectionState.Disconnected;
        _handshake.TrySetResult(status);
        CancelSettings(status);
        ConnectionChanged?.Invoke(status);
        foreach (var pending in _pending.Values) pending.TrySetResult(new(status));
        _pending.Clear();
    }

    private void ClosePending()
    {
        _closed = true;
        _queuedCore = null;
        _queuedProcesses = null;
        FailPending(EngineResponseStatus.ChannelClosed);
    }

    public void Dispose()
    {
        _disposed = true;
        ClosePending();
        _channel.Dispose();
    }
}
