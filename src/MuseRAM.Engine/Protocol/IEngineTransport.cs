namespace MuseRAM.Engine.Protocol;

// Receive paths decode before posting to the endpoint owner. Pipe IO/codec work never
// runs on either owner context. Loopback retains its original synchronous codec path.
public interface IEngineHostTransport : IDisposable
{
    bool IsClosed { get; }
    event Action<EngineDecodeResult>? HostReceived;
    event Action? HostClosed;
    bool SendToClient(EngineMessage message);
}

public interface IEngineClientTransport : IDisposable
{
    bool IsClosed { get; }
    void Connect(SynchronizationContext context, Action<EngineDecodeResult> received, Action closed);
    bool SendToHost(EngineMessage message);
}

public interface IEngineTransport : IEngineHostTransport, IEngineClientTransport;
