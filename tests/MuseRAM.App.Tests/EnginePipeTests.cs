using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

public sealed class EnginePipeTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, 1, "build")]
    [InlineData(true, 1, "build")]
    [InlineData(true, 99, "build")]
    [InlineData(true, 1, "old-build")]
    [InlineData(false, 1, "old-build")]
    public void HandshakeAndVersionRejection(bool pipe, int protocol, string build)
    {
        using var fixture = new Fixture(pipe);
        fixture.Host.Settings.DiagnosticDataCollectionEnabled = true;
        using var client = fixture.Client();
        var status = fixture.Context.Wait(client.ConnectAsync(protocol, build));
        var success = protocol == 1 && build == "build";
        Assert.Equal(success ? EngineResponseStatus.Success : EngineResponseStatus.ProtocolMismatch, status);
        Assert.Equal(success ? EngineConnectionState.Connected : EngineConnectionState.VersionMismatch, client.State);
        var result = fixture.Context.Wait(client.GetCoreSnapshotAsync());
        Assert.Equal(status, result.Status);
        if (success) Assert.NotNull(result.Snapshot!.Settings);
        else
        {
            Assert.Null(client.LatestSnapshot);
            Assert.Equal(0, fixture.Server!.SnapshotsBuilt);
            Assert.Contains("restart MuseRAM", File.ReadAllText(fixture.Host.DiagnosticLog.LogFile));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestsEventsAndLatestSnapshotKeepOrder(bool pipe)
    {
        using var fixture = new Fixture(pipe);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var notifications = new List<string?>();
        client.EventReceived += item => notifications.Add(item.Detail);
        var callbacks = new List<int>();
        client.SnapshotReceived += _ => callbacks.Add(Environment.CurrentManagedThreadId);
        var responses = Enumerable.Range(0, 5).Select(_ => client.GetCoreSnapshotAsync()).ToArray();
        for (var i = 0; i < 10; i++)
        {
            fixture.Transport!.SendToClient(new() { Kind = EngineMessageKind.Event, Event = new(EngineEventKind.Status, i.ToString()) });
            fixture.Host.NotifyCoreSnapshot(EngineSnapshotReason.MemorySample);
        }
        fixture.Context.Until(() => responses.All(task => task.IsCompleted) && notifications.Count == 10);
        Assert.All(responses, task => Assert.Equal(EngineResponseStatus.Success, fixture.Context.Wait(task).Status));
        Assert.Equal(Enumerable.Range(0, 10).Select(i => i.ToString()), notifications);
        Assert.All(callbacks, id => Assert.Equal(fixture.Context.Owner, id));
        fixture.Context.Wait(client.GetCoreSnapshotAsync());
        Assert.True(client.LatestSnapshot!.Revision >= 10);
    }

    [Fact]
    public void PipeCoalescesBurstWhileEventsAndOutOfOrderResponsesSurvive()
    {
        using var context = new Pump();
        IEngineHostTransport? host = null;
        var ids = new List<long>();
        using var listener = new NamedPipeEngineListener(context, transport =>
        {
            host = transport;
            transport.HostReceived += decoded =>
            {
                if (decoded.Message?.Hello is not null)
                {
                    transport.SendToClient(new() { Kind = EngineMessageKind.Hello, Hello = new() });
                    transport.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = 1,
                        Snapshot = new() { Revision = 1, Reason = EngineSnapshotReason.Connected, Settings = new() } });
                }
                else if (decoded.Message?.RequestId is { } id) ids.Add(id);
            };
            return Task.CompletedTask;
        }, Guid.NewGuid().ToString("N"));
        using var endpoint = context.Wait(NamedPipeEngineTransport.ConnectAsync(listener.PipeName, TimeSpan.FromSeconds(2)));
        var decodedFrames = 0;
        endpoint.FrameDecoded += _ => Interlocked.Increment(ref decodedFrames);
        Assert.False(endpoint.IsClosed, "Real pipe connection failed before protocol exchange.");
        using var client = new EngineClient(endpoint, context);
        context.Wait(client.ConnectAsync());
        var cores = new List<long>();
        var processes = new List<long>();
        var events = new List<string?>();
        client.SnapshotReceived += snapshot => cores.Add(snapshot.Revision);
        client.ProcessSnapshotReceived += snapshot => processes.Add(snapshot.Revision);
        client.EventReceived += notification => events.Add(notification.Detail);
        var a = client.GetCoreSnapshotAsync();
        var b = client.GetCoreSnapshotAsync();
        context.Until(() => ids.Count == 2);
        var before = Volatile.Read(ref decodedFrames);
        for (var i = 2; i <= 7; i++)
        {
            host!.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = i, Snapshot = new() { Revision = i, Reason = EngineSnapshotReason.MemorySample } });
            host.SendToClient(new() { Kind = EngineMessageKind.ProcessSnapshot, Revision = i, ProcessSnapshot = new() { Revision = i } });
            host.SendToClient(new() { Kind = EngineMessageKind.Event, Event = new(EngineEventKind.Status, i.ToString()) });
        }
        host!.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = ids[1], Response = new(EngineResponseStatus.Success) });
        host.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = ids[0], Response = new(EngineResponseStatus.Timeout) });
        // Stop the owner while IO reads/decodes the burst, then drain its queued callbacks.
        var watch = Stopwatch.StartNew();
        while (Volatile.Read(ref decodedFrames) < before + 20 && watch.Elapsed < TimeSpan.FromSeconds(5)) Thread.Yield();
        Assert.Equal(before + 20, Volatile.Read(ref decodedFrames));
        Assert.Equal(EngineResponseStatus.Timeout, context.Wait(a).Status);
        Assert.Equal(EngineResponseStatus.Success, context.Wait(b).Status);
        Assert.Equal(new long[] { 7 }, cores);
        Assert.Equal(new long[] { 7 }, processes);
        Assert.Equal(Enumerable.Range(2, 6).Select(i => i.ToString()), events);
        context.Wait(listener.DisposeAsync().AsTask());
    }

    [Fact]
    public void PipeDecodeRunsOutsideClientContextAndLargeHealthQuerySurvives()
    {
        using var fixture = new Fixture(true);
        using var endpoint = fixture.Endpoint();
        var decodeThreads = new ConcurrentBag<int>();
        endpoint.FrameDecoded += decodeThreads.Add;
        using var client = new EngineClient(endpoint, fixture.Context);
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var hours = CreateHealthHours();
        var frame = new EngineMessage { Kind = EngineMessageKind.Response, RequestId = 1000,
            Response = new(EngineResponseStatus.Success, HealthHours: hours) };
        var bytes = EngineMessageCodec.Encode(frame).Length;
        output.WriteLine($"Weekly health 168 x 200: {bytes} framed bytes; limit {EngineMessageCodec.MaximumPayloadBytes}.");
        Assert.True(bytes > 1024 * 1024);
        // Observe the real decoded response as well as passing it through EngineClient.
        EngineDecodeResult? received = null;
        var previousTransport = fixture.Transport;
        using var second = fixture.Endpoint();
        second.FrameDecoded += decodeThreads.Add;
        second.Connect(fixture.Context, result => received = result, () => { });
        fixture.Context.Until(() => fixture.Transport is not null && !ReferenceEquals(previousTransport, fixture.Transport));
        fixture.Transport!.SendToClient(frame);
        fixture.Context.Until(() => received is not null);
        Assert.Equal(168, received!.Message!.Response!.HealthHours!.Length);
        Assert.Equal(hours[167].Apps[199].Name, received.Message.Response.HealthHours[167].Apps[199].Name);
        Assert.NotEmpty(decodeThreads);
        Assert.All(decodeThreads, thread => Assert.NotEqual(fixture.Context.Owner, thread));
        fixture.Context.Wait(endpoint.DisposeAsync().AsTask());
    }

    [Fact]
    public void OversizedPrefixDisconnectsButListenerAcceptsNextClient()
    {
        using var fixture = new Fixture(true);
        using var raw = new NamedPipeClientStream(".", fixture.Listener!.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        fixture.Context.Wait(raw.ConnectAsync(2000));
        fixture.Context.Until(() => fixture.Transport is not null);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, EngineMessageCodec.MaximumPayloadBytes + 1);
        fixture.Context.Wait(raw.WriteAsync(prefix).AsTask());
        fixture.Context.Until(() => fixture.Transport!.IsClosed);
        Assert.Contains(fixture.Logs, message => message.Contains("InvalidLength"));
        using var client = fixture.Client();
        Assert.Equal(EngineResponseStatus.Success, fixture.Context.Wait(client.ConnectAsync(buildId: "build")));
    }

    [Fact]
    public void ReplacementReleasesLeaseClearsSubscriptionsAndServerShutdownDisconnects()
    {
        using var fixture = new Fixture(true);
        using var first = fixture.Client();
        fixture.Context.Wait(first.ConnectAsync(buildId: "build"));
        fixture.Context.Wait(first.SetProcessSubscriptionAsync(new(true, true, true)));
        fixture.Context.Wait(first.AcquireBusyLeaseAsync("test", TimeSpan.FromMinutes(1)));
        var oldServer = fixture.Server!;

        using var second = fixture.Client();
        Assert.Equal(EngineResponseStatus.Success, fixture.Context.Wait(second.ConnectAsync(buildId: "build")));
        fixture.Context.Until(() => first.State == EngineConnectionState.Disconnected);
        Assert.False(fixture.Role.Runtime.IsBusy);
        Assert.Null(second.LatestProcessSnapshot);
        var counts = (oldServer.SnapshotsBuilt, oldServer.ProcessSnapshotsBuilt, oldServer.EventsBuilt);
        fixture.Role.Runtime.SampleMemory();
        Assert.Equal(counts, (oldServer.SnapshotsBuilt, oldServer.ProcessSnapshotsBuilt, oldServer.EventsBuilt));
        fixture.Listener!.Dispose();
        fixture.Context.Until(() => second.State == EngineConnectionState.Disconnected);
        Assert.Equal(EngineResponseStatus.ChannelClosed, fixture.Context.Wait(second.GetCoreSnapshotAsync()).Status);
    }

    [Fact]
    public void ClientDisconnectFailsUnansweredRequestAndStopsReadLoops()
    {
        using var context = new Pump();
        NamedPipeEngineTransport? host = null;
        using var listener = new NamedPipeEngineListener(context, transport =>
        {
            host = (NamedPipeEngineTransport)transport;
            transport.HostReceived += decoded =>
            {
                if (decoded.Message?.Hello is null) return;
                transport.SendToClient(new() { Kind = EngineMessageKind.Hello, Hello = new() });
                transport.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = 1,
                    Snapshot = new() { Revision = 1, Reason = EngineSnapshotReason.Connected, Settings = new() } });
            };
            return Task.CompletedTask;
        }, Guid.NewGuid().ToString("N"));
        using var endpoint = context.Wait(NamedPipeEngineTransport.ConnectAsync(listener.PipeName, TimeSpan.FromSeconds(2)));
        Assert.False(endpoint.IsClosed, "Real pipe connection failed before protocol exchange.");
        using var client = new EngineClient(endpoint, context);
        context.Wait(client.ConnectAsync());
        var pending = client.GetCoreSnapshotAsync(Timeout.InfiniteTimeSpan);
        context.Drain();
        Assert.False(pending.IsCompleted);
        client.Dispose();
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(pending).Status);
        context.Wait(endpoint.Completion);
        context.Wait(host!.Completion);
        context.Wait(listener.DisposeAsync().AsTask());
    }

    [Fact]
    public void ClientDisconnectReleasesLeaseAndStopsSubscribedPayloads()
    {
        using var fixture = new Fixture(true);
        using var endpoint = fixture.Endpoint();
        using var client = new EngineClient(endpoint, fixture.Context);
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        fixture.Context.Wait(client.SetProcessSubscriptionAsync(new(true, true, true)));
        fixture.Context.Wait(client.AcquireBusyLeaseAsync("disconnect", TimeSpan.FromMinutes(1)));
        Assert.True(fixture.Role.Runtime.IsBusy);
        client.Dispose();
        fixture.Context.Until(() => !fixture.Role.Runtime.IsBusy);
        var server = fixture.Server!;
        var counts = (server.SnapshotsBuilt, server.ProcessSnapshotsBuilt, server.EventsBuilt);
        fixture.Role.Runtime.SampleMemory();
        Assert.Equal(counts, (server.SnapshotsBuilt, server.ProcessSnapshotsBuilt, server.EventsBuilt));
        fixture.Context.Wait(endpoint.Completion);
    }

    [Fact]
    public void ConnectionTimeoutUsesDisconnectedPath()
    {
        using var context = new Pump();
        using var endpoint = context.Wait(NamedPipeEngineTransport.ConnectAsync(NamedPipeEngineListener.CreatePipeName(Guid.NewGuid().ToString("N")), TimeSpan.FromMilliseconds(50)));
        using var client = new EngineClient(endpoint, context);
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(client.ConnectAsync()));
        Assert.Equal(EngineConnectionState.Disconnected, client.State);
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(client.GetCoreSnapshotAsync()).Status);
    }

    [Fact]
    public void PipeAclContainsOnlyCurrentUserAndAdministratorsAndNameIsReserved()
    {
        using var context = new Pump();
        using var listener = new NamedPipeEngineListener(context, _ => Task.CompletedTask, Guid.NewGuid().ToString("N"));
        using var pipe = new NamedPipeClientStream(".", listener.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        context.Wait(pipe.ConnectAsync(2000));
        var security = pipe.GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToArray();
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(new[] { WindowsIdentity.GetCurrent().User!.Value, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value }.Order(),
            rules.Select(rule => rule.IdentityReference.Value).Order());
        Assert.All(rules, rule => Assert.Equal(AccessControlType.Allow, rule.AccessControlType));
        Assert.Throws<UnauthorizedAccessException>(() => new NamedPipeEngineListener(context, _ => Task.CompletedTask, listener.PipeName.Split('.').Last()));
        context.Wait(listener.DisposeAsync().AsTask());
    }

    internal static HealthHour[] CreateHealthHours()
    {
        var random = new Random(42);
        return Enumerable.Range(0, 168).Select(hour => new HealthHour(DateTimeOffset.UnixEpoch.AddHours(hour),
            new(60, 50, 60, 0, 0, 10, 20, 100000), Enumerable.Range(0, 200).Select(i =>
            {
                var bytes = new byte[128];
                random.NextBytes(bytes);
                return new HealthAppHour("app" + i, Convert.ToHexString(bytes),
                    60, 1000, 2000, 1500, 2500, 0, 60, 0, 0, 1, 1, 1, 2, 3, 4, 3)
                    { AveragePrivateWorkingSetBytes = 1234 };
            }).ToArray())).ToArray();
    }

    internal sealed class Fixture : IDisposable
    {
        public Pump Context { get; } = new();
        public EngineHost Host { get; }
        public EngineHostRole Role { get; }
        public NamedPipeEngineListener? Listener { get; }
        public IEngineHostTransport? Transport { get; private set; }
        public EngineProtocolServer? Server { get; private set; }
        public ConcurrentBag<string> Logs { get; } = new();
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "museram-c1a-" + Guid.NewGuid().ToString("N"));
        public Fixture(bool pipe)
        {
            Host = new("test", Directory, () => Array.Empty<ProcessSnapshot>());
            Host.Settings.AutoOptimization = Host.Settings.ScheduledOptimizationEnabled = Host.Settings.GlobalReclaimIntervalEnabled =
                Host.Settings.GlobalReclaimStartupDelayEnabled = Host.Settings.LongIdleOptimizationEnabled = Host.Settings.IntelligentCandidateSelection =
                Host.Settings.DiagnosticDataCollectionEnabled = Host.Settings.RuntimeProgressPersistenceEnabled = false;
            Role = new(Host, Context, buildId: "build");
            if (pipe) Listener = new(Context, Attach, Guid.NewGuid().ToString("N"), Logs.Add);
        }
        private async Task Attach(IEngineHostTransport transport)
        {
            Server?.Dispose();
            await Role.OpenConnectionAsync(transport);
            Transport = transport;
            // A standalone server exposes counters to assertions. Role already owns the production
            // server; retrieve that exact instance rather than creating a second subscription.
            Server = (EngineProtocolServer)typeof(EngineHostRole).GetField("_server", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Role)!;
        }
        public NamedPipeEngineTransport Endpoint()
        {
            var endpoint = Context.Wait(NamedPipeEngineTransport.ConnectAsync(Listener!.PipeName, TimeSpan.FromSeconds(2), Logs.Add));
            Assert.False(endpoint.IsClosed, string.Join("; ", Logs));
            return endpoint;
        }
        public EngineClient Client()
        {
            if (Listener is not null) return new(Endpoint(), Context);
            var channel = new LoopbackEngineChannel(Context);
            Context.Wait(Attach(channel));
            return new(channel, Context);
        }
        public void Dispose()
        {
            if (Listener is not null) Context.Wait(Listener.DisposeAsync().AsTask());
            Role.Dispose();
            Context.Drain();
            Context.Dispose();
        }
    }

    internal sealed class Pump : SynchronizationContext, IDisposable
    {
        private readonly ConcurrentQueue<(SendOrPostCallback, object?)> _queue = new();
        private readonly SynchronizationContext? _previous = Current;
        public int Owner { get; } = Environment.CurrentManagedThreadId;
        public Pump() => SetSynchronizationContext(this);
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Enqueue((callback, state));
        public void Drain() { while (_queue.TryDequeue(out var work)) work.Item1(work.Item2); }
        public void Until(Func<bool> predicate)
        {
            var watch = Stopwatch.StartNew();
            while (!predicate()) { Drain(); if (watch.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Owner stalled."); Thread.Yield(); }
            Drain();
        }
        public void Wait(Task task) { Until(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
        public T Wait<T>(Task<T> task) { Wait((Task)task); return task.GetAwaiter().GetResult(); }
        public void Dispose() => SetSynchronizationContext(_previous);
    }
}
