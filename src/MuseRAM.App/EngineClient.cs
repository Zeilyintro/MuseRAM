using MuseRAM.Engine.Protocol;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MuseRAM.App.Tests")]

namespace MuseRAM.App;

// All state belongs to the supplied client context. Timeout continuations return to that context.
public sealed partial class EngineClient : IDisposable
{
    private readonly LoopbackEngineChannel _channel;
    private readonly SynchronizationContext _context;
    private readonly Dictionary<long, TaskCompletionSource<EngineResponse>> _pending = new();
    private long _nextRequestId;
    private bool _closed;
    private readonly SettingsView _settingsView = new();
    public EngineCoreSnapshot? LatestSnapshot { get; private set; }
    public EngineProcessSnapshot? LatestProcessSnapshot { get; private set; }
    public event Action<EngineProcessSnapshot>? ProcessSnapshotReceived;
    public EngineResponseStatus ConnectionStatus { get; private set; } = EngineResponseStatus.ChannelClosed;
    public event Action<EngineCoreSnapshot>? SnapshotReceived;
    public event Action<EngineEvent>? EventReceived;

    public EngineClient(LoopbackEngineChannel channel, SynchronizationContext context)
    {
        _channel = channel;
        _context = context;
        channel.Connect(context, Receive, ClosePending);
    }

    public void Connect() => _channel.SendToHost(new() { Kind = EngineMessageKind.Hello, Hello = new() });

    private void Receive(EngineDecodeResult decoded)
    {
        if (_closed) return;
        if (decoded.Status != EngineDecodeStatus.Success)
        {
            if (decoded.Status == EngineDecodeStatus.ProtocolMismatch) FailPending(EngineResponseStatus.ProtocolMismatch);
            return;
        }
        var message = decoded.Message!;
        if (message.Hello is { } hello)
        {
            ConnectionStatus = hello.Status;
            if (hello.Status != EngineResponseStatus.Success) FailPending(hello.Status);
        }
        if (message.Event is { } notification) EventReceived?.Invoke(notification);
        if (message.ProcessSnapshot is { } processes) AcceptProcessSnapshot(processes);
        if (message.Snapshot is { } snapshot) AcceptSnapshot(snapshot);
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

    public Task<EngineResponse> SetProcessSubscriptionAsync(ProcessSubscription subscription, bool recordTransitions = true) =>
        SendAsync(new(EngineRequestKind.SetProcessSubscription, ProcessSubscription: subscription, RecordPreviewTransitions: recordTransitions), TimeSpan.FromSeconds(5));
    public Task<EngineResponse> RefreshPreviewAsync() =>
        SendAsync(new(EngineRequestKind.RefreshPreview), TimeSpan.FromSeconds(5));

    internal void AcceptInitialSnapshot(EngineCoreSnapshot snapshot)
    {
        _settingsView.Accept(snapshot.SettingsRevision, snapshot.Settings);
        LatestSnapshot = snapshot;
    }

    private void AcceptSnapshot(EngineCoreSnapshot snapshot)
    {
        if (LatestSnapshot is not null && snapshot.Revision <= LatestSnapshot.Revision) return;
        _settingsView.Accept(snapshot.SettingsRevision, snapshot.Settings);
        LatestSnapshot = snapshot;
        SnapshotReceived?.Invoke(snapshot);
    }

    public Task<EngineResponse> GetCoreSnapshotAsync(TimeSpan? timeout = null) =>
        SendAsync(new(EngineRequestKind.GetCoreSnapshot), timeout ?? TimeSpan.FromSeconds(5));

    // Execution has no short timer. A closed channel still completes every pending request.
    public Task<EngineResponse> OptimizeAsync(OptimizeCommand command) =>
        SendAsync(new(EngineRequestKind.Optimize, command), Timeout.InfiniteTimeSpan);
    public Task<EngineResponse> GlobalReclaimAsync() =>
        SendAsync(new(EngineRequestKind.GlobalReclaim), Timeout.InfiniteTimeSpan);

    private Task<EngineResponse> SendAsync(EngineRequest request, TimeSpan timeout)
    {
        // UI responsiveness and update logging may originate on a worker. Pending requests
        // still belong exclusively to the client context, just like responses and timeouts.
        var completion = new TaskCompletionSource<EngineResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _context.Post(async _ =>
        {
            try { completion.TrySetResult(await SendOnContextAsync(request, timeout)); }
            catch (Exception exception) { completion.TrySetException(exception); }
        }, null);
        return completion.Task;
    }

    private async Task<EngineResponse> SendOnContextAsync(EngineRequest request, TimeSpan timeout)
    {
        if (_closed || _channel.IsClosed) return new(EngineResponseStatus.ChannelClosed);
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
        foreach (var pending in _pending.Values) pending.TrySetResult(new(status));
        _pending.Clear();
    }

    private void ClosePending()
    {
        _closed = true;
        FailPending(EngineResponseStatus.ChannelClosed);
    }

    public void Dispose()
    {
        ClosePending();
        _channel.Dispose();
    }
}
