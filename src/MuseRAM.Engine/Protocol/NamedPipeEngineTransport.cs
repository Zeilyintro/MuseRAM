using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;

namespace MuseRAM.Engine.Protocol;

// One connected stream, one reader and one writer. Messages are encoded by the writer;
// callers enqueue and return without doing IO or decoding on the owner context.
public sealed class NamedPipeEngineTransport : IEngineTransport, IAsyncDisposable
{
    private readonly PipeStream? _stream;
    private readonly bool _host;
    private readonly SynchronizationContext? _hostContext;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<EngineMessage> _writes = Channel.CreateUnbounded<EngineMessage>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private SynchronizationContext? _clientContext;
    private Action<EngineDecodeResult>? _received;
    private Action? _closed;
    private int _stopped;
    private int _started;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion => _completion.Task;
    internal EngineFrameBuffer ReadBuffer { get; } = new();
    internal EngineFrameBuffer WriteBuffer { get; } = new();
    public bool IsClosed => Volatile.Read(ref _stopped) != 0;
    public event Action<EngineDecodeResult>? HostReceived;
    public event Action? HostClosed;
    internal event Action<int>? FrameDecoded;

    internal NamedPipeEngineTransport(PipeStream? stream, bool host, SynchronizationContext? context, Action<string>? log)
    {
        _stream = stream;
        _host = host;
        _hostContext = context;
        _log = log;
        if (stream is null) { _stopped = 1; _completion.TrySetResult(); }
    }

    public static async Task<NamedPipeEngineTransport> ConnectAsync(string pipeName, TimeSpan timeout,
        Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            await stream.ConnectAsync(deadline.Token).ConfigureAwait(false);
            return new(stream, false, null, log);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
        {
            stream.Dispose();
            log?.Invoke($"Engine pipe connection failed: {exception.Message}");
            return new(null, false, null, log);
        }
    }

    public void Connect(SynchronizationContext context, Action<EngineDecodeResult> received, Action closed)
    {
        if (_host || _clientContext is not null) throw new InvalidOperationException("Only one client is supported.");
        _clientContext = context;
        _received = received;
        _closed = closed;
        if (IsClosed) context.Post(_ => closed(), null);
        else Start();
    }

    // The listener starts reading only after the owner has attached its protocol server.
    internal void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || IsClosed) return;
        _ = Task.Run(async () =>
        {
            try { await Task.WhenAll(ReadAsync(), WriteAsync()).ConfigureAwait(false); }
            finally { _completion.TrySetResult(); }
        });
    }

    public bool SendToHost(EngineMessage message) => !_host && Enqueue(message);
    public bool SendToClient(EngineMessage message) => _host && Enqueue(message);
    private bool Enqueue(EngineMessage message) => !IsClosed && _writes.Writer.TryWrite(message);

    private async Task ReadAsync()
    {
        try
        {
            while (!IsClosed)
            {
                var decoded = await ReadBuffer.ReadAsync(_stream!, _stop.Token).ConfigureAwait(false);
                if (decoded.Status is not (EngineDecodeStatus.Success or EngineDecodeStatus.ProtocolMismatch))
                {
                    if (decoded.Status != EngineDecodeStatus.EndOfStream) _log?.Invoke($"Engine pipe protocol error: {decoded.Status}.");
                    break;
                }
                ReadBuffer.ReleaseOversized();
                var context = _host ? _hostContext : _clientContext;
                context!.Post(_ =>
                {
                    if (IsClosed) return;
                    if (_host) HostReceived?.Invoke(decoded); else _received?.Invoke(decoded);
                }, null);
                FrameDecoded?.Invoke(Environment.CurrentManagedThreadId);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        { }
        finally { ReadBuffer.Dispose(); Dispose(); }
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (var message in _writes.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                var frame = WriteBuffer.Encode(message);
                await _stream!.WriteAsync(frame, _stop.Token).ConfigureAwait(false);
                frame = default;
                WriteBuffer.ReleaseOversized();
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or ArgumentException or System.Text.Json.JsonException)
        {
            if (!IsClosed) _log?.Invoke($"Engine pipe write failed: {exception.Message}");
        }
        finally
        {
            WriteBuffer.Dispose();
            Dispose();
            while (_writes.Reader.TryRead(out _)) { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        _writes.Writer.TryComplete();
        _stop.Cancel();
        _stream?.Dispose();
        if (_host) _hostContext!.Post(_ => HostClosed?.Invoke(), null);
        else _clientContext?.Post(_ => _closed?.Invoke(), null);
        if (Volatile.Read(ref _started) == 0)
        {
            ReadBuffer.Dispose();
            WriteBuffer.Dispose();
            while (_writes.Reader.TryRead(out _)) { }
            _completion.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }
}

// Creation reserves the name immediately with FirstPipeInstance. Keep a connected handle
// alive while creating the next listener so no process can steal the name between clients.
public sealed class NamedPipeEngineListener : IDisposable, IAsyncDisposable
{
    private readonly SynchronizationContext _context;
    private readonly Func<IEngineHostTransport, Task> _accept;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private NamedPipeServerStream? _waiting;
    private NamedPipeEngineTransport? _active;
    private bool _disposed;
    public string PipeName { get; }
    public Task Completion { get; }

    public static string CreatePipeName(string? testSuffix = null) =>
        "MuseRAM.Engine." + WindowsIdentity.GetCurrent().User!.Value + (testSuffix is null ? "" : "." + testSuffix);

    public static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }

    public NamedPipeEngineListener(SynchronizationContext context, Func<IEngineHostTransport, Task> accept,
        string? testSuffix = null, Action<string>? log = null)
    {
        _context = context;
        _accept = accept;
        _log = log;
        PipeName = CreatePipeName(testSuffix);
        _waiting = CreateStream(first: true);
        Completion = Task.Run(AcceptAsync);
    }

    private NamedPipeServerStream CreateStream(bool first) => NamedPipeServerStreamAcl.Create(PipeName,
        PipeDirection.InOut, 3, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
        0, 0, CreateSecurity());

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                NamedPipeServerStream stream;
                lock (_gate) { if (_disposed) return; stream = _waiting!; }
                await stream.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var transport = new NamedPipeEngineTransport(stream, true, _context, _log);
                lock (_gate)
                {
                    if (_disposed) { transport.Dispose(); return; }
                    _active?.Dispose();
                    _active = transport;
                    _waiting = CreateStream(first: false);
                }
                _context.Post(async _ =>
                {
                    try
                    {
                        lock (_gate)
                        {
                            if (_disposed) { transport.Dispose(); accepted.TrySetResult(); return; }
                        }
                        await _accept(transport);
                        transport.Start();
                        accepted.TrySetResult();
                    }
                    catch (Exception exception) { transport.Dispose(); accepted.TrySetException(exception); }
                }, null);
                await accepted.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_stop.IsCancellationRequested) _log?.Invoke($"Engine pipe listener failed: {exception.Message}");
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            _waiting?.Dispose();
            _active?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Completion.ConfigureAwait(false);
        if (_active is not null) await _active.DisposeAsync().ConfigureAwait(false);
    }
}
