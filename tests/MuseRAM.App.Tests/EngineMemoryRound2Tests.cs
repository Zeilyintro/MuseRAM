using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

[Collection("Engine allocation")]
public sealed class EngineMemoryRound2Tests
{
    [Fact]
    public void RankingAggregatesStagesSortsTiesAndResetsWindow()
    {
        var counter = new EngineAllocationCounter();
        counter.Start();
        foreach (var name in new[] { "z", "e", "d", "c", "b", "a" }) counter.AddPhase(name, 1024);
        counter.AddPhase("z", 2048);
        Assert.True(counter.TryReport(out var line, TimeSpan.FromSeconds(60)));
        Assert.EndsWith(", top: z 3 KB, a 1 KB, b 1 KB, c 1 KB, d 1 KB.", line);
        Assert.True(counter.TryReport(out line, TimeSpan.FromSeconds(60)));
        Assert.EndsWith(", top: none.", line);
    }

    [Fact]
    public void ActivityTrackersMatchOriginalAcrossEpisodesIdentityChangesAndSettingsChanges()
    {
        var io = new ProcessIoCalibrationTracker();
        var cpu = new ProcessCpuCalibrationTracker();
        var originalIo = new OriginalProcessIoCalibrationTracker();
        var originalCpu = new OriginalProcessCpuCalibrationTracker();
        var shadow = new ActivityThresholdShadowTracker();
        var originalShadow = new OriginalActivityThresholdShadowTracker();
        var context = new OptimizationRunContext("test", OptimizationProfile.Turbo, OptimizationTriggerKind.Automatic, "test");
        var now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        string? retained = null;
        IReadOnlyList<ActivityThresholdShadowState>? prior = null;
        for (var tick = 0; tick < 100; tick++)
        {
            var processes = EngineAllocationTests.CreateProcesses().Take(15).Where(p => tick % 9 != 0 || p.ProcessId % 2 == 0)
                .Select(p => p with
                {
                    CpuPercent = tick % 7 < 4 ? 4 : 0,
                    IoBytesPerSecond = tick % 11 < 8 ? 500000 : 0,
                    IoSampleIntervalSeconds = 3,
                    StartTimeFileTimeUtc = p.StartTimeFileTimeUtc + tick / 30,
                    HasReliableActivitySample = tick % 13 != 0
                }).ToArray();
            var families = ApplicationFamilyGrouper.Group(processes);
            var settings = OptimizationSettings.For(tick < 50 ? OptimizationProfile.Turbo : OptimizationProfile.Lite);
            var time = now.AddSeconds(tick * 3);
            var plan = new OptimizationPlanner().CreatePlan(new(16UL << 30, 1UL << 30, 95), families,
                settings with { IgnoreMemoryPressureThreshold = true }, new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), time, false);
            Assert.Equal(JsonSerializer.Serialize(originalIo.Observe(context, time, plan, settings, families)),
                JsonSerializer.Serialize(io.Observe(context, time, () => plan, settings, families)));
            Assert.Equal(JsonSerializer.Serialize(originalCpu.Observe(context, time, plan, settings, families)),
                JsonSerializer.Serialize(cpu.Observe(context, time, () => plan, settings, families)));
            if (prior is not null) Assert.Equal(retained, JsonSerializer.Serialize(prior));
            prior = shadow.Observe(families, time, settings);
            retained = JsonSerializer.Serialize(prior);
            Assert.Equal(JsonSerializer.Serialize(originalShadow.Observe(families, time, settings)), retained);
        }
    }

    [Fact]
    public void BelowThresholdSamplesAndProcessEndedEventsDoNotRequirePlanning()
    {
        var io = new ProcessIoCalibrationTracker();
        var cpu = new ProcessCpuCalibrationTracker();
        var context = new OptimizationRunContext("test", OptimizationProfile.Turbo, OptimizationTriggerKind.Automatic, "test");
        var families = ApplicationFamilyGrouper.Group(EngineAllocationTests.CreateProcesses()
            .Select(p => p with { CpuPercent = 0, IoBytesPerSecond = 0 }).ToArray());
        OptimizationPlan Unexpected() => throw new Exception("No metric requires a plan.");
        var settings = OptimizationSettings.For(OptimizationProfile.Turbo);
        Assert.Empty(io.Observe(context, DateTimeOffset.Now, Unexpected, settings, families));
        Assert.Empty(cpu.Observe(context, DateTimeOffset.Now, Unexpected, settings, families));
        var active = ApplicationFamilyGrouper.Group(EngineAllocationTests.CreateProcesses().Take(1)
            .Select(p => p with { CpuPercent = 100, IoBytesPerSecond = 100000000 }).ToArray());
        var plan = new OptimizationPlan(false, "none", [], OptimizationPlanOutcome.NoCandidates);
        var originalIo = new OriginalProcessIoCalibrationTracker();
        var originalCpu = new OriginalProcessCpuCalibrationTracker();
        var time = DateTimeOffset.Now;
        io.Observe(context, time, () => plan, settings, active);
        cpu.Observe(context, time, () => plan, settings, active);
        originalIo.Observe(context, time, plan, settings, active);
        originalCpu.Observe(context, time, plan, settings, active);
        Assert.Equal(JsonSerializer.Serialize(originalIo.Observe(context, time.AddSeconds(3), plan, settings, [])),
            JsonSerializer.Serialize(io.Observe(context, time.AddSeconds(3), Unexpected, settings, [])));
        Assert.Equal(JsonSerializer.Serialize(originalCpu.Observe(context, time.AddSeconds(3), plan, settings, [])),
            JsonSerializer.Serialize(cpu.Observe(context, time.AddSeconds(3), Unexpected, settings, [])));
    }

    [Theory]
    [InlineData(OptimizationPlanOutcome.LowMemoryPressure, OptimizationTriggerKind.Automatic)]
    [InlineData(OptimizationPlanOutcome.NoCandidates, OptimizationTriggerKind.Automatic)]
    [InlineData(OptimizationPlanOutcome.NoCandidates, OptimizationTriggerKind.LongIdle)]
    [InlineData(OptimizationPlanOutcome.NoCandidates, OptimizationTriggerKind.Manual)]
    public async Task CalibrationThrottleMatchesOriginalRecordsAndState(OptimizationPlanOutcome outcome, OptimizationTriggerKind trigger)
    {
        var first = Host();
        var second = Host();
        var context = new OptimizationRunContext("builtin:Turbo", OptimizationProfile.Turbo, trigger, "test");
        var settings = OptimizationSettings.For(OptimizationProfile.Turbo);
        var plan = new OptimizationPlan(false, "none", [], outcome)
        {
            CandidateEvaluations = outcome == OptimizationPlanOutcome.LowMemoryPressure ? [] :
            [new("family", "family", false, 1, 0, [CandidateExclusionReason.CurrentCpuActivity, CandidateExclusionReason.Protected])]
        };
        var memory = new MemorySnapshot(16UL << 30, 15UL << 30, 6);
        for (var step = 0; step < 4; step++)
        {
            // First record, duplicate, expired throttle, changed signature.
            if (step == 2)
            {
                foreach (var host in new[] { first.Host, second.Host })
                    host.LastCandidateCalibrations[trigger] = (DateTimeOffset.UtcNow.AddMinutes(-6), host.LastCandidateCalibrations[trigger].Signature);
            }
            if (step == 3) settings = settings with { MaxApplications = settings.MaxApplications + 1 };
            OriginalCandidateCalibration.RecordCandidateCalibration(first.Host, new EngineAllocationTests.PlanningHooks(), plan, settings, context, memory);
            typeof(EngineHost).GetMethod("RecordCandidateCalibration", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(second.Host, [new EngineAllocationTests.PlanningHooks(), plan, settings, context, memory]);
            await first.Host.CalibrationWriteQueue;
            await second.Host.CalibrationWriteQueue;
            Assert.Equal(first.Host.LastCandidateCalibrations[trigger].Signature, second.Host.LastCandidateCalibrations[trigger].Signature);
            Assert.Equal(ReadRecords(first.Directory), ReadRecords(second.Directory));
            Assert.Equal(first.Host.ActivityHistory, second.Host.ActivityHistory);
            Assert.Equal(first.Host.ApplicationBackoffTracker.LearningRevision, second.Host.ApplicationBackoffTracker.LearningRevision);
        }
    }

    [Fact]
    public async Task LowPressureRunPreservesPlanCallbacksStateAndProgressThrottle()
    {
        var (host, directory) = Host();
        host.Settings.DiagnosticDataCollectionEnabled = false;
        host.Settings.AutoOptimization = true;
        host.Settings.IntelligentCandidateSelection = true;
        host.Settings.RuntimeProgressPersistenceEnabled = true;
        host.CurrentMemory = new(16UL << 30, 15UL << 30, 6);
        var expected = host.Planner.CreatePlan(host.CurrentMemory, host.Families,
            host.Settings.ResolveOptimizationSettings(false), host.CurrentProtectionRules(), host.LastTrimTimes, DateTimeOffset.Now, false);
        var hooks = new EngineAllocationTests.PlanningHooks();
        var events = new List<MuseRAM.Engine.Protocol.EngineSnapshotReason>();
        host.CoreSnapshotChanged += events.Add;
        await host.RunOptimizationAsync(false, false, true, false, false, null, null, hooks);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(hooks.Plan));
        Assert.Equal(new[] { "begin", "plan", "fallback:NoAction", "interval", "end" }, hooks.Calls);
        Assert.Equal(new[] { MuseRAM.Engine.Protocol.EngineSnapshotReason.OptimizationCompleted }, events);
        Assert.Equal("NoAction", host.LastResultFallbackKey);
        Assert.Null(host.LastOptimizationResult);
        Assert.Null(host.AutomaticOptimizationSafetyAnchor);
        Assert.Empty(host.ActivityHistory);
        Assert.Empty(Directory.GetFiles(directory));
        var scheduleHooks = new EngineAllocationTests.Hooks();
        host.SaveRuntimeProgressIfDue(scheduleHooks);
        var savedAt = host.LastRuntimeProgressSaveAt;
        var files = Directory.GetFiles(directory).ToDictionary(p => p, File.ReadAllText);
        host.SaveRuntimeProgressIfDue(scheduleHooks);
        Assert.Equal(savedAt, host.LastRuntimeProgressSaveAt);
        Assert.Equal(files, Directory.GetFiles(directory).ToDictionary(p => p, File.ReadAllText));
    }

    [Fact]
    public void StableReviewIdentityReusePreservesGateResultsAndPersistedSettings()
    {
        var first = Host();
        var second = Host();
        var originalHooks = new EngineAllocationTests.Hooks(first.Host);
        var hooks = new EngineAllocationTests.Hooks(second.Host);
        for (var tick = 0; tick < 15; tick++)
        {
            var snapshots = Enumerable.Range(0, tick == 8 ? 2 : 5).Select(i =>
                new NaturalStableStateSnapshot("family" + i, "scope" + i, ["component" + i],
                    "launch" + (tick / 5), 100, false, true)).ToArray();
            var expected = OriginalStableReviewGate.ApplyFirstBootStableReviewGate(first.Host, originalHooks, snapshots);
            var actual = second.Host.ApplyFirstBootStableReviewGate(hooks, snapshots);
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
            Assert.Equal(JsonSerializer.Serialize(first.Host.Settings), JsonSerializer.Serialize(second.Host.Settings));
            var expectedFiles = Directory.GetFiles(first.Directory).Select(File.ReadAllText).ToArray();
            var actualFiles = Directory.GetFiles(second.Directory).Select(File.ReadAllText).ToArray();
            Assert.Equal(expectedFiles, actualFiles);
        }
    }

    [Fact]
    public async Task CooldownPreservesNoRunAndProgressSaveBehavior()
    {
        var (host, _) = Host();
        host.Settings.AutoOptimization = true;
        host.Settings.RuntimeProgressPersistenceEnabled = true;
        host.AutomaticOptimizationSafetyAnchor = DateTimeOffset.Now;
        host.CurrentMemory = new(16UL << 30, 1UL << 30, 95);
        var hooks = new EngineAllocationTests.Hooks(host);
        var anchor = host.AutomaticOptimizationSafetyAnchor;
        await host.RunDueWorkAsync([], hooks);
        Assert.Equal(anchor, host.AutomaticOptimizationSafetyAnchor);
        Assert.Null(host.LastOptimizationResult);
        Assert.Empty(host.LastCandidateCalibrations);
        Assert.Empty(host.ActivityHistory);
        Assert.NotNull(host.LastRuntimeProgressSaveAt);
    }

    [Fact]
    public async Task HostMeasuresIndependentPhasesAndDisabledDiagnosticsClearRanking()
    {
        var (host, _) = Host();
        host.ReadHealthCompositionForTest = () => null;
        var phases = new List<string>();
        host.AllocationPhaseCompleted = phases.Add;
        var hooks = new EngineAllocationTests.Hooks();
        await host.ObserveAsync(hooks);
        await host.RunDueWorkAsync([], hooks);
        Assert.Contains("activity diagnostics", phases);
        Assert.Contains("optimization", phases);
        Assert.Contains("long idle", phases);
        Assert.Contains("due persistence", phases);
        var counter = (EngineAllocationCounter)typeof(EngineHost).GetField("_allocationCounter", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(host)!;
        Assert.True(counter.TryReport(out var line, TimeSpan.FromSeconds(60)));
        Assert.Contains(", top: ", line);
        Assert.DoesNotContain("top: none", line);
        host.Settings.DiagnosticDataCollectionEnabled = false;
        await host.RunDueWorkAsync([], hooks);
        Assert.False(counter.TryReport(out _, TimeSpan.FromSeconds(60)));
    }

    private static (EngineHost Host, string Directory) Host()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MuseRAM-round2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var host = new EngineHost("test", directory, () => []);
        host.Settings.DiagnosticDataCollectionEnabled = true;
        host.Families = ApplicationFamilyGrouper.Group(EngineAllocationTests.CreateProcesses().Take(6).ToArray());
        return (host, directory);
    }

    private static string[] ReadRecords(string directory) => File.ReadAllLines(Path.Combine(directory, "calibration.jsonl"))
        .Select(line =>
        {
            var node = JsonNode.Parse(line)!;
            NormalizeTimes(node);
            return node.ToJsonString();
        }).ToArray();

    private static void NormalizeTimes(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(pair => pair.Key).ToArray())
            {
                if (key == "SessionId") obj[key] = "session";
                else if (key.Contains("RecordedAt", StringComparison.OrdinalIgnoreCase) || key.Contains("WrittenAt", StringComparison.OrdinalIgnoreCase)) obj[key] = "time";
                else if (obj[key] is { } child) NormalizeTimes(child);
            }
        }
        else if (node is JsonArray array) foreach (var child in array) if (child is not null) NormalizeTimes(child);
    }
}
