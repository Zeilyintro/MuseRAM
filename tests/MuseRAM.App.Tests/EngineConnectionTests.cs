using System.Collections.Concurrent;
using System.Diagnostics;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

public sealed class EngineConnectionTests(ITestOutputHelper output)
{
    [Fact]
    public void HandshakeIncludesSettingsAndRejectsVersionBeforeCommands()
    {
        using var fixture = new Fixture();
        using var channel = fixture.Wait(fixture.Role.OpenConnectionAsync(() => new LoopbackEngineChannel(fixture.Context)));
        using var client = new EngineClient(channel, fixture.Context);
        Assert.Equal(EngineResponseStatus.Success, fixture.Wait(client.ConnectAsync(buildId: EngineMessage.DefaultBuildId)));
        Assert.Equal(EngineConnectionState.Connected, client.State);
        Assert.NotNull(client.LatestSnapshot!.Settings);
        Assert.Equal(fixture.Host.Settings.LanguageCode, client.CurrentSettings.LanguageCode);
        Assert.NotSame(fixture.Host.Settings, client.CurrentSettings);
        using var incompatible = fixture.Wait(fixture.Role.OpenConnectionAsync(() => new LoopbackEngineChannel(fixture.Context)));
        using var other = new EngineClient(incompatible, fixture.Context);
        var commands = 0;
        incompatible.HostReceived += decoded => { if (decoded.Message?.Kind == EngineMessageKind.Request) commands++; };
        Assert.Equal(EngineResponseStatus.ProtocolMismatch, fixture.Wait(other.ConnectAsync(99)));
        Assert.Equal(EngineConnectionState.VersionMismatch, other.State);
        Assert.Null(other.LatestSnapshot);
        Assert.Equal(EngineResponseStatus.ProtocolMismatch, fixture.Wait(other.OptimizeAsync(new())) .Status);
        Assert.Equal(0, commands);
    }

