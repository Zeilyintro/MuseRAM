using System.Collections.Concurrent;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class EngineRuntimeTests
{
    [Fact]
    public Task HeadlessStartupSamplesTwiceAndShutdownPersistsInOriginalOrder() => OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context);
        using (runtime)
        {
            runtime.LoadProgressAndReboundHistory();
            runtime.LoadActivityHistory();
            runtime.LiftCapsLeftByPreviousRun();
            runtime.ResumeFreezesLeftByPreviousRun();
            await runtime.StartAsync();
            Assert.Equal(2, hooks.Samples);
            engine.ReboundRunHistory.Add(new ReboundHistoryRun(1, OptimizationRunKind.Manual,
                DateTimeOffset.Now, DateTimeOffset.Now, ReboundObservationState.Completed, []));
            engine.HealthAccumulator.Observe(DateTimeOffset.Now, engine.CurrentMemory, []);
            engine.Settings.RuntimeProgressPersistenceEnabled = true;
            runtime.RestoredSessionUptime = TimeSpan.FromMinutes(20);
            await runtime.ShutdownAsync();
            var progress = engine.RuntimeProgressStore.LoadWithStatus(DateTimeOffset.UtcNow).Progress;
            Assert.NotNull(progress);
            Assert.True(progress.SessionUptimeSeconds >= 1200);
            Assert.NotNull(engine.ReboundHistoryStore.LoadWithStatus(DateTimeOffset.UtcNow).History);
            Assert.Null(engine.HealthAccumulator.Snapshot());
            var count = hooks.Samples;
            await runtime.TickAsync();
            Assert.Equal(count, hooks.Samples);
            Assert.False(await runtime.RefreshSnapshotAsync(true));

            // Check the actual split-phase implementation as well as the persisted end state.
            var code = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EngineRuntime.Lifecycle.cs"));
            var shutdown = code[code.IndexOf("public async Task ShutdownAsync()", StringComparison.Ordinal)..];
            AssertOrdered(shutdown, "await DrainRefreshAsync()", "BeginShutdown()", "SaveShutdownState()",
                "StopMonitoring()", "CompleteShutdown()");
            var save = code[code.IndexOf("public void SaveShutdownState()", StringComparison.Ordinal)..];
            AssertOrdered(save, "LiftAll", "SynchronizeReboundRunHistory", "SaveReboundHistoryIfDue",
                "SaveRuntimeProgressIfDue", "FlushHealth", "StopMonitoring", "FlushCalibrationWrites");
        }
    });

    [Fact]
    public Task BusyTickSkipsSamplingAndBusyNotificationsKeepRepeatedAssignments() => OnOwnerThread(async context =>
    {
        var (_, hooks, runtime) = Create(context);
        using (runtime)
        {
            var changes = new List<bool>();
            runtime.BusyChanged += changes.Add;
            runtime.SetBusy(true);
            runtime.SetBusy(true);
            await runtime.TickAsync();
            Assert.Equal(0, hooks.Samples);
            runtime.SetBusy(false);
            await runtime.TickAsync();
            Assert.Equal(1, hooks.Samples);
            Assert.Equal(new[] { true, true, false }, changes);
            await runtime.ShutdownAsync();
        }
    });

    [Fact]
    public Task AutomaticGlobalReclaimReentersOwnedGateAndAlwaysClearsBusy() => OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context);
        using (runtime)
        {
            engine.Settings.GlobalReclaimIntervalEnabled = true;
            engine.GlobalReclaimIntervalAnchor = DateTimeOffset.UtcNow.AddDays(-1);
            var changes = new List<bool>();
            runtime.BusyChanged += changes.Add;
            Assert.True(await runtime.RefreshSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(2, hooks.Samples);
            // Automatic reclaim with no targets only logs; it must not reach any host interaction.
            Assert.Equal(0, hooks.NoGlobalTargets);
            Assert.Equal(new[] { true, false }, changes);
            Assert.False(runtime.IsBusy);
            Assert.True(await runtime.RefreshSnapshotAsync(true));
            Assert.Equal(3, hooks.Samples);
            await runtime.ShutdownAsync();
        }
    });

    [Fact]
    public Task ManualGlobalReclaimStillAcquiresGateAndSamplesOnce() => OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context);
        using (runtime)
        {
            var changes = new List<bool>();
            runtime.BusyChanged += changes.Add;
            await engine.RunGlobalReclaimAsync(automatic: false, hooks).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, hooks.Samples);
            Assert.Equal(1, hooks.NoGlobalTargets);
            Assert.Equal(new[] { true, false }, changes);
            Assert.False(runtime.IsBusy);
            Assert.True(await runtime.RefreshSnapshotAsync());
            await runtime.ShutdownAsync();
        }
    });

    [Fact]
    public Task TimerPostsToSuppliedContextAndAllEngineCallbacksResumeOnOwner() => OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context);
        engine.Settings.AutoOptimization = true;
        using (runtime)
        {
            await runtime.StartAsync();
            Assert.Equal(2, hooks.Samples);
            hooks.NextSample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await hooks.NextSample.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.True(context.ForeignPosts > 0);
            Assert.All(hooks.CallbackThreads, id => Assert.Equal(context.OwnerThread, id));
            Assert.Equal(context.OwnerThread, Environment.CurrentManagedThreadId);
            await runtime.ShutdownAsync();
        }
    });

    [Fact]
    public Task OtherCallChainWaitsForGateAndShutdownDrainsActiveRefresh() => OnOwnerThread(async context =>
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var (engine, hooks, runtime) = Create(context, () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("Test capture was not released.");
            return Array.Empty<ProcessSnapshot>();
        });
        using (runtime)
        {
            var refresh = runtime.RefreshSnapshotAsync();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            Assert.False(await runtime.RefreshSnapshotAsync());
            var waiter = runtime.RefreshSnapshotAsync(true);
            Assert.False(waiter.IsCompleted);
            engine.ReboundRunHistory.Add(new ReboundHistoryRun(1, OptimizationRunKind.Manual,
                DateTimeOffset.Now, DateTimeOffset.Now, ReboundObservationState.Completed, []));
            var shutdown = runtime.ShutdownAsync();
            Assert.False(shutdown.IsCompleted);
            Assert.Null(engine.ReboundHistoryStore.LoadWithStatus(DateTimeOffset.UtcNow).History);
            release.Set();
            await Task.WhenAll(refresh, waiter, shutdown).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, hooks.Samples);
            Assert.NotNull(engine.ReboundHistoryStore.LoadWithStatus(DateTimeOffset.UtcNow).History);
        }
    });

    [Fact]
    public Task ShutdownThawsBeforeLiftingCapsAndWritesBeforeCalibrationFlush() => OnOwnerThread(async context =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-runtime-exit-" + Guid.NewGuid().ToString("N"));
        var calls = new List<string>();
        var suspender = new ExitSuspender(calls);
        var limiter = new ExitLimiter(calls);
        var freezes = new ProcessFreezeController(suspender, selfProcessId: 999);
        var caps = new BackgroundMemoryCapController(limiter);
        var engine = new EngineHost("test", directory, () => [], freezes, caps);
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.Settings.RuntimeProgressPersistenceEnabled = true;
        var hooks = new Hooks();
        using var runtime = new EngineRuntime(engine, context);
        engine.ObservationAdvanced += phase =>
        {
            switch (phase)
            {
                case "rules": hooks.AfterRuleStatesObserved(); break;
                case "rebound": hooks.AfterReboundHistoryObserved(); break;
                case "learning": hooks.AfterBenefitLearningObserved(); break;
                case "retry": hooks.AfterLongTermRetryPermissionsUpdated(engine.CurrentMemory); break;
            }
        };
        hooks.Runtime = runtime;
        var process = new ProcessSnapshot(42, "app", @"C:\Apps\App\app.exe", null,
            300 * 1024 * 1024, 0, 0, false, false, true, 90, 133_000_000_000_000_042);
        var family = new ProcessFamilySnapshot("app", "App", @"C:\Apps\App", new[] { process });
        Assert.True(freezes.Freeze(family, false, new HashSet<int>(), DateTimeOffset.UtcNow).Succeeded);
        var candidate = new MemoryCapCandidate("app|component:main", "App", process, 100 * 1024 * 1024);
        caps.Update(new[] { process }, new[] { candidate }, true, DateTimeOffset.UtcNow);
        caps.Update(new[] { process }, new[] { candidate }, true, DateTimeOffset.UtcNow.AddMinutes(3));
        Assert.Single(caps.CappedProcesses);
        engine.PersistFrozenProcesses();
        engine.PersistMemoryCaps();
        engine.ReboundRunHistory.Add(new ReboundHistoryRun(1, OptimizationRunKind.Manual,
            DateTimeOffset.Now, DateTimeOffset.Now, ReboundObservationState.Completed, []));
        engine.CurrentMemory = new MemorySnapshot(1024, 1024, 0);
        engine.HealthAccumulator.Observe(DateTimeOffset.Now, engine.CurrentMemory, []);
        // CompleteShutdown waits this queued write; the write verifies the preceding persistence.
        var persisted = false;
        engine.CalibrationWriteQueue = Task.Run(async () =>
        {
            while (engine.HealthAccumulator.Snapshot() is not null) await Task.Delay(1);
            persisted = engine.RuntimeProgressStore.LoadWithStatus(DateTimeOffset.UtcNow).Progress is not null &&
                engine.ReboundHistoryStore.LoadWithStatus(DateTimeOffset.UtcNow).History is not null &&
                !File.Exists(Path.Combine(directory, "frozen-processes.json")) &&
                !File.Exists(Path.Combine(directory, "memory-caps.json"));
        });

        await runtime.ShutdownAsync();

        Assert.Equal(new[] { "thaw", "lift" }, calls);
        Assert.True(engine.CalibrationWriteQueue.IsCompletedSuccessfully);
        Assert.True(persisted);
        Assert.Empty(freezes.FrozenApplications);
        Assert.Empty(caps.CappedProcesses);
        Assert.NotEmpty(engine.LoadHealthHours(DateTimeOffset.Now, null));
    });

    private sealed class ExitSuspender(List<string> calls) : IProcessSuspender
    {
        public bool TrySuspend(int pid, long started) => true;
        public bool TryTrim(int pid, long started) => true;
        public bool TryResume(int pid, long started) { calls.Add("thaw"); return true; }
    }

    private sealed class ExitLimiter(List<string> calls) : IWorkingSetLimiter
    {
        public bool TryApply(int pid, long started, long bytes) => true;
        public bool TryLift(int pid, long started, long bytes) { calls.Add("lift"); return true; }
    }

    private static (EngineHost, Hooks, EngineRuntime) Create(OwnerContext context,
        Func<IReadOnlyList<ProcessSnapshot>>? capture = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-runtime-" + Guid.NewGuid().ToString("N"));
        var engine = new EngineHost("test", directory, capture ?? (() => Array.Empty<ProcessSnapshot>()));
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.Settings.IntelligentCandidateSelection = false;
        engine.Settings.RuntimeProgressPersistenceEnabled = false;
        engine.Settings.AutoOptimization = false;
        engine.Settings.ScheduledOptimizationEnabled = false;
        engine.Settings.GlobalReclaimIntervalEnabled = false;
        engine.Settings.GlobalReclaimStartupDelayEnabled = false;
        engine.Settings.LongIdleOptimizationEnabled = false;
        var hooks = new Hooks();
        var runtime = new EngineRuntime(engine, context) { IsVisible = true };
        engine.ObservationAdvanced += phase =>
        {
            switch (phase)
            {
                case "rules": hooks.AfterRuleStatesObserved(); break;
                case "rebound": hooks.AfterReboundHistoryObserved(); break;
                case "learning": hooks.AfterBenefitLearningObserved(); break;
                case "retry": hooks.AfterLongTermRetryPermissionsUpdated(engine.CurrentMemory); break;
            }
        };
        hooks.Runtime = runtime;
        return (engine, hooks, runtime);
    }

    private static void AssertOrdered(string code, params string[] markers)
    {
        var previous = -1;
        foreach (var marker in markers)
        {
            var index = code.IndexOf(marker, previous + 1, StringComparison.Ordinal);
            Assert.True(index > previous, marker);
            previous = index;
        }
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

    private sealed class Hooks : IEngineObservationHooks, IEngineScheduleHooks, IEngineRunHooks
    {
        public EngineRuntime Runtime { get; set; } = null!;
        public int Samples;
        public int NoGlobalTargets;
        public List<int> CallbackThreads { get; } = new();
        public TaskCompletionSource? NextSample;
        public bool IsBusy => Runtime.IsBusy;
        public void SetBusy(bool busy) => Runtime.SetBusy(busy);
        public IEngineObservationHooks ObservationHooks => throw new InvalidOperationException("Runtime owns observation context.");
        public IEngineRunHooks CreateRunHooks() => this;
        public TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Runtime owns clock.");
        public DateTimeOffset ApplicationRuleMuseRamStartedAt() => throw new InvalidOperationException("Runtime owns clock.");
        public Task<bool> RefreshSnapshotAsync() => Runtime.RefreshSnapshotAsync(true);
        public void AfterRuleStatesObserved() { Samples++; CallbackThreads.Add(Environment.CurrentManagedThreadId); }
        public void AfterReboundHistoryObserved() => CallbackThreads.Add(Environment.CurrentManagedThreadId);
        public void AfterBenefitLearningObserved() => CallbackThreads.Add(Environment.CurrentManagedThreadId);
        public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory)
        {
            CallbackThreads.Add(Environment.CurrentManagedThreadId);
            NextSample?.TrySetResult();
        }
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException("Learning disabled.");
        public long LongIdleEpisodeId => 0;
        public string CurrentBuildId => "test";
        public string? TargetDisplayName => null;
        public UiYield YieldForRender() => default;
        public ProcessFamilySnapshot[] ResolveTargetFamilies() => [];
        public bool ConfirmForegroundOptimization(string? targetDisplayName) => false;
        public void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targets, string? name) { }
        public void ShowGlobalReclaimNoTargets() => NoGlobalTargets++;
        public string? SummarizeSkipReasons(IReadOnlyList<string> reasons) => null;
        public string Text(string key, params object?[] args) => key;
        public string FormatApplicationRulePlanReason(int count) => "test";
        public void RecordLongIdleOptimization(long episodeId, int succeeded) { }
        public void ReportStatus(string key, params object?[] args) { }
        public void ReportPlan(OptimizationPlan plan) { }
        public void ReportResultFallback(string key) { }
        public void ReportMetric(string metric, long? bytes) { }
        public void ReportResult(EngineHost.OptimizationResultDisplay result) { }
        public void AddHistory(string key, params object?[] args) { }
        public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args) { }
        public void AddOptimizationResultHistory(string key, long reduction, long net) { }
        public void UpdateApplicationReboundSummary() { }
        public void UpdateMetrics(MemorySnapshot memory) { }
        public void UpdateMonitoringInterval() => Runtime.UpdateMonitoringInterval();
    }
}
