using MuseRAM.Core;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

[CollectionDefinition("Engine allocation", DisableParallelization = true)]
public sealed class EngineAllocationCollection;

[Collection("Engine allocation")]
public sealed class EngineAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public void DiagnosticLineHasStableInvariantFormatAndWaitsSixtySeconds()
    {
        var counter = new EngineAllocationCounter();
        counter.Start();
        counter.Add(true, 4096);
        counter.Add(false, 2048);
        Assert.False(counter.TryReport(out _, TimeSpan.FromSeconds(59)));
        Assert.True(counter.TryReport(out var line, TimeSpan.FromSeconds(60)));
        Assert.Matches(@"^Engine allocation: interval 60 s, observations 1, allocated \d+ KB, observe 4 KB, due work 2 KB, other \d+ KB, gen0/1/2 \+\d+/\+\d+/\+\d+, heap \d+ KB, committed \d+ KB, loh \d+ KB, poh \d+ KB, jit methods \d+, top: none\.$", line);
        counter.Reset();
        Assert.False(counter.TryReport(out _, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task DisabledDiagnosticsDoesNotStartAllocationCounterOrWriteLog()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MuseRAM-disabled-allocation-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory, () => []);
        host.ReadHealthCompositionForTest = () => null;
        var hooks = new Hooks();
        var observation = await host.ObserveAsync(hooks);
        await host.RunDueWorkAsync(observation.ApplicationRules, hooks);
        var counter = (EngineAllocationCounter)typeof(EngineHost).GetField("_allocationCounter",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(host)!;
        Assert.False(counter.TryReport(out _, TimeSpan.FromSeconds(60)));
        Assert.False(File.Exists(Path.Combine(directory, "diagnostic.log")));
    }

    [Theory]
    [InlineData("default")]
    [InlineData("low-pressure")]
    [InlineData("cooldown")]
    [InlineData("diagnostics-off")]
    public async Task SixHundredProcessesAllocationBudget(string scenario)
    {
        var backgroundFeatures = scenario != "default";
        var directory = Path.Combine(Path.GetTempPath(), "MuseRAM-allocation-" + Guid.NewGuid().ToString("N"));
        var processes = CreateProcesses();
        var host = new EngineHost("allocation-test", directory, () => processes);
        host.ReadHealthCompositionForTest = () => null;
        host.Settings.DiagnosticDataCollectionEnabled = scenario is "low-pressure" or "cooldown";
        host.Settings.AutoOptimization = backgroundFeatures;
        host.Settings.IntelligentCandidateSelection = backgroundFeatures;
        host.Settings.RuntimeProgressPersistenceEnabled = backgroundFeatures;
        host.Settings.ApplicationOptimizationRules = Enumerable.Range(0, 6).Select(i => new ApplicationOptimizationRule
        {
            Id = "rule-" + i,
            DelayTriggerEnabled = true,
            DelayAnchor = ApplicationOptimizationDelayAnchor.MuseRamStartup,
            DelayMinutes = 1440,
            Targets = [new() { Path = processes[i * 3].ExecutablePath!, TargetType = ApplicationOptimizationTargetType.ApplicationFamily }]
        }).ToList();
        var hooks = new Hooks(host);
        var phases = new Dictionary<string, long>();
        var previous = 0L;
        host.AllocationPhaseCompleted = phase =>
        {
            var current = GC.GetTotalAllocatedBytes(precise: true);
            phases[phase] = phases.GetValueOrDefault(phase) + current - previous;
            previous = GC.GetTotalAllocatedBytes(precise: true);
        };
        for (var i = 0; i < 5; i++)
        {
            var observation = await host.ObserveAsync(hooks);
            // Exercise automatic planning without ever executing native optimization.
            host.CurrentMemory = scenario == "cooldown"
                ? new MemorySnapshot(16UL << 30, 512UL << 20, 97)
                : new MemorySnapshot(16UL << 30, 15UL << 30, 6);
            if (scenario == "cooldown") host.AutomaticOptimizationSafetyAnchor = DateTimeOffset.Now;
            await host.RunDueWorkAsync(observation.ApplicationRules, hooks);
        }
        phases.Clear();
        long observeBytes = 0, dueBytes = 0;
        var progressSaves = 0;
        for (var i = 0; i < 20; i++)
        {
            previous = GC.GetTotalAllocatedBytes(precise: true);
            var started = previous;
            // Virtual passage of the normal 3-second monitoring interval; preserve the 30s save throttle.
            if (host.LastRuntimeProgressSaveAt is { } saved) host.LastRuntimeProgressSaveAt = saved.AddSeconds(-3);
            var observation = await host.ObserveAsync(hooks);
            observeBytes += GC.GetTotalAllocatedBytes(precise: true) - started;
            host.CurrentMemory = scenario == "cooldown"
                ? new MemorySnapshot(16UL << 30, 512UL << 20, 97)
                : new MemorySnapshot(16UL << 30, 15UL << 30, 6);
            if (scenario == "cooldown") host.AutomaticOptimizationSafetyAnchor = DateTimeOffset.Now;
            previous = GC.GetTotalAllocatedBytes(precise: true);
            started = previous;
            var lastSave = host.LastRuntimeProgressSaveAt;
            await host.RunDueWorkAsync(observation.ApplicationRules, hooks);
            if (host.LastRuntimeProgressSaveAt != lastSave) progressSaves++;
            dueBytes += GC.GetTotalAllocatedBytes(precise: true) - started;
        }
        var now = DateTimeOffset.Now;
        var protection = host.CurrentProtectionRules();
        var settings = host.ResolvePreviewSettings();
        host.CreatePreviewPlan(now, protection, settings);
        var previewStart = GC.GetTotalAllocatedBytes(precise: true);
        for (var i = 0; i < 20; i++) host.CreatePreviewPlan(now, protection, settings);
        var previewBytes = (GC.GetTotalAllocatedBytes(precise: true) - previewStart) / 20;
        var lines = new List<string>
        {
            $"Observe: {observeBytes / 20d / 1024:F3} KB; Due: {dueBytes / 20d / 1024:F3} KB; Total: {(observeBytes + dueBytes) / 20d / 1024:F3} KB",
            $"Preview (separate, not added to total): {previewBytes / 1024d:F3} KB"
        };
        lines.Add($"Runtime progress saves per 20 observations: {progressSaves}");
        Assert.Equal(backgroundFeatures ? 2 : 0, progressSaves);
        lines.AddRange(phases.OrderByDescending(p => p.Value).Select(p => $"{p.Key}: {p.Value / 20d / 1024:F3} KB"));
        foreach (var line in lines) output.WriteLine(line);
        var evidence = Environment.GetEnvironmentVariable("MUSERAM_ALLOCATION_REPORT");
        if (!string.IsNullOrEmpty(evidence)) File.WriteAllLines(evidence + "." + scenario, lines);
        var budget = backgroundFeatures ? 740L * 1024 : 500L * 1024;
        Assert.True((observeBytes + dueBytes) / 20 < budget, string.Join("\n", lines));
    }

    internal static ProcessSnapshot[] CreateProcesses() => Enumerable.Range(0, 600).Select(i =>
    {
        var family = i / 3;
        var child = i % 3;
        var name = child == 0 ? $"Product{family:D3}Desktop" : child == 1 ? "renderer" : "worker";
        return new ProcessSnapshot(100000 + i, name,
            $@"C:\Program Files\Vendor{family:D3}\Product{family:D3} Desktop Application\{name}.exe",
            child == 0 ? null : 100000 + family * 3,
            (60L + i % 150) * 1024 * 1024, i % 17 == 0 ? 2.5 : 0.05,
            i % 23 == 0 ? 500000 : 1024, i == 0, child == 0 && family % 5 == 0,
            true, 95, 133_000_000_000_000_000 + i,
            child == 0 ? $"Product {family:D3} - workspace document - desktop application" : null)
        { PrivateBytes = 180L * 1024 * 1024, PrivateWorkingSetBytes = 50L * 1024 * 1024 };
    }).ToArray();

    internal sealed class Hooks(EngineHost? host = null) : IEngineObservationHooks, IEngineScheduleHooks
    {
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => host?.TryUpdateSettings(mutate).Succeeded ?? false;
        public TimeSpan CurrentSessionUptime() => TimeSpan.FromMinutes(1);
        public bool IsBusy => false;
        public IEngineObservationHooks ObservationHooks => this;
        public IEngineRunHooks CreateRunHooks() => new PlanningHooks();
        public DateTimeOffset ApplicationRuleMuseRamStartedAt() => DateTimeOffset.UtcNow;
    }

    internal class PlanningHooks : IEngineRunHooks
    {
        public readonly List<string> Calls = new();
        public OptimizationPlan? Plan;
        public void BeginRun(string runId) => Calls.Add("begin");
        public void EndRun() => Calls.Add("end");
        public bool IsBusy => false;
        public long LongIdleEpisodeId => 0;
        public string CurrentBuildId => "allocation";
        public string? TargetDisplayName => null;
        public void SetBusy(bool busy) { }
        public Task<bool> RefreshSnapshotAsync() => throw new InvalidOperationException("Unexpected native execution.");
        public ProcessFamilySnapshot[] ResolveTargetFamilies() => [];
        public bool ConfirmForegroundOptimization(string? name) => false;
        public void ReportStatus(string key, params object?[] args) { }
        public virtual void ReportPlan(OptimizationPlan plan) { Assert.False(plan.ShouldRun); Plan = plan; Calls.Add("plan"); }
        public void ReportResultFallback(string key) => Calls.Add("fallback:" + key);
        public void ReportMetric(string metric, long? bytes) { }
        public void ReportResult(EngineHost.OptimizationResultDisplay result) { }
        public void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targets, string? name) { }
        public void ShowGlobalReclaimNoTargets() => throw new InvalidOperationException("Unexpected reclaim.");
        public string? SummarizeSkipReasons(IReadOnlyList<string> reasons) => null;
        public void RecordLongIdleOptimization(long episode, int succeeded) { }
        public void AddHistory(string key, params object?[] args) { }
        public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args) { }
        public void AddOptimizationResultHistory(string key, long reduction, long available) { }
        public void UpdateApplicationReboundSummary() { }
        public void UpdateMetrics(MemorySnapshot memory) { }
        public void UpdateMonitoringInterval() => Calls.Add("interval");
    }
}