    [Fact]
    public void DisconnectFailsPendingRequestsAndEntireSettingsFifoWithoutPreparingDrafts()
    {
        using var context = new PumpContext();
        using var channel = new LoopbackEngineChannel(context);
        using var client = new EngineClient(channel, context);
        channel.HostReceived += decoded => { if (decoded.Message?.Kind == EngineMessageKind.Hello) Hello(channel); };
        context.Wait(client.ConnectAsync());
        var commands = new List<EngineRequestKind>();
        channel.HostReceived += decoded => { if (decoded.Message?.Request is { } request) commands.Add(request.Command); };
        var queried = client.GetCoreSnapshotAsync(Timeout.InfiniteTimeSpan);
        var prepared = 0;
        var first = client.UpdateSettingsAsync(settings => { prepared++; settings.AutoOptimization = true; });
        var second = client.UpdateSettingsAsync(settings => { prepared++; settings.AutoOptimization = false; });
        context.Drain();
        Assert.False(queried.IsCompleted);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        channel.Dispose();
        context.Drain();
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(queried).Status);
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(first).Status);
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(second).Status);
        Assert.False(client.HasPendingSettingsCommands);
        Assert.Equal(1, prepared);
        var after = client.OptimizeAsync(new());
        Assert.True(after.IsCompletedSuccessfully);
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(after).Status);
        Assert.Equal(EngineResponseStatus.ChannelClosed, context.Wait(client.UpdateSettingsAsync(_ => prepared++)).Status);
        Assert.Equal(1, prepared);
        Assert.Equal(EngineConnectionState.Disconnected, client.State);
        Assert.Equal(new[] { EngineRequestKind.GetCoreSnapshot, EngineRequestKind.UpdateSettings }, commands);
    }

    [Fact]
    public void DisconnectReleasesLeaseClearsSubscriptionsAndStopsPayloads()
    {
        using var fixture = new Fixture();
        using var channel = new LoopbackEngineChannel(fixture.Context);
        using var server = new EngineProtocolServer(fixture.Host, fixture.Role.Runtime, channel);
        using var client = new EngineClient(channel, fixture.Context);
        fixture.Wait(client.ConnectAsync());
        fixture.Wait(client.SetProcessSubscriptionAsync(new(true, true, true)));
        var lease = fixture.Wait(client.AcquireBusyLeaseAsync("test", TimeSpan.FromMinutes(1)));
        Assert.Equal(BusyLeaseCode.Acquired, lease.BusyLease!.Code);
        Assert.True(fixture.Role.Runtime.IsBusy);
        channel.Dispose();
        fixture.Context.Drain();
        Assert.False(fixture.Role.Runtime.IsBusy);
        var built = (server.SnapshotsBuilt, server.ProcessSnapshotsBuilt, server.EventsBuilt);
        fixture.Wait(fixture.Role.Runtime.RefreshSnapshotAsync());
        fixture.Role.Runtime.SampleMemory();
        Assert.Equal(built, (server.SnapshotsBuilt, server.ProcessSnapshotsBuilt, server.EventsBuilt));
        Assert.Equal(EngineResponseStatus.ChannelClosed, fixture.Wait(client.GetCoreSnapshotAsync()).Status);
    }

    [Fact]
    public void ReplacementDisconnectsOldClientAndReconnectResetsSettingsAndProcessRevisions()
    {
        using var fixture = new Fixture();
        using var channel = fixture.Wait(fixture.Role.OpenConnectionAsync(() => new LoopbackEngineChannel(fixture.Context)));
        using var client = new EngineClient(channel, fixture.Context);
        fixture.Wait(client.ConnectAsync());
        fixture.Wait(client.SetProcessSubscriptionAsync(new(true)));
        fixture.Wait(client.UpdateSettingsAsync(settings => settings.LanguageCode = "en"));
        Assert.Equal("en", client.CurrentSettings.LanguageCode);
        fixture.Wait(client.AcquireBusyLeaseAsync("old client", TimeSpan.FromMinutes(1)));
        using var replacement = fixture.Wait(fixture.Role.OpenConnectionAsync(() => new LoopbackEngineChannel(fixture.Context)));
        using var second = new EngineClient(replacement, fixture.Context);
        fixture.Wait(second.ConnectAsync());
        Assert.Equal(EngineConnectionState.Disconnected, client.State);
        Assert.False(fixture.Role.Runtime.IsBusy);
        Assert.Null(second.LatestProcessSnapshot);
        Assert.Equal("en", second.CurrentSettings.LanguageCode);
        Assert.Equal(EngineResponseStatus.ChannelClosed, fixture.Wait(client.GetCoreSnapshotAsync()).Status);
        using var thirdChannel = fixture.Wait(fixture.Role.OpenConnectionAsync(() => new LoopbackEngineChannel(fixture.Context)));
        var restores = 0;
        client.ConnectionChanged += status =>
        {
            if (status != EngineResponseStatus.Success) return;
            restores++;
            _ = client.SetProcessSubscriptionAsync(MainWindow.ProcessSubscriptionForPage(true, "OverviewPage", "Activity"));
        };
        Assert.Equal(EngineResponseStatus.Success, fixture.Wait(client.ReconnectAsync(thirdChannel)));
        fixture.Context.Drain();
        Assert.Equal(1, restores);
        Assert.Equal(fixture.Host.SettingsRevision, client.SettingsRevision);
        Assert.Equal("en", client.CurrentSettings.LanguageCode);
        Assert.NotNull(client.LatestSnapshot!.Settings);
        Assert.True(client.LatestProcessSnapshot!.Revision >= 1);
        Assert.Equal(EngineConnectionState.Disconnected, second.State);
    }

    [Fact]
    public void ReconnectToRestartedHostAcceptsLowerRevisionsAndRejectsOldPostedFrames()
    {
        using var context = new PumpContext();
        using var old = new LoopbackEngineChannel(context);
        using var client = new EngineClient(old, context);
        old.HostReceived += decoded => { if (decoded.Message?.Hello is not null) Hello(old, 100, 90, "en"); };
        context.Wait(client.ConnectAsync());
        old.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = 101,
            Snapshot = new() { Revision = 101, SettingsRevision = 91, Settings = new() { LanguageCode = "en" } } });
        using var fresh = new LoopbackEngineChannel(context);
        fresh.HostReceived += decoded => { if (decoded.Message?.Hello is not null) Hello(fresh, 1, 0, "zh-CN"); };
        context.Wait(client.ReconnectAsync(fresh));
        context.Drain();
        Assert.Equal(1, client.LatestSnapshot!.Revision);
        Assert.Equal(0, client.SettingsRevision);
        Assert.Equal("zh-CN", client.CurrentSettings.LanguageCode);
    }

    [Fact]
    public void CoalescingKeepsLatestCoreAndProcessesButPreservesAllEventsAndResponses()
    {
        using var context = new PumpContext();
        using var channel = new LoopbackEngineChannel(context);
        using var client = new EngineClient(channel, context);
        var requestIds = new List<long>();
        channel.HostReceived += decoded =>
        {
            if (decoded.Message?.Hello is not null) Hello(channel);
            else if (decoded.Message?.RequestId is { } id) requestIds.Add(id);
        };
        context.Wait(client.ConnectAsync());
        var cores = new List<long>();
        var processes = new List<long>();
        var events = new List<string?>();
        client.SnapshotReceived += snapshot => cores.Add(snapshot.Revision);
        client.ProcessSnapshotReceived += snapshot => processes.Add(snapshot.Revision);
        client.EventReceived += notification => events.Add(notification.Detail);
        var a = client.GetCoreSnapshotAsync();
        var b = client.GetCoreSnapshotAsync();
        context.Drain();
        for (var i = 2; i <= 7; i++)
        {
            channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = i,
                Snapshot = new() { Revision = i, SettingsRevision = 0, Reason = EngineSnapshotReason.MemorySample } });
            channel.SendToClient(new() { Kind = EngineMessageKind.ProcessSnapshot, Revision = i,
                ProcessSnapshot = new() { Revision = i } });
            channel.SendToClient(new() { Kind = EngineMessageKind.Event, Event = new(EngineEventKind.Status, i.ToString()) });
        }
        channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = requestIds[1], Response = new(EngineResponseStatus.Success) });
        channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = requestIds[0], Response = new(EngineResponseStatus.Timeout) });
        context.Drain();
        Assert.Equal(new long[] { 7 }, cores);
        Assert.Equal(new long[] { 7 }, processes);
        Assert.Equal(new[] { "2", "3", "4", "5", "6", "7" }, events);
        Assert.Equal(EngineResponseStatus.Timeout, context.Wait(a).Status);
        Assert.Equal(EngineResponseStatus.Success, context.Wait(b).Status);
    }

    [Fact]
    public void MissingSettingsAreQueriedOnceAndSettingsInCoalescedSnapshotAreRetained()
    {
        using var context = new PumpContext();
        using var channel = new LoopbackEngineChannel(context);
        using var client = new EngineClient(channel, context);
        var queries = new List<long>();
        channel.HostReceived += decoded =>
        {
            if (decoded.Message?.Hello is not null) Hello(channel);
            else if (decoded.Message?.RequestId is { } id) queries.Add(id);
        };
        context.Wait(client.ConnectAsync());
        for (var i = 2; i < 8; i++)
            channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = i, Snapshot = new() { Revision = i, SettingsRevision = 1 } });
        context.Drain();
        channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = 8, Snapshot = new() { Revision = 8, SettingsRevision = 1 } });
        context.Drain();
        Assert.Single(queries);
        channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = queries[0], Revision = 9,
            Response = new(EngineResponseStatus.Success, new() { Revision = 9, SettingsRevision = 1, Settings = new() { LanguageCode = "en" } }) });
        context.Drain();
        Assert.Equal("en", client.CurrentSettings.LanguageCode);
        channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = 10,
            Snapshot = new() { Revision = 10, SettingsRevision = 2, Settings = new() { LanguageCode = "zh-CN" } } });
        channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = 11,
            Snapshot = new() { Revision = 11, SettingsRevision = 2 } });
        context.Drain();
        Assert.Equal(11, client.LatestSnapshot!.Revision);
        Assert.Same(client.CurrentSettings, client.LatestSnapshot.Settings);
        Assert.Equal("zh-CN", client.CurrentSettings.LanguageCode);
        Assert.Equal(2, client.SettingsRevision);
        Assert.Single(queries);
    }

    [Theory]
    [InlineData("OverviewPage", "Activity", true, true, true)]
    [InlineData("ProcessesPage", "Activity", true, false, true)]
    [InlineData("ProtectionPage", "Activity", true, false, false)]
    [InlineData("ApplicationRulesPage", "Activity", true, false, false)]
    [InlineData("HistoryPage", "Activity", false, false, false)]
    [InlineData("HistoryPage", "Rebound", false, false, false)]
    [InlineData("HistoryPage", "Learning", true, false, false)]
    [InlineData("HealthPage", "Activity", true, false, false)]
    [InlineData("CustomPage", "Activity", false, false, false)]
    public void PageSubscriptionsMatchActualServerPayloadsAndHiddenAlwaysHasZero(string page, string tab,
        bool processes, bool preview, bool evaluations)
    {
        using var fixture = new Fixture();
        using var channel = new LoopbackEngineChannel(fixture.Context);
        using var server = new EngineProtocolServer(fixture.Host, fixture.Role.Runtime, channel);
        using var client = new EngineClient(channel, fixture.Context);
        fixture.Wait(client.ConnectAsync());
        var subscription = MainWindow.ProcessSubscriptionForPage(true, page, tab);
        Assert.Equal(new(processes, preview, evaluations), subscription);
        fixture.Wait(client.SetProcessSubscriptionAsync(subscription));
        var built = server.ProcessSnapshotsBuilt;
        fixture.Wait(fixture.Role.Runtime.RefreshSnapshotAsync());
        Assert.Equal(built + (processes ? 1 : 0), server.ProcessSnapshotsBuilt);
        var hidden = MainWindow.ProcessSubscriptionForPage(false, page, tab, gliding: true);
        Assert.Equal(new(), hidden);
        fixture.Wait(client.SetProcessSubscriptionAsync(hidden));
        built = server.ProcessSnapshotsBuilt;
        fixture.Wait(fixture.Role.Runtime.RefreshSnapshotAsync());
        Assert.Equal(built, server.ProcessSnapshotsBuilt);
    }

    [Fact]
    public void RoleStartupAndShutdownPreserveSequenceAndPersistence()
    {
        using var fixture = new Fixture();
        var calls = new List<string>();
        fixture.Role.LifecycleStep = calls.Add;
        fixture.Role.Prepare(() => calls.Add("interface"), () => calls.Add("foreground hook"));
        fixture.Wait(fixture.Role.StartAsync());
        fixture.Host.Settings.RuntimeProgressPersistenceEnabled = true;
        fixture.Wait(fixture.Role.CloseAsync(() => { calls.Add("client drain"); return Task.CompletedTask; },
            () => calls.Add("unhook"), () => calls.Add("stop UI timers")));
        Assert.Equal(new[] { "LoadProgressAndReboundHistory", "LoadActivityHistory", "interface", "LiftCapsLeftByPreviousRun",
            "foreground hook", "ResumeFreezesLeftByPreviousRun", "PruneHealth", "StartAsync", "DrainRefreshAsync",
            "client drain", "BeginShutdown", "unhook", "SaveShutdownState", "StopMonitoring", "stop UI timers", "CompleteShutdown" }, calls);
        Assert.NotNull(fixture.Host.RuntimeProgressStore.LoadWithStatus(DateTimeOffset.UtcNow).Progress);
        Assert.Null(fixture.Host.HealthAccumulator.Snapshot());
        Assert.False(fixture.Wait(fixture.Role.Runtime.RefreshSnapshotAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettingsAreSentOnlyOnRevisionChangeAndEncodingCostIsMeasured(bool visible)
    {
        using var fixture = new Fixture(processCount: 200);
        using var channel = new LoopbackEngineChannel(fixture.Context);
        using var server = new EngineProtocolServer(fixture.Host, fixture.Role.Runtime, channel);
        using var client = new EngineClient(channel, fixture.Context);
        fixture.Wait(client.ConnectAsync());
        fixture.Wait(client.SetProcessSubscriptionAsync(MainWindow.ProcessSubscriptionForPage(visible, "OverviewPage", "Activity")));
        var frames = new List<(EngineMessage Message, int Bytes)>();
        channel.ClientFrameEncoded += (message, bytes) => frames.Add((message, bytes));
        fixture.Wait(fixture.Role.Runtime.RefreshSnapshotAsync());
        var core = Assert.Single(frames.Where(frame => frame.Message.Kind == EngineMessageKind.Snapshot));
        Assert.Null(core.Message.Snapshot!.Settings);
        var eventBytes = frames.Where(frame => frame.Message.Kind == EngineMessageKind.Event).Sum(frame => frame.Bytes);
        var eventCount = frames.Count(frame => frame.Message.Kind == EngineMessageKind.Event);
        frames.RemoveAll(frame => frame.Message.Kind == EngineMessageKind.Event);
        Assert.Equal(visible ? 2 : 1, frames.Count);
        var original = core.Message.Snapshot!;
        original.Settings = fixture.Host.Settings;
        var originalCoreBytes = EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Snapshot,
            Revision = original.Revision, Snapshot = original }).Length;
        original.Settings = null;
        var before = originalCoreBytes + frames.Where(frame => frame.Message.Kind == EngineMessageKind.ProcessSnapshot).Sum(frame => frame.Bytes);
        var after = frames.Sum(frame => frame.Bytes);
        output.WriteLine($"{(visible ? "Visible overview" : "Tray")}: before {before} bytes/{frames.Count} frames; after {after} bytes/{frames.Count} frames; core {originalCoreBytes} -> {core.Bytes} bytes; including unchanged events {before + eventBytes}/{frames.Count + eventCount} -> {after + eventBytes}/{frames.Count + eventCount}.");
        Assert.True(after < before);
        frames.Clear();
        fixture.Host.TryUpdateSettings(settings => settings.LanguageCode = "en");
        Assert.NotNull(Assert.Single(frames).Message.Snapshot!.Settings);
        frames.Clear();
        fixture.Role.Runtime.SampleMemory();
        Assert.Null(Assert.Single(frames).Message.Snapshot!.Settings);
        var queried = fixture.Wait(client.GetCoreSnapshotAsync());
        Assert.NotNull(queried.Snapshot!.Settings);
    }

    private static void Hello(LoopbackEngineChannel channel, long revision = 1, long settingsRevision = 0, string language = "zh-CN")
    {
        channel.SendToClient(new() { Kind = EngineMessageKind.Hello, Hello = new() });
        channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = revision,
            Snapshot = new() { Revision = revision, Reason = EngineSnapshotReason.Connected,
                SettingsRevision = settingsRevision, Settings = new() { LanguageCode = language } } });
    }

    private sealed class Fixture : IDisposable
    {
        public PumpContext Context { get; } = new();
        public EngineHost Host { get; }
        public EngineHostRole Role { get; }
        public Fixture(int processCount = 0)
        {
            var processes = Enumerable.Range(1, processCount).Select(id => new ProcessSnapshot(id, $"app-{id}",
                $@"C:\Apps\App{id}\app.exe", null, 300 * 1024 * 1024, 0, 0, false, false, true, 90,
                133_000_000_000_000_000 + id)).ToArray();
            Host = new("test", Path.Combine(Path.GetTempPath(), "museram-b5-" + Guid.NewGuid().ToString("N")), () => processes);
            Host.Settings.AutoOptimization = Host.Settings.ScheduledOptimizationEnabled = Host.Settings.GlobalReclaimIntervalEnabled =
                Host.Settings.GlobalReclaimStartupDelayEnabled = Host.Settings.LongIdleOptimizationEnabled =
                Host.Settings.IntelligentCandidateSelection = Host.Settings.RuntimeProgressPersistenceEnabled =
                Host.Settings.DiagnosticDataCollectionEnabled = false;
            Role = new(Host, Context);
        }
        public T Wait<T>(Task<T> task) => Context.Wait(task);
        public void Wait(Task task) => Context.Wait(task);
        public void Dispose() { Role.Dispose(); Context.Drain(); Context.Dispose(); }
    }

    private sealed class PumpContext : SynchronizationContext, IDisposable
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly SynchronizationContext? _previous = Current;
        public PumpContext() => SetSynchronizationContext(this);
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Enqueue((callback, state));
        public void Drain() { while (_queue.TryDequeue(out var work)) work.Callback(work.State); }
        public void Wait(Task task)
        {
            var watch = Stopwatch.StartNew();
            while (!task.IsCompleted)
            {
                Drain();
                if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Owner context stalled.");
                Thread.Yield();
            }
            task.GetAwaiter().GetResult();
            Drain();
        }
        public T Wait<T>(Task<T> task) { Wait((Task)task); return task.GetAwaiter().GetResult(); }
        public void Dispose() => SetSynchronizationContext(_previous);
    }
}
