using System.Diagnostics;
using System.Reflection;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class C2bTests
{
    [Theory]
    [InlineData("outside")]
    [InlineData("missing")]
    [InlineData("extension")]
    [InlineData("relative")]
    public void EngineRejectsInvalidStagedPathWithoutLaunchOrShutdown(string kind)
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        var updates = Path.Combine(AppContext.BaseDirectory, "c2b-updates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(updates);
        fixture.Host.Settings.UpdateDirectory = updates;
        var path = kind switch
        {
            "outside" => Path.Combine(AppContext.BaseDirectory, "c2b-outside-" + Guid.NewGuid().ToString("N") + ".exe"),
            "missing" => Path.Combine(updates, "missing.exe"),
            "extension" => Path.Combine(updates, "package.txt"),
            _ => "relative.exe"
        };
        if (kind is "outside" or "extension") File.WriteAllText(path, "fake");
        var launches = 0;
        var exits = 0;
        fixture.Role.LaunchUpdate = (_, _) => launches++;
        fixture.Role.ExitRequested += () => exits++;
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var result = fixture.Context.Wait(client.InstallUpdateAsync(path));
        Assert.Equal(StateResultCode.Failed, result.StateResult?.Code);
        Assert.NotEmpty(result.StateResult!.Error!);
        Assert.IsType(kind == "missing" ? typeof(FileNotFoundException) : typeof(InvalidDataException),
            Record.Exception(() => UpdateStorage.ValidateStagedExecutable(path, updates)));
        Assert.Equal(0, launches);
        Assert.Equal(0, exits);
        Assert.False(fixture.Role.Runtime.IsShutdownRequested);
    }

    [Fact]
    public void EngineLaunchesUpdaterWithOwnPidThenUsesWholeShutdown()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        var updates = Path.Combine(AppContext.BaseDirectory, "c2b-updates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(updates);
        var staged = Path.Combine(updates, "MuseRAM-staged.exe");
        File.WriteAllText(staged, "fake");
        fixture.Host.Settings.UpdateDirectory = updates;
        var steps = new List<string>();
        fixture.Role.LaunchUpdate = (path, pid) =>
        {
            Assert.Equal(staged, path);
            Assert.Equal(Environment.ProcessId, pid);
            Assert.False(fixture.Role.Runtime.IsShutdownRequested);
            var info = UpdateLauncher.CreateReplacementStartInfo(path, @"F:\isolated\MuseRAM.exe", updates, pid);
            Assert.Equal(pid.ToString(), info.ArgumentList[1]);
            Assert.Equal("--apply-update", info.ArgumentList[0]);
            Assert.Equal(path, info.FileName);
            steps.Add("launch");
        };
        using var composition = new EngineRoleHost(fixture.Context, fixture.Role);
        fixture.Role.LifecycleStep = steps.Add;
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        client.EventReceived += notification =>
        {
            if (notification.Code == EngineEventKind.ConnectionClosing)
            {
                steps.Add("closing");
                client.Dispose();
            }
        };
        var response = fixture.Context.Wait(client.InstallUpdateAsync(staged));
        Assert.Equal(StateResultCode.Success, response.StateResult?.Code);
        fixture.Context.Wait(composition.RequestExitAsync());
        Assert.Equal("launch", steps[0]);
        Assert.Contains("closing", steps);
        Assert.True(steps.IndexOf("BeginShutdown") > steps.IndexOf("launch"));
        Assert.Equal("CompleteShutdown", steps.Last(s => s != "closing"));
        Assert.True(fixture.Role.Runtime.IsShutdownRequested);
    }

    [Fact]
    public void FailedUpdaterLaunchLeavesEngineAndInterfaceRunning()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        var directory = Path.Combine(AppContext.BaseDirectory, "c2b-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, "package.exe");
        File.WriteAllText(staged, "fake");
        fixture.Host.Settings.UpdateDirectory = directory;
        fixture.Role.LaunchUpdate = (_, _) => throw new IOException("start failed");
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var result = fixture.Context.Wait(client.InstallUpdateAsync(staged));
        Assert.Equal(StateResultCode.Failed, result.StateResult?.Code);
        Assert.Equal("UpdateInstallerLaunchFailed", result.StateResult?.Error);
        Assert.True(fixture.Role.HasInterface);
        Assert.False(fixture.Role.Runtime.IsShutdownRequested);
    }

    private static readonly UpdateCompletionRequest Request = new(4242, @"F:\fake\MuseRAM.exe",
        @"F:\fake\MuseRAM.exe.rollback", @"F:\fake\updates", @"F:\fake\updates\package.exe");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdaterWaitsForEngineThenRetriesSharingConflictsWithoutRollback(bool unauthorized)
    {
        var operations = new FakeUpdateOperations { Failures = 3, Unauthorized = unauthorized };
        var complete = UpdateCompletionService.CompleteAsync(Request, _ => operations.Steps.Add("restart"), operations);
        Assert.Equal(new[] { "wait:4242:120" }, operations.Steps);
        operations.Exited.SetResult();
        await complete;
        Assert.Equal(3, operations.Delays);
        Assert.Equal(4, operations.Attempts);
        Assert.Equal(0, operations.Rollbacks);
        Assert.Equal("staged", operations.Target);
        Assert.Equal("restart", operations.Steps.Last());
        Assert.Contains(operations.Logs, line => line.Contains("Replacement succeeded"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdaterOnlyRollsBackAfterThirtySecondsOfReplacementFailures(bool unauthorized)
    {
        var operations = new FakeUpdateOperations { Failures = int.MaxValue, Unauthorized = unauthorized };
        operations.Exited.SetResult();
        var error = await Record.ExceptionAsync(() => UpdateCompletionService.CompleteAsync(Request,
            _ => throw new Exception("must not restart"), operations));
        Assert.IsType(unauthorized ? typeof(UnauthorizedAccessException) : typeof(IOException), error);
        Assert.Equal(60, operations.Delays);
        Assert.Equal(61, operations.Attempts);
        Assert.Equal(1, operations.Rollbacks);
        Assert.Equal("current", operations.Target);
        Assert.Contains(operations.Logs, line => line.Contains("Rollback completed"));
    }

    [Fact]
    public async Task EngineWaitTimeoutDoesNotCopyReplaceRollbackOrRestart()
    {
        var operations = new FakeUpdateOperations();
        operations.Exited.SetException(new TimeoutException());
        await Assert.ThrowsAsync<TimeoutException>(() => UpdateCompletionService.CompleteAsync(Request,
            _ => throw new Exception("must not restart"), operations));
        Assert.Equal(new[] { "wait:4242:120" }, operations.Steps);
        Assert.Equal(0, operations.Attempts);
        Assert.Equal(0, operations.Rollbacks);
    }

    [Fact]
    public async Task RestartFailureRestoresBackupAfterSuccessfulReplacement()
    {
        var operations = new FakeUpdateOperations();
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateCompletionService.ReplaceAndRestartAsync(Request,
            _ => throw new InvalidOperationException("restart failed"), operations));
        Assert.Equal(1, operations.Attempts);
        Assert.Equal(0, operations.Delays);
        Assert.Equal(1, operations.Rollbacks);
        Assert.Equal("current", operations.Target);
    }

    [Fact]
    public void UpdateLogAppendsBesideTargetAndWriteFailureIsIgnored()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "c2b-log-" + Guid.NewGuid().ToString("N"));
        var request = Request with { TargetExecutable = Path.Combine(directory, "MuseRAM.exe") };
        var operations = new UpdateCompletionOperations();
        operations.Log(request, "first");
        operations.Log(request, "second");
        var lines = File.ReadAllLines(Path.Combine(directory, "diagnostics", "update.log"));
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("first", lines[0]);
        Assert.EndsWith("second", lines[1]);
        var blocked = Path.Combine(directory, "blocked");
        File.WriteAllText(blocked, "fake");
        operations.Log(request with { TargetExecutable = Path.Combine(blocked, "MuseRAM.exe") }, "ignored");
        Assert.Equal("fake", File.ReadAllText(blocked));
    }

    [Theory]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, true, true)]
    public void DisconnectDecisionsAndRestartOrdering(bool closing, bool mainVisible, bool restart, bool prompt)
    {
        var steps = new List<string>();
        var recovery = new EngineDisconnectRecovery();
        void Handle() => recovery.Handle(closing, mainVisible,
            () => { steps.Add("dialog"); return restart; }, () => steps.Add("release"),
            info =>
            {
                Assert.Equal(TaskbarIdentity.EnginePath, info.FileName);
                Assert.Equal("MuseRAM.exe", Path.GetFileName(info.FileName));
                Assert.Empty(info.ArgumentList);
                Assert.Empty(info.Arguments);
                steps.Add("start");
            }, () => steps.Add("exit"), _ => steps.Add("failure"));
        Handle();
        Handle(); // A late duplicate channel-close notification cannot prompt or restart twice.
        Assert.Equal(prompt && restart ? new[] { "dialog", "release", "start", "exit" }
            : prompt ? new[] { "dialog", "exit" } : new[] { "exit" }, steps);
    }

    [Fact]
    public void RestartLaunchFailureStillExitsAndReportsFailure()
    {
        var steps = new List<string>();
        new EngineDisconnectRecovery().Handle(false, true, () => true, () => steps.Add("release"),
            _ => throw new IOException("fake"), () => steps.Add("exit"), _ => steps.Add("failure"));
        Assert.Equal(new[] { "release", "failure", "exit" }, steps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConnectionClosingAndUnexpectedTransportCloseUseRecoveryPolicy(bool normal)
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var closing = false;
        var prompts = 0;
        var exits = 0;
        var recovery = new EngineDisconnectRecovery();
        void Handle() => recovery.Handle(closing, true, () => { prompts++; return false; },
            () => throw new Exception(), _ => throw new Exception(), () => exits++, _ => throw new Exception());
        client.EventReceived += notification =>
        {
            if (notification.Code != EngineEventKind.ConnectionClosing) return;
            closing = true;
            Handle();
        };
        client.ConnectionChanged += status => { if (status != EngineResponseStatus.Success) Handle(); };
        if (normal) fixture.Role.NotifyInterface(new(EngineEventKind.ConnectionClosing));
        fixture.Context.Drain();
        fixture.Context.Wait(fixture.Role.DisconnectInterfaceAsync());
        fixture.Context.Drain();
        Assert.Equal(normal ? 0 : 1, prompts);
        Assert.Equal(1, exits);
    }

    [Fact]
    public void UnexpectedInterfaceExitKeepsCapsAndFreezesAndTrayCanLaunchAgain()
    {
        using var context = new EnginePipeTests.Pump();
        var directory = Path.Combine(Path.GetTempPath(), "museram-c2b-" + Guid.NewGuid().ToString("N"));
        var limiter = new FakeLimiter();
        var suspender = new FakeSuspender();
        var caps = new BackgroundMemoryCapController(limiter);
        var freezes = new ProcessFreezeController(suspender, selfProcessId: -1);
        var engine = new EngineHost("test", directory, () => [], freezes, caps);
        engine.Settings.DiagnosticDataCollectionEnabled = engine.Settings.RuntimeProgressPersistenceEnabled = false;
        using var role = new EngineHostRole(engine, context, buildId: "build");
        var starts = 0;
        Action? exited = null;
        using var composition = new EngineRoleHost(context, role, false, startInterface: (_, onExit) =>
        { starts++; exited = onExit; return new FakeProcess(); });
        typeof(EngineRoleHost).GetField("_ready", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(composition, true);
        void TrayOpen() => typeof(EngineRoleHost).GetMethod("OpenInterface", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(composition, ["TrayLeft", false, null, null]);
        TrayOpen();
        var channel = new LoopbackEngineChannel(context);
        context.Wait(role.OpenConnectionAsync(channel));
        using var client = new EngineClient(channel, context);
        context.Wait(client.ConnectAsync(buildId: "build"));
        context.Wait(client.InterfaceReadyAsync());
        var process = new ProcessSnapshot(424242, "app", @"C:\Apps\app.exe", null,
            300L << 20, 0, 0, false, false, true, 90, 133_000_000_000_424_242);
        var now = DateTimeOffset.UtcNow;
        var candidate = new MemoryCapCandidate("app|component:main", "App", process, 100L << 20);
        caps.Update([process], [candidate], true, now);
        caps.Update([process], [candidate], true, now.AddMinutes(3));
        Assert.True(freezes.Freeze(new("app", "App", @"C:\Apps", [process]), false, new HashSet<int>(), now).Succeeded);
        exited!();
        context.Drain();
        Assert.Single(caps.CappedProcesses);
        Assert.Single(freezes.FrozenApplications);
        Assert.Equal(0, limiter.Lifts);
        Assert.Equal(0, suspender.Resumes);
        Assert.False(role.HasInterface);
        Assert.False(role.Runtime.IsShutdownRequested);
        Assert.Equal(5_000, EngineRoleHost.InterfaceExitTrimDelayMilliseconds);
        TrayOpen();
        Assert.Equal(2, starts);
        var replacementChannel = new LoopbackEngineChannel(context);
        context.Wait(role.OpenConnectionAsync(replacementChannel));
        using var replacement = new EngineClient(replacementChannel, context);
        Assert.Equal(EngineResponseStatus.Success, context.Wait(replacement.ConnectAsync(buildId: "build")));
        Assert.Equal(1, replacement.LatestSnapshot!.MemoryCapCount);
        Assert.Equal(1, replacement.LatestSnapshot.FrozenCount);
        replacement.EventReceived += notification => { if (notification.Code == EngineEventKind.ConnectionClosing) replacement.Dispose(); };
        context.Wait(composition.RequestExitAsync());
        Assert.Equal(1, limiter.Lifts);
        Assert.Equal(1, suspender.Resumes);
    }

    private sealed class FakeUpdateOperations : UpdateCompletionOperations
    {
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<string> Steps { get; } = new();
        internal List<string> Logs { get; } = new();
        internal int Failures, Attempts, Delays, Rollbacks;
        internal bool Unauthorized;
        internal string Target = "current";
        private string _replacement = "";
        internal override Task WaitForExitAsync(int processId, TimeSpan timeout)
        { Steps.Add($"wait:{processId}:{timeout.TotalSeconds}"); return Exited.Task; }
        internal override long Timestamp => 0;
        internal override TimeSpan ElapsedSince(long timestamp) => TimeSpan.FromMilliseconds(Delays * 500);
        internal override Task DelayAsync(TimeSpan interval)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(500), interval);
            Assert.Equal(0, Rollbacks);
            Delays++;
            return Task.CompletedTask;
        }
        internal override void Copy(string source, string target)
        { Steps.Add("copy"); _replacement = source == Request.StagedExecutable ? "staged" : "current"; }
        internal override void Replace(string source, string target, string? backup)
        {
            if (backup is null) { Rollbacks++; Target = _replacement; return; }
            Attempts++;
            if (Attempts <= Failures)
                throw Unauthorized ? new UnauthorizedAccessException("sharing") : new IOException("sharing");
            Target = _replacement;
        }
        internal override bool Exists(string path) => path == Request.BackupExecutable;
        internal override void Delete(string path) => throw new Exception("no real files");
        internal override void Log(UpdateCompletionRequest request, string message) => Logs.Add(message);
    }

    private sealed class FakeProcess : IInterfaceProcess
    {
        public int Id => 42;
        public bool HasExited => false;
        public void Dispose() { }
    }
    private sealed class FakeLimiter : IWorkingSetLimiter
    {
        internal int Lifts;
        public bool TryApply(int pid, long start, long bytes) => true;
        public bool TryLift(int pid, long start, long bytes) { Lifts++; return true; }
    }
    private sealed class FakeSuspender : IProcessSuspender
    {
        internal int Resumes;
        public bool TrySuspend(int pid, long start) => true;
        public bool TryTrim(int pid, long start) => true;
        public bool TryResume(int pid, long start) { Resumes++; return true; }
    }
}
