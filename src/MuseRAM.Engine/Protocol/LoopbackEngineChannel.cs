namespace MuseRAM.Engine.Protocol;

// Endpoints are owned by their supplied contexts; only framed bytes cross the boundary.
public sealed class LoopbackEngineChannel(SynchronizationContext hostContext) : IEngineTransport
{
    private SynchronizationContext? _clientContext;
    private Action<EngineDecodeResult>? _clientHandler;
    private Action? _clientClosed;
    private volatile bool _closed;
    public bool IsClosed => _closed;
    public event Action<EngineDecodeResult>? HostReceived;
    public event Action? HostClosed;
    internal event Action<EngineMessage, int>? ClientFrameEncoded;

    public void Connect(SynchronizationContext clientContext, Action<EngineDecodeResult> handler, Action closed)
    {
        if (_clientContext is not null) throw new InvalidOperationException("Only one client is supported.");
        _clientContext = clientContext;
        _clientHandler = handler;
        _clientClosed = closed;
        if (_closed) clientContext.Post(_ => closed(), null);
    }

    public bool SendToHost(EngineMessage message)
    {
        if (_closed) return false;
        var frame = EngineMessageCodec.Encode(message);
        hostContext.Post(state =>
        {
            if (!_closed) HostReceived?.Invoke(EngineMessageCodec.Decode(frame, out _));
        }, null);
        return true;
    }

    public bool SendToClient(EngineMessage message)
    {
        if (_closed || _clientContext is null) return false;
        var frame = EngineMessageCodec.Encode(message);
        ClientFrameEncoded?.Invoke(message, frame.Length);
        var decoded = EngineMessageCodec.Decode(frame, out _);
        _clientContext.Post(_ => { if (!_closed) _clientHandler?.Invoke(decoded); }, null);
        return true;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        hostContext.Post(_ => HostClosed?.Invoke(), null);
        _clientContext?.Post(_ => _clientClosed?.Invoke(), null);
    }
}
