using MuseRAM.Engine.Protocol;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MuseRAM.App.Tests")]

namespace MuseRAM.App;

// All state belongs to the supplied client context. Timeout continuations return to that context.
public sealed class EngineClient : IDisposable
{
    private readonly LoopbackEngineChannel _channel;
    private readonly SynchronizationContext _context;
    private readonly Dictionary<long, TaskCompletionSource<EngineResponse>> _pending = new();
    private long _nextRequestId;
    private bool _closed;
    public EngineCoreSnapshot? LatestSnapshot { get; private set; }
    public EngineResponseStatus ConnectionStatus { get; private set; } = EngineResponseStatus.ChannelClosed;
    public event Action<EngineCoreSnapshot>? SnapshotReceived;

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
        if (message.Snapshot is { } snapshot) AcceptSnapshot(snapshot);
        if (message.Response is { } response && message.RequestId is { } id && _pending.Remove(id, out var pending))
        {
            if (response.Snapshot is { } queried) AcceptSnapshot(queried);
            pending.TrySetResult(response);
        }
    }

    private void AcceptSnapshot(EngineCoreSnapshot snapshot)
    {
        if (LatestSnapshot is not null && snapshot.Revision <= LatestSnapshot.Revision) return;
        LatestSnapshot = snapshot;
        SnapshotReceived?.Invoke(snapshot);
    }

    public async Task<EngineResponse> GetCoreSnapshotAsync(TimeSpan? timeout = null)
    {
        if (_closed || _channel.IsClosed) return new(EngineResponseStatus.ChannelClosed);
        if (ConnectionStatus == EngineResponseStatus.ProtocolMismatch) return new(EngineResponseStatus.ProtocolMismatch);
        var id = ++_nextRequestId;
        var pending = new TaskCompletionSource<EngineResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(id, pending);
        if (!_channel.SendToHost(new() { Kind = EngineMessageKind.Request, RequestId = id,
            Request = new(EngineRequestKind.GetCoreSnapshot) }))
        {
            _pending.Remove(id);
            return new(EngineResponseStatus.ChannelClosed);
        }
        using var timer = new System.Threading.Timer(_ => _context.Post(_ =>
        {
            if (_pending.Remove(id, out var expired)) expired.TrySetResult(new(EngineResponseStatus.Timeout));
        }, null), null, timeout ?? TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        return await pending.Task;
    }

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
