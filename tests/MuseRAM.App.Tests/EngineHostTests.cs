using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class EngineHostTests
{
    [Fact]
    public void SettingsCommitPublishesPersistedSettingsAndEnablesWrites()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-settings-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory);
        var previous = host.Settings;
        var requested = !previous.AutoOptimization;
        host.SettingsWriteAvailable = false;
        var path = Path.Combine(directory, "settings.json");

        try
        {
            var result = host.TryUpdateSettings(settings => settings.AutoOptimization = requested);

            Assert.True(result.Succeeded);
            Assert.Null(result.Error);
            Assert.True(host.SettingsWriteAvailable);
            Assert.Same(result.Settings, host.Settings);
            Assert.NotSame(previous, host.Settings);
            Assert.Equal(requested, host.Settings.AutoOptimization);
            Assert.Equal(!requested, previous.AutoOptimization);
            Assert.Equal(requested, new LocalSettingsStore(path).LoadWithStatus().Settings.AutoOptimization);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public void SettingsWriteFailureDisablesWritesAndKeepsPreviousSettings()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-settings-failure-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory);
        var previous = host.Settings;
        var original = previous.AutoOptimization;
        host.SettingsWriteAvailable = true;
        // Create the collision after loading, so Save actually reaches the failing disk operation.
        var path = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(path);

        try
        {
            var result = host.TryUpdateSettings(settings => settings.AutoOptimization = !original);

            Assert.False(result.Succeeded);
            Assert.NotNull(result.Error);
            Assert.False(host.SettingsWriteAvailable);
            Assert.Same(previous, result.Settings);
            Assert.Same(previous, host.Settings);
            Assert.Equal(original, host.Settings.AutoOptimization);
            Assert.True(Directory.Exists(path));
        }
        finally
        {
            var temporaryPath = path + ".tmp";
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            Directory.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void HostLivesInEngineWithoutUiFrameworkReferences()
    {
        var assembly = typeof(EngineHost).Assembly;
        Assert.Equal("MuseRAM.Engine", assembly.GetName().Name);
        var forbidden = new[] { "PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms", "System.Xaml" };
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => forbidden.Contains(reference.Name));
    }

    [Fact]
    public async Task ObservationCallsHooksInOrderWithoutWritingUserData()
    {
        // No native window enumeration: that operation is unavailable in some test sandboxes.
        // The real memory reader and the entire observation pipeline still run.
        var directory = Path.Combine(Path.GetTempPath(), "museram-observation-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory, () => Array.Empty<ProcessSnapshot>());
        host.Settings.IntelligentCandidateSelection = false;
        host.Settings.DiagnosticDataCollectionEnabled = false;
        var hooks = new RecordingHooks(host);

        var outcome = await host.ObserveAsync(hooks);

        Assert.True(outcome.MemorySnapshotAvailable);
        Assert.Empty(outcome.ApplicationRules);
        Assert.Equal(new[] { "rules", "rebound", "learning", "retry" }, hooks.Calls);
        Assert.Empty(host.Families);
        Assert.True(host.CurrentMemory.TotalPhysicalBytes > 0);
        Assert.False(Directory.Exists(directory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptimizationWithoutWorkPreservesHookOrderAndDoesNotTrim(bool manual)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-optimization-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory, () => Array.Empty<ProcessSnapshot>());
        host.Settings.IntelligentCandidateSelection = false;
        host.Settings.DiagnosticDataCollectionEnabled = false;
        // Give automatic planning a deterministic low-pressure memory snapshot.
        var total = 64UL * 1024 * 1024 * 1024;
        host.CurrentMemory = new MemorySnapshot(total, total, 0);
        var trimCalls = 0;
        host.TrimProcessOverride = (_, _, _, _) =>
        {
            trimCalls++;
            throw new InvalidOperationException("A plan without work must not call the trimmer.");
        };
        var hooks = new RecordingRunHooks(host);
        // The render yield is now supplied by the host rather than the run hooks; record it in the same call list.
        host.YieldForRender = () => { hooks.Calls.Add("yield"); return default; };

        await host.RunOptimizationAsync(
            manual, scheduled: false, snapshotAlreadyRefreshed: false, hasExplicitTarget: false,
            longIdle: false, protectedTarget: null, applicationRule: null, hooks: hooks);

        Assert.Equal(manual
            ? new[] { "busy:True", "status:OptimizationPreparing", "yield", "refresh", "targets",
                "plan:NoCandidates", "result:NoAction", "history:PlanNoCandidates", "no-candidates",
                "busy:False", "interval" }
            : new[] { "refresh", "targets", "plan:LowMemoryPressure", "result:NoAction", "interval" }, hooks.Calls);
        Assert.Equal(0, trimCalls);
        Assert.False(hooks.IsBusy);
        Assert.False(Directory.Exists(directory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduleWithoutWorkDoesNotStartOptimizationOrTrim(bool busy)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-schedule-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory, () => Array.Empty<ProcessSnapshot>());
        host.Settings.DiagnosticDataCollectionEnabled = false;
        host.Settings.RuntimeProgressPersistenceEnabled = false;
        host.Settings.AutoOptimization = busy;
        host.Settings.ScheduledOptimizationEnabled = busy;
        host.Settings.GlobalReclaimIntervalEnabled = busy;
        host.Settings.GlobalReclaimStartupDelayEnabled = busy;
        host.Settings.LongIdleOptimizationEnabled = busy;
        host.ScheduledOptimizationAnchor = DateTimeOffset.UtcNow.AddDays(-1);
        host.GlobalReclaimIntervalAnchor = DateTimeOffset.UtcNow.AddDays(-1);
        var trimCalls = 0;
        host.TrimProcessOverride = (_, _, _, _) =>
        {
            trimCalls++;
            throw new InvalidOperationException("Scheduling without work must not trim.");
        };
        var hooks = new RecordingScheduleHooks(host, busy);

        await host.RunDueWorkAsync(Array.Empty<ApplicationOptimizationRule>(), hooks);

        Assert.Equal(0, hooks.RunHooksCreated);
        Assert.Equal(0, trimCalls);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task GlobalReclaimWithoutTargetsPreservesHookOrderAndDoesNotTrim()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-global-reclaim-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory, () => Array.Empty<ProcessSnapshot>());
        host.Settings.IntelligentCandidateSelection = false;
        host.Settings.DiagnosticDataCollectionEnabled = false;
        var trimCalls = 0;
        host.TrimProcessOverride = (_, _, _, _) =>
        {
            trimCalls++;
            throw new InvalidOperationException("Reclaim without targets must not trim.");
        };
        var hooks = new RecordingRunHooks(host);

        await host.RunGlobalReclaimAsync(automatic: false, hooks);

        Assert.Equal(new[] { "busy:True", "refresh", "global-no-targets", "busy:False", "interval" }, hooks.Calls);
        Assert.Equal(0, trimCalls);
        Assert.False(hooks.IsBusy);
        Assert.False(Directory.Exists(directory));
    }

    private sealed class RecordingScheduleHooks(EngineHost host, bool busy) : IEngineScheduleHooks
    {
        public bool IsBusy => busy;
        public IEngineObservationHooks ObservationHooks { get; } = new RecordingHooks(host);
        public int RunHooksCreated { get; private set; }
        public IEngineRunHooks CreateRunHooks()
        {
            RunHooksCreated++;
            throw new InvalidOperationException("No optimization or reclaim should be started.");
        }
        public DateTimeOffset ApplicationRuleMuseRamStartedAt() => throw new InvalidOperationException("No rules.");
    }

    private sealed class RecordingRunHooks(EngineHost host) : IEngineRunHooks
    {
        public List<string> Calls { get; } = new();
        public bool IsBusy { get; private set; }
        public long LongIdleEpisodeId => throw new InvalidOperationException("Not a long-idle run.");
        public string CurrentBuildId => throw new InvalidOperationException("Telemetry is disabled.");
        public string? TargetDisplayName => null;
        public void SetBusy(bool busy) { IsBusy = busy; Calls.Add($"busy:{busy}"); }
        public UiYield YieldForRender() { Calls.Add("yield"); return default; }
        public async Task<bool> RefreshSnapshotAsync()
        {
            Calls.Add("refresh");
            // Exercise the fake capture through the real observation pipeline, then restore the
            // deterministic memory input so this test does not depend on machine pressure.
            var memory = host.CurrentMemory;
            var outcome = await host.ObserveAsync(new RecordingHooks(host));
            host.CurrentMemory = memory;
            return outcome.MemorySnapshotAvailable;
        }
        public ProcessFamilySnapshot[] ResolveTargetFamilies() { Calls.Add("targets"); return []; }
        public void ReportStatus(string key, params object?[] args) => Calls.Add("status:" + key);
        public void ReportPlan(OptimizationPlan plan) => Calls.Add("plan:" + plan.Outcome);
        public void ReportResultFallback(string key) => Calls.Add("result:" + key);
        public void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targetFamilies, string? targetDisplayName)
        {
            Assert.Empty(targetFamilies);
            Assert.Null(targetDisplayName);
            Calls.Add("no-candidates");
        }
        public void ShowGlobalReclaimNoTargets() => Calls.Add("global-no-targets");
        public void AddHistory(string key, params object?[] args) => Calls.Add("history:" + key);
        public void UpdateMonitoringInterval() => Calls.Add("interval");
        public bool ConfirmForegroundOptimization(string? name) => throw new InvalidOperationException("No targets.");
        public void ReportMetric(string metric, long? bytes) => throw new InvalidOperationException("No trim.");
        public void ReportResult(EngineHost.OptimizationResultDisplay result) => throw new InvalidOperationException("No trim.");
        public string? SummarizeSkipReasons(IReadOnlyList<string> reasons) => throw new InvalidOperationException("No trim.");
        public string Text(string key, params object?[] args) => throw new InvalidOperationException("No rule.");
        public string FormatApplicationRulePlanReason(int candidateCount) => throw new InvalidOperationException("No rule.");
        public DateTimeOffset ApplicationRuleMuseRamStartedAt() => throw new InvalidOperationException("No rule.");
        public void RecordLongIdleOptimization(long episodeId, int succeeded) => throw new InvalidOperationException("No trim.");
        public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args) => throw new InvalidOperationException("No trim.");
        public void AddOptimizationResultHistory(string key, long reduction, long gain) => throw new InvalidOperationException("No trim.");
        public void UpdateApplicationReboundSummary() => throw new InvalidOperationException("No trim.");
        public void UpdateMetrics(MemorySnapshot memory) => throw new InvalidOperationException("No trim.");
    }

    private sealed class RecordingHooks(EngineHost host) : IEngineObservationHooks
    {
        public List<string> Calls { get; } = new();
        public void AfterRuleStatesObserved() => Calls.Add("rules");
        public void AfterReboundHistoryObserved() => Calls.Add("rebound");
        public void AfterBenefitLearningObserved() => Calls.Add("learning");
        public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory)
        {
            Assert.Equal(host.CurrentMemory, memory);
            Calls.Add("retry");
        }
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException("Stable sampling is disabled.");
        public TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Progress is not saved during observation.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReportThawPersistsBeforeUiCallbackAndSkipsEmptyResults(bool hasResults)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-thaw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var host = new EngineHost("test", directory);
        host.Settings.DiagnosticDataCollectionEnabled = false;
        var path = Path.Combine(directory, "frozen-processes.json");
        // A stale identity must be removed by Save(empty), before the UI gets notified.
        host.FrozenProcessStore.Save(new[] { new FrozenProcessIdentity(123, 456) });
        var callbacks = 0;
        var results = hasResults
            ? new[] { new ThawResult(new FrozenApplication("test", "Test", Array.Empty<FrozenProcessIdentity>(),
                new HashSet<string>(), DateTimeOffset.UtcNow, 0), ThawReason.User, 0) }
            : Array.Empty<ThawResult>();
        host.FreezeEvent += create =>
        {
            var notice = create().Thawed!;
            Assert.Equal(results.Select(result => result.Application.FamilyKey), notice.Results.Select(result => result.FamilyKey));
            Assert.True(notice.UserRequested);
            Assert.False(File.Exists(path));
            callbacks++;
        };

        try
        {
            host.ReportThaw(results, announce: true);

            Assert.Equal(hasResults ? 1 : 0, callbacks);
            Assert.Equal(!hasResults, File.Exists(path));
            if (!hasResults) Assert.Equal(new[] { new FrozenProcessIdentity(123, 456) }, host.FrozenProcessStore.Load());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReportMemoryCapActionsPersistsOnlyNonemptyResults(bool hasActions)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-caps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var host = new EngineHost("test", directory);
        host.Settings.DiagnosticDataCollectionEnabled = false;
        var path = Path.Combine(directory, "memory-caps.json");
        host.MemoryCapStore.Save(new[] { new PersistedMemoryCap(123, 456) });
        // Report consumes structured actions, so it needs no native or fake limiter.
        var actions = hasActions
            ? new[] { new MemoryCapAction(MemoryCapActionKind.Lifted, "test", "Test", 123, 0, 0, MemoryCapLiftReason.Exit) }
            : Array.Empty<MemoryCapAction>();

        try
        {
            host.ReportMemoryCapActions(actions);

            Assert.Equal(!hasActions, File.Exists(path));
            if (!hasActions) Assert.Equal(new[] { new PersistedMemoryCap(123, 456) }, host.MemoryCapStore.Load());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void FlushHealthWithoutLiveHourDoesNotWrite()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-health-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory);
        host.Settings.DiagnosticDataCollectionEnabled = false;
        host.AttachSubsystemHooks(new RecordingSubsystemHooks());

        host.FlushHealth();

        Assert.Null(host.HealthAccumulator.Snapshot());
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task FinishedHealthHourIsStoredBeforeWorkerCallback()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-health-worker-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory);
        host.Settings.DiagnosticDataCollectionEnabled = false;
        host.CurrentMemory = new MemorySnapshot(1024UL * 1024 * 1024, 1024UL * 1024 * 1024, 0);
        var previous = DateTimeOffset.Now.AddHours(-1);
        host.HealthAccumulator.Observe(previous, host.CurrentMemory, Array.Empty<ProcessFamilySnapshot>());
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.AttachSubsystemHooks(new RecordingSubsystemHooks
        {
            HealthCalls = new List<string>(),
            Stored = () =>
            {
                try
                {
                    Assert.True(Thread.CurrentThread.IsThreadPoolThread);
                    var hours = host.LoadHealthHours(DateTimeOffset.Now, live: null);
                    Assert.Contains(hours, hour => hour.Start == HealthRecordingPolicy.HourStart(previous));
                    completed.SetResult();
                }
                catch (Exception exception)
                {
                    completed.SetException(exception);
                }
            }
        });

        try
        {
            host.ObserveHealth();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            var healthDirectory = Path.Combine(directory, "health");
            var path = new HealthDataStore(healthDirectory).FileFor(previous);
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(healthDirectory)) Directory.Delete(healthDirectory);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task ConstructionAndObservationBeforeSubsystemAttachmentDoNotRequireCallbacks()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-attach-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory, () => Array.Empty<ProcessSnapshot>());
        host.Settings.IntelligentCandidateSelection = false;
        host.Settings.DiagnosticDataCollectionEnabled = false;
        // Seed memory so even the first observation enters ObserveHealth.
        host.CurrentMemory = new MemorySnapshot(1024UL * 1024 * 1024, 1024UL * 1024 * 1024, 0);

        var outcome = await host.ObserveAsync(new RecordingHooks(host));

        Assert.True(outcome.MemorySnapshotAvailable);
        Assert.NotNull(host.HealthAccumulator.Snapshot());
        Assert.False(Directory.Exists(directory));
        // After attachment the same observation invokes UI reads synchronously in order.
        var calls = new List<string>();
        host.AttachSubsystemHooks(new RecordingSubsystemHooks { HealthCalls = calls });
        await host.ObserveAsync(new RecordingHooks(host));
        Assert.Equal(new[] { "keep", "composition", "visible" }, calls);
        Assert.False(Directory.Exists(directory));
    }

    private sealed class RecordingSubsystemHooks : IEngineSubsystemHooks
    {
        public Action<IReadOnlyList<ThawResult>, bool>? Thawed { get; init; }
        public Action? Stored { get; init; }
        public List<string>? HealthCalls { get; init; }
        public void AfterThaw(IReadOnlyList<ThawResult> results, bool announce) =>
            (Thawed ?? throw new InvalidOperationException("Unexpected thaw callback."))(results, announce);
        public void KeepHealthSelfReading() =>
            (HealthCalls ?? throw new InvalidOperationException("Unexpected self reading.")).Add("keep");
        public MemoryComposition? ReadComposition()
        {
            (HealthCalls ?? throw new InvalidOperationException("Unexpected composition read.")).Add("composition");
            return null;
        }
        public bool IsHealthWindowVisible
        {
            get
            {
                (HealthCalls ?? throw new InvalidOperationException("Unexpected visibility read.")).Add("visible");
                return false;
            }
        }
        public void AfterHealthStored() =>
            (Stored ?? throw new InvalidOperationException("No hour should finish."))();
    }
}
