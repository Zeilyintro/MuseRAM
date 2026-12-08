using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class EngineRoleHostTests
{
    [Theory]
    [InlineData("", "Engine")]
    [InlineData("--background", "Engine")]
    [InlineData("--engine-poc", "Engine")]
    [InlineData("--ui", "Interface")]
    [InlineData("--background --ui --pipe example", "Interface")]
    public void InterfaceExeRunsInterfaceOnlyWithUiArgumentAndOtherwiseForwardsToEngine(string args, string expected) =>
        Assert.Equal(expected, Program.SelectRole(args.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToString());

    [Theory]
    [InlineData("", "Engine")]
    [InlineData("--background", "Engine")]
    [InlineData("--engine-poc", "Engine")]
    [InlineData("--apply-update --ui", "UpdateCompletion")]
    public void EngineExeKeepsCompletionPriorityAndDefaultsToEngine(string args, string expected)
    {
        var role = "";
        EngineProgram.Run(args.Split(' ', StringSplitOptions.RemoveEmptyEntries),
            _ => { role = "Engine"; return 0; }, _ => { role = "UpdateCompletion"; return Task.FromResult(true); },
            _ => { }, _ => { });
        Assert.Equal(expected, role);
    }

    [Fact]
    public void InterfaceLaunchCoalescesActivatesAndCanRelaunchAfterExit()
    {
        var starts = 0;
        var activations = 0;
        var process = new FakeProcess();
        using var controller = new InterfaceProcessController(() => { starts++; return process; }, () => activations++);
        controller.Open();
        controller.Open();
        controller.Open();
        Assert.Equal(1, starts);
        Assert.Equal(0, activations);
        controller.Connected = true;
        controller.Open();
        controller.Open();
        Assert.Equal(1, starts);
        Assert.Equal(2, activations);
        process.HasExited = true;
        controller.Open();
        Assert.Equal(2, starts);
        Assert.False(controller.Connected);
        Assert.Equal(1, process.Disposals);
    }

    [Fact]
    public void FailedLaunchDoesNotLeaveStartingState()
    {
        var attempts = 0;
        using var controller = new InterfaceProcessController(() =>
        {
            if (++attempts == 1) throw new InvalidOperationException("test");
            return new FakeProcess();
        }, () => throw new InvalidOperationException("activation during startup"));
        Assert.Throws<InvalidOperationException>(controller.Open);
        controller.Open();
        controller.Open();
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData("zh-CN", 0)]
    [InlineData("zh-CN", 2)]
    [InlineData("en", 0)]
    [InlineData("en", 1)]
    public void MenuReflectsSettingsLanguageAndFrozenCount(string language, int frozenCount)
    {
        var state = EngineRoleHost.MenuState(language, frozenCount);
        var texts = UiTextCatalog.For(UiLanguageCatalog.FromCode(language));
        Assert.Equal(texts["TrayOpen"], state.Open);
        Assert.Equal(texts["TrayOptimize"], state.Optimize);
        Assert.Equal(texts["ThawAllApplications"], state.Thaw);
        Assert.Equal(texts["TrayExit"], state.Exit);
        Assert.Equal(frozenCount > 0, state.ThawVisible);
        Assert.NotEqual(EngineRoleHost.MenuState("en", 0).Open, EngineRoleHost.MenuState("zh-CN", 0).Open);
    }

    [Fact]
    public void InterfaceCloseDrainsClientWithoutClosingEngine()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var lifetime = new InterfaceEngineLifetime(client);
        var steps = new List<string>();
        lifetime.Prepare(EngineStartupStage.Subsystems, () => steps.Add("caps"), () => steps.Add("freezes"));
        fixture.Context.Wait(lifetime.StartAsync());
        fixture.Context.Wait(lifetime.CloseAsync(async () =>
        {
            steps.Add("drain");
            await client.DrainStateRequestsAsync();
        }, () => steps.Add("remove-hook"), () => steps.Add("stop-interface")));
        fixture.Context.Drain();
        Assert.Equal(new[] { "drain", "stop-interface" }, steps);
        Assert.False(fixture.Role.Runtime.IsShutdownRequested);
        Assert.False(fixture.Role.HasInterface);
        using var replacement = fixture.Client();
        Assert.Equal(EngineResponseStatus.Success, fixture.Context.Wait(replacement.ConnectAsync(buildId: "build")));
    }

    [Theory]
    [InlineData(CloseButtonBehavior.MinimizeToTray, false)]
    [InlineData(CloseButtonBehavior.Exit, true)]
    public void CloseButtonDispatchesOnlyTheChosenLifetime(CloseButtonBehavior behavior, bool engineExit)
    {
        var closedInterface = false;
        var exitedEngine = false;
        InterfaceEngineLifetime.Close(behavior, () => closedInterface = true, () => exitedEngine = true);
        Assert.Equal(!engineExit, closedInterface);
        Assert.Equal(engineExit, exitedEngine);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrayAndProtocolExitShareSafeCloseOrder(bool protocolExit)
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var steps = new List<string>();
        fixture.Role.LifecycleStep = steps.Add;
        Task? close = null;
        fixture.Role.ExitRequested += () => close = fixture.Role.CloseAsync();
        if (protocolExit) fixture.Context.Wait(client.ExitEngineAsync());
        else close = fixture.Role.CloseAsync();
        fixture.Context.Wait(close!);
        Assert.Equal(new[] { "DrainRefreshAsync", "BeginShutdown", "SaveShutdownState", "StopMonitoring", "CompleteShutdown" }, steps);
        Assert.True(fixture.Role.Runtime.IsShutdownRequested);
        Assert.Empty(fixture.Host.Freezes.FrozenApplications);
        Assert.Empty(fixture.Host.MemoryCaps.CappedProcesses);
    }

    [Fact]
    public void ActivationReadyNotificationAndClosingRemainOrderedAcrossCodec()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var events = new List<EngineEventKind>();
        client.EventReceived += e => events.Add(e.Code);
        var ready = 0;
        EngineNotification? notification = null;
        fixture.Role.InterfaceReady += () => ready++;
        fixture.Role.NotificationRequested += value => notification = value;
        fixture.Context.Wait(client.InterfaceReadyAsync());
        fixture.Context.Wait(client.ShowNotificationAsync(new("title", "localized body", Warning: true)));
        fixture.Role.NotifyInterface(new(EngineEventKind.ActivateInterface));
        fixture.Role.NotifyInterface(new(EngineEventKind.ConnectionClosing));
        fixture.Context.Drain();
        Assert.Equal(1, ready);
        Assert.Equal(new("title", "localized body", Warning: true), notification);
        Assert.Equal(new[] { EngineEventKind.ActivateInterface, EngineEventKind.ConnectionClosing }, events);
    }

    [Theory]
    [InlineData(1, "C:\\MuseRAM\\MuseRAM.exe", true)]
    [InlineData(2, "c:\\museram\\MUSERAM.exe", true)]
    [InlineData(3, "C:\\Other\\MuseRAM.exe", false)]
    [InlineData(4, null, false)]
    public void ProcessIdentityExcludesBothRolesWithoutExcludingUnrelatedNames(int pid, string? path, bool excluded) =>
        Assert.Equal(excluded, MuseRamProcessIdentity.IsOwnProcess(pid, path, 1, @"C:\MuseRAM\MuseRAM.exe"));

    [Fact]
    public void RoleMemorySourcesSurviveWireIndependently()
    {
        var overhead = new AppOverheadSnapshot(100, 200, 1, 2, 3, 4, true, true);
        var message = new EngineMessage { Kind = EngineMessageKind.Snapshot, Revision = 1,
            Snapshot = new() { Revision = 1, EnginePrivateWorkingSetBytes = 1234, EngineOverhead = overhead } };
        var decoded = EngineMessageCodec.Decode(EngineMessageCodec.Encode(message), out _).Message!.Snapshot!;
        Assert.Equal(1234, decoded.EnginePrivateWorkingSetBytes);
        Assert.Equal(overhead, decoded.EngineOverhead);
        var metric = new MonitoringCalibrationMetric(DateTimeOffset.UtcNow, 0, 3, 0, 0, false, 10, 20, 0, 0, 1, 2, false, false)
        { EnginePrivateWorkingSetBytes = 1234, EngineOverhead = overhead, InterfacePrivateWorkingSetBytes = 5678 };
        var request = new EngineMessage { Kind = EngineMessageKind.Request, RequestId = 1,
            Request = new(EngineRequestKind.RecordUiCalibration, UiCalibration: new(Monitoring: metric)) };
        var result = EngineMessageCodec.Decode(EngineMessageCodec.Encode(request), out _).Message!.Request!.UiCalibration!.Monitoring!;
        Assert.Equal(1234, result.EnginePrivateWorkingSetBytes);
        Assert.Equal(5678, result.InterfacePrivateWorkingSetBytes);
        Assert.Equal(overhead, result.EngineOverhead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActualRoleHostExitReleasesPopulatedCapsAndFreezes(bool protocolExit)
    {
        using var context = new EnginePipeTests.Pump();
        var directory = Path.Combine(Path.GetTempPath(), "museram-c1b-close-" + Guid.NewGuid().ToString("N"));
        var limiter = new FakeLimiter();
        var suspender = new FakeSuspender();
        var caps = new BackgroundMemoryCapController(limiter);
        var freezes = new ProcessFreezeController(suspender, selfProcessId: -1);
        var engine = new EngineHost("test", directory, () => [], freezes, caps);
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.Settings.RuntimeProgressPersistenceEnabled = false;
        using var role = new EngineHostRole(engine, context, buildId: "build");
        using var composition = new EngineRoleHost(context, role);
        var process = new ProcessSnapshot(424242, "app", @"C:\Apps\app.exe", null,
            300L << 20, 0, 0, false, false, true, 90, 133_000_000_000_424_242);
        var family = new ProcessFamilySnapshot("app", "App", @"C:\Apps", [process]);
        var candidate = new MemoryCapCandidate("app|component:main", "App", process, 100L << 20);
        var now = DateTimeOffset.UtcNow;
        caps.Update([process], [candidate], true, now);
        caps.Update([process], [candidate], true, now.AddMinutes(3));
        Assert.Single(caps.CappedProcesses);
        Assert.True(freezes.Freeze(family, false, new HashSet<int>(), now).Succeeded);
        Assert.Single(freezes.FrozenApplications);
        var steps = new List<string>();
        role.LifecycleStep = steps.Add;
        if (protocolExit)
        {
            var channel = new LoopbackEngineChannel(context);
            context.Wait(role.OpenConnectionAsync(channel));
            using var client = new EngineClient(channel, context);
            context.Wait(client.ConnectAsync(buildId: "build"));
            client.EventReceived += notification =>
            {
                if (notification.Code == EngineEventKind.ConnectionClosing) client.Dispose();
            };
            context.Wait(client.ExitEngineAsync());
            context.Wait(composition.RequestExitAsync());
        }
        else context.Wait(composition.RequestExitAsync());
        Assert.Equal(new[] { "DrainRefreshAsync", "BeginShutdown", "SaveShutdownState", "StopMonitoring", "CompleteShutdown" }, steps);
        Assert.Empty(caps.CappedProcesses);
        Assert.Empty(freezes.FrozenApplications);
        Assert.Equal(1, limiter.Lifts);
        Assert.Equal(1, suspender.Resumes);
    }

    [Fact]
    public void EngineCompositionPreparesStagesInOriginalOrder()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var composition = new EngineRoleHost(fixture.Context, fixture.Role);
        var steps = new List<string>();
        fixture.Role.LifecycleStep = steps.Add;
        composition.PrepareStartup(() => steps.Add("Tray"));
        Assert.Equal(new[] { "LoadProgressAndReboundHistory", "LoadActivityHistory", "Tray",
            "LiftCapsLeftByPreviousRun", "ResumeFreezesLeftByPreviousRun", "PruneHealth" }, steps);
    }

    [Fact]
    public void ObservationExcludesInterfacePathBeforeGroupingAndPlanning()
    {
        using var context = new EnginePipeTests.Pump();
        var directory = Path.Combine(Path.GetTempPath(), "museram-c1b-sample-" + Guid.NewGuid().ToString("N"));
        var ui = new ProcessSnapshot(424240, "MuseRAM", Environment.ProcessPath, null,
            300L << 20, 0, 0, false, false, true, 90, 133_000_000_000_424_240);
        var other = ui with { ProcessId = 424241, Name = "other", ExecutablePath = @"C:\Apps\other.exe" };
        var engine = new EngineHost("test", directory, () => [ui, other]);
        engine.Settings.AutoOptimization = engine.Settings.ScheduledOptimizationEnabled =
            engine.Settings.GlobalReclaimIntervalEnabled = engine.Settings.GlobalReclaimStartupDelayEnabled =
            engine.Settings.LongIdleOptimizationEnabled = engine.Settings.DiagnosticDataCollectionEnabled =
            engine.Settings.RuntimeProgressPersistenceEnabled = engine.Settings.IntelligentCandidateSelection = false;
        using var role = new EngineHostRole(engine, context);
        context.Wait(role.Runtime.RefreshSnapshotAsync());
        Assert.DoesNotContain(engine.Families.SelectMany(family => family.Processes), process => process.ProcessId == ui.ProcessId);
        Assert.Contains(engine.Families.SelectMany(family => family.Processes), process => process.ProcessId == other.ProcessId);
        context.Wait(role.CloseAsync());
    }

    [Fact]
    public void OversizedOutgoingFrameClosesOnlyTransportAndCompletesWriter()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        var log = new List<string>();
        using var transport = new NamedPipeEngineTransport(new WaitingPipe(), true, fixture.Context, log.Add);
        transport.Start();
        Assert.True(transport.SendToClient(new() { Kind = EngineMessageKind.Event,
            Event = new(EngineEventKind.Status, new string('x', EngineMessageCodec.MaximumPayloadBytes + 1)) }));
        fixture.Context.Wait(transport.Completion);
        Assert.True(transport.IsClosed);
        Assert.Contains(log, message => message.Contains("too large", StringComparison.Ordinal));
        Assert.False(fixture.Role.Runtime.IsShutdownRequested);
    }

    private sealed class WaitingPipe() : System.IO.Pipes.PipeStream(System.IO.Pipes.PipeDirection.InOut, 0)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class FakeLimiter : IWorkingSetLimiter
    {
        public int Lifts;
        public bool TryApply(int pid, long start, long bytes) => true;
        public bool TryLift(int pid, long start, long bytes) { Lifts++; return true; }
    }

    private sealed class FakeSuspender : IProcessSuspender
    {
        public int Resumes;
        public bool TrySuspend(int pid, long start) => true;
        public bool TryTrim(int pid, long start) => true;
        public bool TryResume(int pid, long start) { Resumes++; return true; }
    }

    private sealed class FakeProcess : IInterfaceProcess
    {
        public int Id => 42;
        public bool HasExited { get; set; }
        public int Disposals;
        public void Dispose() => Disposals++;
    }
}
