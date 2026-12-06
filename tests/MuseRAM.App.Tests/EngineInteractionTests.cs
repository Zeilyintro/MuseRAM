using System.Collections.Concurrent;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class EngineInteractionTests
{
    [Fact]
    public void AllInteractionContractsRoundTrip()
    {
        var identity = new EngineApplicationIdentity("family", "应用", @"C:\Apps\app.exe");
        var service = new ServiceSuggestion(new("svc", "服务", @"C:\svc.exe", true, false, 123), "应用", false, "impact", "ServiceImpactApplication");
        var messages = Enum.GetValues<EngineRequestKind>().Where(kind => kind >= EngineRequestKind.AcquireBusyLease)
            .Select(kind => new EngineMessage { Kind = EngineMessageKind.Request, RequestId = 123,
                Request = new(kind, BusyLease: new("reason", TimeSpan.FromMinutes(30)), LeaseId: "lease",
                    DeepRelease: new("lease", [identity], ["svc"]), Force: true, Identity: identity) }).ToList();
        foreach (var code in Enum.GetValues<DeepReleaseCode>())
            messages.Add(new() { Kind = EngineMessageKind.Response, RequestId = 123, Response = new(EngineResponseStatus.Success,
                DeepRelease: new(code, "lease", [new(identity, 1024, BackgroundActivityState.Idle, true)], [service], true, 3)) });
        foreach (var code in Enum.GetValues<BusyLeaseCode>())
            messages.Add(new() { Kind = EngineMessageKind.Response, RequestId = 123, Response = new(EngineResponseStatus.Success, BusyLease: new(code, "lease")) });
        foreach (var refusal in Enum.GetValues<FreezeRefusal>())
            messages.Add(new() { Kind = EngineMessageKind.Response, RequestId = 123, Response = new(EngineResponseStatus.Success, Freeze: new(refusal, "应用", 123, true)) });
        foreach (var reason in Enum.GetValues<ThawReason>())
            messages.Add(new() { Kind = EngineMessageKind.Event, Event = new(EngineEventKind.Thawed,
                Thawed: new([new(identity.FamilyKey, identity.DisplayName, reason, 2)], true, true)) });
        foreach (var message in messages)
        {
            var encoded = EngineMessageCodec.Encode(message);
            var decoded = EngineMessageCodec.Decode(encoded, out var consumed);
            Assert.Equal(EngineDecodeStatus.Success, decoded.Status);
            Assert.Equal(encoded.Length, consumed);
            Assert.Equal(encoded, EngineMessageCodec.Encode(decoded.Message!));
        }
    }

    [Fact]
    public Task LeaseBlocksTicksDueWorkAndEveryManualCommandThenResumes() => OnOwnerThread(async context =>
    {
        var captureCount = 0;
        var (engine, runtime, _) = Create(context, () => { captureCount++; return []; });
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            client.Connect();
            await client.GetCoreSnapshotAsync();
            var lease = (await client.AcquireBusyLeaseAsync("test", TimeSpan.FromMinutes(30))).BusyLease!;
            Assert.Equal(BusyLeaseCode.Acquired, lease.Code);
            Assert.True(runtime.IsBusy);
            Assert.True((await client.GetCoreSnapshotAsync()).Snapshot!.IsBusy);
            await runtime.TickAsync();
            Assert.Equal(0, captureCount);
            engine.Settings.GlobalReclaimIntervalEnabled = true;
            engine.GlobalReclaimIntervalAnchor = DateTimeOffset.UtcNow.AddDays(-1);
            await runtime.RefreshSnapshotAsync(true);
            Assert.Equal(1, captureCount); // Lease-owned refresh observes, but due work skips.
            Assert.Empty(engine.ActivityHistory);
            Assert.Equal(EngineRunResultCode.Busy, (await client.OptimizeAsync(new())).Run!.Code);
            Assert.Equal(EngineRunResultCode.Busy, (await client.GlobalReclaimAsync()).Run!.Code);
            Assert.Equal(DeepReleaseCode.Busy, (await client.PrepareDeepReleaseAsync()).DeepRelease!.Code);
            var identity = new EngineApplicationIdentity("gone", "Gone");
            Assert.True((await client.CheckFreezeAsync(identity)).Freeze!.Busy);
            Assert.True((await client.FreezeAsync(identity)).Freeze!.Busy);
            Assert.Equal(EngineRunResultCode.Busy, (await client.ThawAsync(identity)).Run!.Code);
            Assert.Equal(EngineRunResultCode.Busy, (await client.ThawAllAsync()).Run!.Code);
            Assert.Equal(BusyLeaseCode.Busy, (await client.AcquireBusyLeaseAsync("second", TimeSpan.FromMinutes(1))).BusyLease!.Code);
            await client.ReleaseBusyLeaseAsync("wrong");
            runtime.SetBusy(false); // A runtime busy transition cannot clear an outstanding lease.
            Assert.True(runtime.IsBusy);
            await client.ReleaseBusyLeaseAsync(lease.LeaseId!);
            await client.ReleaseBusyLeaseAsync(lease.LeaseId!);
            Assert.False(runtime.IsBusy);
            engine.Settings.GlobalReclaimIntervalEnabled = false;
            await runtime.TickAsync();
            Assert.Equal(2, captureCount);
            Assert.Equal(EngineRunResultCode.NoCandidates, (await client.OptimizeAsync(new())).Run!.Code);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LeaseExpiresOrDisconnectsAndNewLeaseIgnoresStaleRelease(bool disconnect) => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => []);
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            client.Connect();
            await client.GetCoreSnapshotAsync();
            var first = (await client.AcquireBusyLeaseAsync("test", disconnect ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(40))).BusyLease!;
            if (disconnect) client.Dispose();
            await UntilAsync(() => !runtime.IsBusy);
            var next = runtime.AcquireBusyLease("next", TimeSpan.FromMinutes(1));
            Assert.Equal(BusyLeaseCode.Acquired, next.Code);
            await runtime.ReleaseBusyLeaseAsync(first.LeaseId!);
            Assert.True(runtime.IsBusy);
            await runtime.ReleaseBusyLeaseAsync(next.LeaseId!);
            Assert.False(runtime.IsBusy);
        }
    });

    [Fact]
    public Task EmptyPrepareAndSelectionCancellationReleaseWithoutActions() => OnOwnerThread(async context =>
    {
        IReadOnlyList<ProcessSnapshot> processes = [];
        var (engine, runtime, _) = Create(context, () => processes);
        using (runtime)
        {
            var fake = new FakeProcesses();
            runtime.DeepReleaseProcesses = fake;
            Assert.Equal(DeepReleaseCode.NoCandidates, (await runtime.PrepareDeepReleaseAsync()).Code);
            Assert.False(runtime.IsBusy);
            processes = [Process()];
            var prepared = await runtime.PrepareDeepReleaseAsync();
            Assert.Equal(DeepReleaseCode.Prepared, prepared.Code);
            Assert.Single(prepared.Candidates!);
            await runtime.ReleaseBusyLeaseAsync(prepared.LeaseId!);
            Assert.False(runtime.IsBusy);
            Assert.Empty(fake.Calls);
            Assert.Empty(engine.ActivityHistory);
        }
    });

    [Theory]
    [InlineData("gone")]
    [InlineData("foreground")]
    [InlineData("pid-reused")]
    [InlineData("protected")]
    public Task ExecuteSafetyRecheckCanRemoveAllCandidates(string change) => OnOwnerThread(async context =>
    {
        IReadOnlyList<ProcessSnapshot> processes = [Process()];
        var (engine, runtime, _) = Create(context, () => processes);
        using (runtime)
        {
            var fake = new FakeProcesses();
            runtime.DeepReleaseProcesses = fake;
            var prepared = await runtime.PrepareDeepReleaseAsync();
            processes = change switch
            {
                "gone" => [], "foreground" => [Process() with { IsForeground = true }],
                "pid-reused" => [Process() with { StartTimeFileTimeUtc = 456 }], _ => processes
            };
            if (change == "protected") engine.Settings.ProtectedPaths = [Process().ExecutablePath!];
            var result = await runtime.ExecuteDeepReleaseAsync(Select(prepared));
            Assert.Equal(DeepReleaseCode.NoCandidates, result.Code);
            Assert.False(runtime.IsBusy);
            Assert.Empty(fake.Calls);
            Assert.Empty(engine.ActivityHistory);
        }
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public Task DeepReleaseConfirmationServicesHistoryAndRefreshKeepOrder(bool enhanced, bool force) => OnOwnerThread(async context =>
    {
        var captures = 0;
        var (engine, runtime, _) = Create(context, () => { captures++; return [Process()]; });
        using (runtime)
        {
            var calls = new List<string>();
            runtime.DeepReleaseProcesses = new FakeProcesses(calls);
            runtime.CaptureServicesOverride = Services;
            runtime.StopServiceOverride = name => { calls.Add("service:" + name); return new(name, true, null); };
            engine.Settings.EnhancedSafety = enhanced;
            var prepared = await runtime.PrepareDeepReleaseAsync();
            engine.Settings.EnhancedSafety = !enhanced; // Capture safety once during preparation.
            var result = await runtime.ExecuteDeepReleaseAsync(Select(prepared, services: ["DiagTrack", "unprepared"]));
            if (enhanced)
            {
                Assert.Equal(DeepReleaseCode.NeedsForceTermination, result.Code);
                Assert.Equal(1, result.RemainingCount);
                Assert.True(runtime.IsBusy);
                Assert.Empty(engine.ActivityHistory);
                Assert.DoesNotContain(calls, call => call.StartsWith("service:"));
                Assert.Equal(DeepReleaseCode.Completed, (await runtime.CompleteDeepReleaseAsync(prepared.LeaseId!, force)).Code);
            }
            else Assert.Equal(DeepReleaseCode.Completed, result.Code);
            Assert.Equal(enhanced && !force ? new[] { "close", "running", "service:DiagTrack" }
                : new[] { "close", "running", "kill", "service:DiagTrack" }, calls);
            Assert.False(runtime.IsBusy);
            Assert.Equal(3, captures);
            var history = Assert.Single(engine.HistoryStore.Load());
            Assert.Equal("DeepReleaseHistoryFormat", history.ResourceKey);
            Assert.Equal(new[] { "1", "1" }, history.Arguments);
            Assert.Equal(DeepReleaseCode.LeaseExpired, (await runtime.CompleteDeepReleaseAsync(prepared.LeaseId!, true)).Code);
            Assert.Single(engine.ActivityHistory);
        }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task AutomaticLeaseEndBeforeOrAfterClose(bool afterClose, bool disconnect) => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            client.Connect();
            await client.GetCoreSnapshotAsync();
            var calls = new List<string>();
            runtime.DeepReleaseProcesses = new FakeProcesses(calls);
            runtime.CaptureServicesOverride = Services;
            runtime.StopServiceOverride = name => { calls.Add("service"); return new(name, true, null); };
            runtime.DeepReleaseLeaseDuration = disconnect ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(150);
            var prepared = (await client.PrepareDeepReleaseAsync()).DeepRelease!;
            if (afterClose)
                Assert.Equal(DeepReleaseCode.NeedsForceTermination,
                    (await client.ExecuteDeepReleaseAsync(Select(prepared, ["DiagTrack"]))).DeepRelease!.Code);
            if (disconnect) client.Dispose();
            await UntilAsync(() => !runtime.IsBusy);
            Assert.DoesNotContain("kill", calls);
            if (afterClose)
            {
                Assert.Equal(new[] { "close", "running", "service" }, calls);
                Assert.Single(engine.HistoryStore.Load());
            }
            else { Assert.Empty(calls); Assert.Empty(engine.ActivityHistory); }
        }
    });

    [Fact]
    public Task DisconnectDuringGraceDrainsOnceWithoutForce() => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        {
            var calls = new List<string>();
            var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.DeepReleaseDelay = _ => grace.Task;
            runtime.DeepReleaseProcesses = new FakeProcesses(calls);
            runtime.CaptureServicesOverride = Services;
            runtime.StopServiceOverride = name => { calls.Add("service"); return new(name, true, null); };
            var prepared = await runtime.PrepareDeepReleaseAsync();
            var execution = runtime.ExecuteDeepReleaseAsync(Select(prepared, ["DiagTrack"]));
            await UntilAsync(() => calls.Contains("close"));
            var release = runtime.ClientDisconnectedAsync();
            Assert.True(runtime.IsBusy);
            Assert.False(release.IsCompleted);
            grace.SetResult();
            await Task.WhenAll(execution, release);
            Assert.False(runtime.IsBusy);
            Assert.Equal(new[] { "close", "running", "service" }, calls);
            Assert.Single(engine.ActivityHistory);
        }
    });

    [Fact]
    public Task DisconnectDuringPreparationDoesNotExecuteAnything() => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        using (var entered = new ManualResetEventSlim())
        using (var proceed = new ManualResetEventSlim())
        {
            var calls = new List<string>();
            runtime.DeepReleaseProcesses = new FakeProcesses(calls);
            runtime.CaptureServicesOverride = () =>
            {
                entered.Set();
                if (!proceed.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException();
                return Services();
            };
            var prepare = runtime.PrepareDeepReleaseAsync();
            await UntilAsync(() => entered.IsSet);
            var cleanup = runtime.ClientDisconnectedAsync();
            Assert.True(runtime.IsBusy);
            proceed.Set();
            Assert.Equal(DeepReleaseCode.LeaseExpired, (await prepare).Code);
            await cleanup;
            Assert.False(runtime.IsBusy);
            Assert.Empty(calls);
            Assert.Empty(engine.ActivityHistory);
        }
    });

    [Fact]
    public Task DuplicateExecuteAndCompleteCannotRepeatSideEffects() => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        {
            var calls = new List<string>();
            var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.DeepReleaseDelay = _ => grace.Task;
            runtime.DeepReleaseProcesses = new FakeProcesses(calls);
            var prepared = await runtime.PrepareDeepReleaseAsync();
            var command = Select(prepared);
            var first = runtime.ExecuteDeepReleaseAsync(command);
            await UntilAsync(() => calls.Contains("close"));
            Assert.Equal(DeepReleaseCode.LeaseExpired, (await runtime.ExecuteDeepReleaseAsync(command)).Code);
            Assert.Equal(DeepReleaseCode.LeaseExpired, (await runtime.CompleteDeepReleaseAsync(prepared.LeaseId!, true)).Code);
            grace.SetResult();
            Assert.Equal(DeepReleaseCode.NeedsForceTermination, (await first).Code);
            Assert.Equal(DeepReleaseCode.LeaseExpired, (await runtime.ExecuteDeepReleaseAsync(command)).Code);
            Assert.Equal(DeepReleaseCode.Completed, (await runtime.CompleteDeepReleaseAsync(prepared.LeaseId!, false)).Code);
            Assert.Equal(DeepReleaseCode.LeaseExpired, (await runtime.CompleteDeepReleaseAsync(prepared.LeaseId!, true)).Code);
            Assert.Equal(new[] { "close", "running" }, calls);
            Assert.Single(engine.ActivityHistory);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceOnlySelectionCompletesAndCountsOnlySuccessfulStops(bool success) => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => []);
        using (runtime)
        {
            var fake = new FakeProcesses();
            runtime.DeepReleaseProcesses = fake;
            runtime.CaptureServicesOverride = Services;
            var stops = 0;
            runtime.StopServiceOverride = name => { stops++; return new(name, success, "test error"); };
            var prepared = await runtime.PrepareDeepReleaseAsync();
            Assert.Equal(DeepReleaseCode.Prepared, prepared.Code);
            Assert.Empty(prepared.Candidates!);
            Assert.Single(prepared.Services!);
            Assert.Equal(DeepReleaseCode.Completed, (await runtime.ExecuteDeepReleaseAsync(Select(prepared, ["DiagTrack"]))).Code);
            Assert.Equal(1, stops);
            Assert.Empty(fake.Calls);
            Assert.False(runtime.IsBusy);
            Assert.Equal(new[] { "0", success ? "1" : "0" }, Assert.Single(engine.HistoryStore.Load()).Arguments);
        }
    });

    [Fact]
    public Task NoRemainingProcessesSkipsConfirmationAndKill() => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        {
            runtime.DeepReleaseProcesses = new DeepReleaseProcesses
            {
                OpenProcess = _ => new FakeProcess { HasExited = true }, ForegroundProcessId = () => null
            };
            var prepared = await runtime.PrepareDeepReleaseAsync();
            Assert.Equal(DeepReleaseCode.Completed, (await runtime.ExecuteDeepReleaseAsync(Select(prepared))).Code);
            Assert.False(runtime.IsBusy);
            Assert.Single(engine.ActivityHistory);
        }
    });

    [Fact]
    public Task AudioQueryFailureStillAllowsFreezeAndInvalidLeasesDoNotSetBusy() => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        {
            Assert.Equal(BusyLeaseCode.InvalidRequest, runtime.AcquireBusyLease("", TimeSpan.FromMinutes(1)).Code);
            Assert.Equal(BusyLeaseCode.InvalidRequest, runtime.AcquireBusyLease("reason", TimeSpan.Zero).Code);
            Assert.False(runtime.IsBusy);
            await runtime.RefreshSnapshotAsync();
            engine.QueryAudioSessions = () => null;
            Assert.Equal(FreezeRefusal.None, runtime.CheckFreeze(Identity(engine)).Refusal);
            Assert.Equal(FreezeRefusal.None, runtime.Freeze(Identity(engine)).Refusal);
            runtime.ThawAll();
        }
    });

    [Theory]
    [InlineData("valid", true)]
    [InlineData("pid-reused", false)]
    [InlineData("missing-time", false)]
    [InlineData("foreground", false)]
    [InlineData("exited", false)]
    public Task ForceReopensAndChecksIdentityAndForeground(string condition, bool killed) => OnOwnerThread(async context =>
    {
        var (_, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        {
            var actual = new FakeProcess { StartTimeFileTimeUtc = Process().StartTimeFileTimeUtc };
            var opens = 0;
            int? foreground = null;
            runtime.DeepReleaseProcesses = new DeepReleaseProcesses
            {
                OpenProcess = pid => { Assert.Equal(Process().ProcessId, pid); opens++; return actual; },
                ForegroundProcessId = () => foreground
            };
            var prepared = await runtime.PrepareDeepReleaseAsync();
            Assert.Equal(DeepReleaseCode.NeedsForceTermination, (await runtime.ExecuteDeepReleaseAsync(Select(prepared))).Code);
            switch (condition)
            {
                case "pid-reused": actual.StartTimeFileTimeUtc++; break;
                case "missing-time": actual.StartTimeFileTimeUtc = null; break;
                case "foreground": foreground = Process().ProcessId; break;
                case "exited": actual.HasExited = true; break;
            }
            await runtime.CompleteDeepReleaseAsync(prepared.LeaseId!, true);
            Assert.Equal(3, opens);
            Assert.Equal(killed, actual.Killed);
        }
    });

    [Theory]
    [InlineData(FreezeRefusal.None)]
    [InlineData(FreezeRefusal.AlreadyFrozen)]
    [InlineData(FreezeRefusal.Protected)]
    [InlineData(FreezeRefusal.Foreground)]
    [InlineData(FreezeRefusal.VisibleWindow)]
    [InlineData(FreezeRefusal.MuseRamProcess)]
    [InlineData(FreezeRefusal.SystemProcess)]
    [InlineData(FreezeRefusal.MissingIdentity)]
    [InlineData(FreezeRefusal.AudioActive)]
    public Task FreezeCheckReturnsEveryRefusal(FreezeRefusal expected) => OnOwnerThread(async context =>
    {
        var process = Process();
        if (expected == FreezeRefusal.Foreground) process = process with { IsForeground = true };
        if (expected == FreezeRefusal.VisibleWindow) process = process with { HasVisibleWindow = true };
        if (expected == FreezeRefusal.MuseRamProcess) process = process with { ProcessId = Environment.ProcessId };
        if (expected == FreezeRefusal.SystemProcess) process = process with { Name = "csrss", ExecutablePath = @"C:\Windows\System32\csrss.exe" };
        if (expected == FreezeRefusal.MissingIdentity) process = process with { StartTimeFileTimeUtc = null };
        var (engine, runtime, _) = Create(context, () => [process]);
        using (runtime)
        {
            if (expected == FreezeRefusal.Protected) engine.Settings.ProtectedPaths = [process.ExecutablePath!];
            engine.QueryAudioSessions = () => expected == FreezeRefusal.AudioActive ? new HashSet<int> { process.ProcessId } : new HashSet<int>();
            await runtime.RefreshSnapshotAsync();
            var family = engine.Families.Single();
            if (expected == FreezeRefusal.AlreadyFrozen)
                Assert.True(engine.Freezes.Freeze(family, false, new HashSet<int>(), DateTimeOffset.UtcNow).Succeeded);
            Assert.Equal(expected, runtime.CheckFreeze(new(family.Key, family.DisplayName)).Refusal);
            Assert.Equal(FreezeRefusal.MissingIdentity, runtime.CheckFreeze(new("gone", "gone")).Refusal);
        }
    });

    [Theory]
    [InlineData("foreground")]
    [InlineData("gone")]
    [InlineData("protected")]
    [InlineData("audio")]
    public Task FreezeRechecksAfterConfirmation(string change) => OnOwnerThread(async context =>
    {
        IReadOnlyList<ProcessSnapshot> processes = [Process()];
        var (engine, runtime, suspender) = Create(context, () => processes);
        using (runtime)
        {
            await runtime.RefreshSnapshotAsync();
            var identity = Identity(engine);
            Assert.Equal(FreezeRefusal.None, runtime.CheckFreeze(identity).Refusal);
            if (change == "gone") processes = [];
            if (change == "foreground") processes = [Process() with { IsForeground = true }];
            if (change == "protected") engine.Settings.ProtectedPaths = [Process().ExecutablePath!];
            if (change == "audio") engine.QueryAudioSessions = () => new HashSet<int> { Process().ProcessId };
            await runtime.RefreshSnapshotAsync();
            var refusal = runtime.Freeze(identity).Refusal;
            Assert.Equal(change switch { "gone" => FreezeRefusal.MissingIdentity, "foreground" => FreezeRefusal.Foreground,
                "protected" => FreezeRefusal.Protected, _ => FreezeRefusal.AudioActive }, refusal);
            Assert.Empty(suspender.Calls);
            Assert.False(engine.FrozenProcessStore.Exists);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FreezePersistsBeforeSuspendThenUpdatesAndThawsThroughEvent(bool succeed) => OnOwnerThread(async context =>
    {
        var (engine, runtime, suspender) = Create(context, () => [Process()]);
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            client.Connect();
            await client.GetCoreSnapshotAsync();
            await runtime.RefreshSnapshotAsync();
            var identity = Identity(engine);
            suspender.Suspend = () =>
            {
                Assert.Equal(new[] { new FrozenProcessIdentity(Process().ProcessId, Process().StartTimeFileTimeUtc!.Value) }, engine.FrozenProcessStore.Load());
                Assert.Empty(engine.Freezes.FrozenApplications);
                return succeed;
            };
            var result = (await client.FreezeAsync(identity)).Freeze!;
            Assert.Equal(succeed ? FreezeRefusal.None : FreezeRefusal.SuspendFailed, result.Refusal);
            Assert.Equal(succeed, engine.FrozenProcessStore.Exists);
            if (!succeed) { Assert.Equal(new[] { "suspend" }, suspender.Calls); return; }
            Assert.Equal(new[] { "suspend", "trim" }, suspender.Calls);
            Assert.Equal(Process().WorkingSetBytes, result.WorkingSetBeforeBytes);
            Assert.Equal(identity.DisplayName, result.DisplayName);
            var events = new List<EngineThawed>();
            client.EventReceived += notification =>
            {
                if (notification.Thawed is { } thawed)
                {
                    Assert.Equal(context.OwnerThread, Environment.CurrentManagedThreadId);
                    Assert.False(engine.FrozenProcessStore.Exists);
                    events.Add(thawed);
                }
            };
            suspender.ResumeSuccess = false;
            await client.ThawAsync(identity);
            var thaw = Assert.Single(events);
            Assert.True(thaw.UserRequested);
            Assert.True(thaw.NeedsPrompt);
            Assert.Equal(new EngineThawResult(identity.FamilyKey, identity.DisplayName, ThawReason.User, 1), Assert.Single(thaw.Results));
            await client.ThawAllAsync();
            Assert.Single(events); // Empty thaw emits nothing.
        }
    });

    [Theory]
    [InlineData(ThawReason.User, true)]
    [InlineData(ThawReason.Foreground, true)]
    [InlineData(ThawReason.NewProcess, true)]
    [InlineData(ThawReason.Exit, false)]
    [InlineData(ThawReason.SessionEnding, false)]
    [InlineData(ThawReason.ProcessGone, false)]
    public Task ThawEventFieldsAndPromptPolicy(ThawReason reason, bool prompt) => OnOwnerThread(async context =>
    {
        var (engine, runtime, _) = Create(context, () => [Process()]);
        using (runtime)
        {
            await runtime.RefreshSnapshotAsync();
            var family = engine.Families.Single();
            var frozen = engine.Freezes.Freeze(family, false, new HashSet<int>(), DateTimeOffset.UtcNow).Application!;
            EngineThawed? notification = null;
            engine.FreezeEvent += create => notification = create().Thawed;
            engine.ReportThaw([new(frozen, reason, 2)], announce: reason == ThawReason.User);
            Assert.NotNull(notification);
            Assert.Equal(prompt, notification.NeedsPrompt);
            Assert.Equal(reason == ThawReason.User, notification.UserRequested);
            Assert.Equal(reason, notification.Results.Single().Reason);
            Assert.Equal(2, notification.Results.Single().ResumeFailures);
        }
    });

    [Fact]
    public void UpdateAndUiUseCommandsAndSnapshotBusyOnly()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var code = File.ReadAllText(Path.Combine(directory, "MainWindow.xaml.cs"));
        var start = code.IndexOf("private async Task HandleAvailableUpdateAsync", StringComparison.Ordinal);
        var end = code.IndexOf("private Window ShowUpdateDownloadProgressDialog", start, StringComparison.Ordinal);
        var download = code[start..end];
        Assert.Contains("AcquireBusyLeaseAsync(\"UpdateDownload\", TimeSpan.FromMinutes(30))", download);
        Assert.Contains("await _engineClient.ReleaseBusyLeaseAsync(leaseId);", download);
        Assert.DoesNotContain("SetBusyState", code);
        var partials = Directory.GetFiles(directory, "MainWindow*.cs").Select(File.ReadAllText).ToArray();
        Assert.Equal(1, partials.Sum(part => part.Split("ApplyBusyState(snapshot.IsBusy);").Length - 1));
        Assert.DoesNotContain(partials, part => part.Contains("_engine.Freezes") || part.Contains("_engine.FrozenProcessStore") || part.Contains("_engine.PersistFrozenProcesses"));
    }

    [Theory]
    [InlineData(UiLanguage.ChineseSimplified)]
    [InlineData(UiLanguage.English)]
    public void DeepReleaseHistoryLogMatchesOriginal(UiLanguage language)
    {
        var history = ActivityHistoryEntry.Create("DeepReleaseHistoryFormat", [3, 2]);
        Assert.Equal(history.Format(language), RunHistoryText.Format(history, language));
    }

    private static EngineApplicationIdentity Identity(EngineHost engine)
    {
        var family = engine.Families.Single();
        return new(family.Key, family.DisplayName, family.Processes[0].ExecutablePath);
    }
    private static ProcessSnapshot Process() => new(424242, "app", @"C:\Apps\app.exe", null,
        512L * 1024 * 1024, 0, 0, false, false, true, 90, 133_000_000_000_424_242);
    private static IReadOnlyList<WindowsServiceDescriptor> Services() => [new("DiagTrack", "Telemetry", null, true, true)];
    private static ExecuteDeepReleaseCommand Select(DeepReleaseResult prepared, string[]? services = null) =>
        new(prepared.LeaseId!, prepared.Candidates!.Select(item => item.Identity).ToArray(), services ?? []);
    private static (EngineHost, EngineRuntime, FakeSuspender) Create(OwnerContext context, Func<IReadOnlyList<ProcessSnapshot>> capture)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-b3c-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var suspender = new FakeSuspender();
        var engine = new EngineHost("test", directory, capture,
            new ProcessFreezeController(suspender), new BackgroundMemoryCapController(new FakeLimiter()));
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.Settings.IntelligentCandidateSelection = false;
        engine.Settings.RuntimeProgressPersistenceEnabled = false;
        engine.Settings.AutoOptimization = false;
        engine.Settings.ScheduledOptimizationEnabled = false;
        engine.Settings.GlobalReclaimIntervalEnabled = false;
        engine.Settings.GlobalReclaimStartupDelayEnabled = false;
        engine.Settings.LongIdleOptimizationEnabled = false;
        engine.Settings.EnhancedSafety = true;
        engine.Settings.ProtectedPaths = [];
        engine.QueryAudioSessions = () => new HashSet<int>();
        var runtime = new EngineRuntime(engine, context, new ObservationHooks());
        runtime.CaptureServicesOverride = () => [];
        runtime.DeepReleaseDelay = _ => Task.CompletedTask;
        return (engine, runtime, suspender);
    }
    private static async Task UntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Owner-thread condition was not reached.");
            await Task.Delay(5);
        }
    }
    private sealed class FakeProcesses(List<string>? calls = null) : IDeepReleaseProcesses
    {
        public List<string> Calls { get; } = calls ?? [];
        public bool Close(DeepReleaseTarget target) { Calls.Add("close"); return true; }
        public bool IsRunning(DeepReleaseTarget target) { Calls.Add("running"); return true; }
        public void Terminate(DeepReleaseTarget target) { Calls.Add("kill"); }
    }
    private sealed class FakeProcess : IDeepReleaseProcess
    {
        public bool HasExited { get; set; }
        public long? StartTimeFileTimeUtc { get; set; }
        public IntPtr MainWindowHandle => IntPtr.Zero;
        public bool Killed;
        public void CloseMainWindow() { }
        public void Kill() => Killed = true;
        public void WaitForExit() { }
        public void Dispose() { }
    }
    private sealed class FakeSuspender : IProcessSuspender
    {
        public List<string> Calls { get; } = [];
        public Func<bool> Suspend = () => true;
        public bool ResumeSuccess = true;
        public bool TrySuspend(int pid, long start) { Calls.Add("suspend"); return Suspend(); }
        public bool TryResume(int pid, long start) { Calls.Add("resume"); return ResumeSuccess; }
        public bool TryTrim(int pid, long start) { Calls.Add("trim"); return true; }
    }
    private sealed class FakeLimiter : IWorkingSetLimiter
    {
        public bool TryApply(int pid, long start, long bytes) => throw new InvalidOperationException("No real limits in interaction tests.");
        public bool TryLift(int pid, long start, long bytes) => throw new InvalidOperationException("No real limits in interaction tests.");
    }

    private sealed class ObservationHooks : IEngineObservationHooks
    {
        public void AfterRuleStatesObserved() { }
        public void AfterReboundHistoryObserved() { }
        public void AfterBenefitLearningObserved() { }
        public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory) { }
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException("Learning disabled");
        public TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Runtime owns clock");
    }
    private static Task OnOwnerThread(Func<OwnerContext, Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var context = new OwnerContext();
            SynchronizationContext.SetSynchronizationContext(context);
            context.Post(async _ =>
            {
                try { await action(context); completion.SetResult(); }
                catch (Exception exception) { completion.SetException(exception); }
                finally { context.Finish(); }
            }, null);
            context.Run();
        }) { IsBackground = true };
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class OwnerContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        public int OwnerThread { get; } = Environment.CurrentManagedThreadId;
        public int ForeignPosts;
        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (Environment.CurrentManagedThreadId != OwnerThread) Interlocked.Increment(ref ForeignPosts);
            _queue.Add((callback, state));
        }
        public void Run()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
        }
        public void Finish() => _queue.CompleteAdding();
        public void Dispose() => _queue.Dispose();
    }

}
