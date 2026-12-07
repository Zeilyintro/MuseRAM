using System.Text.Json;
using MuseRAM.Core;

namespace MuseRAM.Core.Tests;

public sealed class ObservationAllocationEquivalenceTests
{
    [Fact]
    public void GroupingAndTrackersMatchOriginalAcrossExitReusePathAndFamilyChanges()
    {
        var originalIdle = new OriginalCandidateIdleTracker();
        var idle = new CandidateIdleTracker();
        var originalActivity = new OriginalBackgroundActivityTracker();
        var activity = new BackgroundActivityTracker();
        var settings = OptimizationSettings.For(OptimizationProfile.Turbo);
        var now = DateTimeOffset.Parse("2026-12-07T10:00:00+00:00");
        IReadOnlyList<ProcessFamilySnapshot>? retained = null;
        string? retainedJson = null;
        for (var tick = 0; tick < 30; tick++)
        {
            var processes = Enumerable.Range(0, 120).Where(i => tick % 4 != 1 || i % 7 != 0).Select(i =>
                new ProcessSnapshot(1000 + i, i % 3 == 0 ? "Example.exe" : "worker",
                    i % 11 == 0 ? null : $@"C:\Apps\Product{i / 3 + (tick > 15 ? 10 : 0)}\{(i % 3 == 0 ? "app" : @"bin\worker")}.exe",
                    i % 3 == 0 ? null : 1000 + i / 3 * 3,
                    i * 1000000L, i % 5, i * 1024, i == tick,
                    i % 7 == 0, tick % 3 != 0, 90,
                    133000000000000000 + i + (tick > 8 ? 10000 : 0),
                    HasMinimizedWindow: i % 13 == 0)).ToArray();
            var expected = OriginalApplicationFamilyGrouper.Group(processes);
            var actual = ApplicationFamilyGrouper.Group(processes);
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
            if (retained is not null) Assert.Equal(retainedJson, JsonSerializer.Serialize(retained));
            retained = actual;
            retainedJson = JsonSerializer.Serialize(actual);
            var time = now.AddSeconds(tick * 3);
            var readiness = idle.Observe(actual, settings, time);
            Assert.Equal(JsonSerializer.Serialize(originalIdle.Observe(expected, settings, time)),
                JsonSerializer.Serialize(readiness));
            Assert.Equal(JsonSerializer.Serialize(originalActivity.Observe(expected, time)),
                JsonSerializer.Serialize(activity.Observe(actual, time)));
            var protection = new ProtectionRules(new[] { processes[0].ExecutablePath! }.Where(p => p is not null));
            var requests = actual.Take(tick % 3).Select(family => new NaturalStableScopeRequest(
                family.Key, ApplicationComponentIdentity.GroupProcesses(family).Keys.ToArray(), time)).ToArray();
            Assert.Equal(JsonSerializer.Serialize(OriginalStableObservationPolicy.NaturalStableStateSnapshots(
                    expected, settings, protection, readiness, recoveryScopes: requests)),
                JsonSerializer.Serialize(StableStateSuppressionPolicy.NaturalStableStateSnapshots(
                    actual, settings, protection, readiness, recoveryScopes: requests)));
        }
    }

    [Fact]
    public void EmptyProtectionPreservesAllProcessesIncludingEmptyFamily()
    {
        var protection = new ProtectionRules(Array.Empty<string>());
        var family = new ProcessFamilySnapshot("empty", "Empty", null, []);
        // Preserve the original empty-family result as well as the fast path for populated ones.
        Assert.Null(protection.FilterUnprotectedProcesses(family, protection.CreateContext([])));
    }

    [Fact]
    public void ForegroundRhythmStillRecordedBeforeAnyTrimIsPending()
    {
        var tracker = new SustainedReleaseTracker();
        var now = DateTimeOffset.UtcNow;
        var process = new ProcessSnapshot(42, "app", @"C:\Apps\app.exe", null, 1000, 0, 0, true, true, true, 90, 1);
        var family = new ProcessFamilySnapshot("app", "App", @"C:\Apps", [process]);
        tracker.Observe([family], now);
        tracker.Begin(family, [42], 500, 500, null, now.AddSeconds(3));
        tracker.Observe([family], now.AddMinutes(16));
        Assert.Equal(1, Assert.Single(tracker.DrainCompleted()).ForegroundEntriesLast2HoursAtTrim);
    }

    [Fact]
    public void ScopeIdentityMatchesOriginalNormalizationOrderingAndDuplicates()
    {
        string[] keys = [" C:\\Apps\\Editor.EXE ", "c:\\apps\\editor.exe", "", " ", "ÉDITOR", "İ", "Z", "a"];
        var expected = "family|scope:" + string.Join(';',
            keys.Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(expected, ApplicationStableScopeIdentity.For(" Family ", keys));
    }
    [Fact]
    public void ReusedStableIdentitiesMatchOriginalAcrossScopeLaunchAndProtectionChanges()
    {
        IReadOnlyList<NaturalStableStateSnapshot>? previous = null;
        var settings = OptimizationSettings.For(OptimizationProfile.Turbo);
        var now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        for (var tick = 0; tick < 50; tick++)
        {
            var processes = Enumerable.Range(0, 12).Where(i => tick % 5 != 0 || i % 3 != 0).Select(i =>
                new ProcessSnapshot(900 + i, "app", $@"C:\Apps\Product{i / 3}\{i % 3}.exe", null,
                    tick % 7 == 0 && i % 2 == 0 ? 1 : 100L * 1024 * 1024,
                    0, 0, i == tick % 13, false, true, 90,
                    tick % 6 == 0 && i % 3 == 1 ? null : 133000000000000000 + i + tick / 8)).ToArray();
            var families = ApplicationFamilyGrouper.Group(processes);
            var protection = new ProtectionRules(tick % 4 == 0 ? new[] { processes[0].ExecutablePath! } : []);
            var readiness = processes.ToDictionary(p => p.ProcessId, p => new CandidateIdleReadiness(p.ProcessId, 5, p.ProcessId % 4 != 0));
            var retainedJson = JsonSerializer.Serialize(previous);
            var actual = StableStateSuppressionPolicy.NaturalStableStateSnapshots(families, settings, protection, readiness, null, null, previous);
            Assert.Equal(JsonSerializer.Serialize(OriginalStableObservationPolicy.NaturalStableStateSnapshots(families, settings, protection, readiness)),
                JsonSerializer.Serialize(actual));
            Assert.Equal(retainedJson, JsonSerializer.Serialize(previous));
            previous = actual;
        }
    }

    [Fact]
    public void PlannerScratchMatchesOriginalForPressureProtectionOverridesAndActivity()
    {
        var original = new OriginalOptimizationPlanner();
        var planner = new OptimizationPlanner();
        var now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        for (var tick = 0; tick < 40; tick++)
        {
            var processes = Enumerable.Range(0, 60).Select(i => new ProcessSnapshot(1000 + i, i % 3 == 0 ? "app" : "worker",
                $@"C:\Apps\P{i / 3}\{i % 3}.exe", i % 3 == 0 ? null : 1000 + i / 3 * 3,
                100L * 1024 * 1024, (i + tick) % 9 == 0 ? 4 : 0, (i + tick) % 7 == 0 ? 1000000 : 0,
                i == tick, i % 8 == 0, tick % 5 != 0, 90, 133000000000000000 + i)).ToArray();
            var families = ApplicationFamilyGrouper.Group(processes);
            var settings = OptimizationSettings.For(OptimizationProfile.Turbo) with { IntelligentCandidateSelection = true, EnhancedSafety = tick % 2 == 0 };
            var protection = new ProtectionRules(tick % 3 == 0 ? [processes[0].ExecutablePath!] : []);
            var memory = new MemorySnapshot(16UL << 30, tick % 4 == 0 ? 15UL << 30 : 1UL << 30, 90);
            var readiness = processes.ToDictionary(p => p.ProcessId, p => new CandidateIdleReadiness(p.ProcessId, 5, true) { LowActivitySince = now.AddMinutes(-5) });
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ApplicationComponentIdentity.ForProcess(families[0].Key, processes[0]) };
            var overrides = new[] { new AutomaticOptimizationThresholdOverride("target", families[1].Key, new HashSet<int> { processes[3].ProcessId }, 1) { BypassProtection = true } };
            var actual = planner.CreatePlan(memory, families, settings, protection, new Dictionary<int, DateTimeOffset>(), now,
                tick % 6 == 0, candidateIdleReadiness: readiness, automaticBackoffComponents: blocked, automaticThresholdOverrides: overrides);
            var expected = original.CreatePlan(memory, families, settings, protection, new Dictionary<int, DateTimeOffset>(), now,
                tick % 6 == 0, candidateIdleReadiness: readiness, automaticBackoffComponents: blocked, automaticThresholdOverrides: overrides);
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
        }
    }

    [Fact]
    public void EmptyCapsRetainFaultBaselinesAndMatchOriginalTransitions()
    {
        var first = new Limiter();
        var second = new Limiter();
        var original = new OriginalBackgroundMemoryCapController(first);
        var current = new BackgroundMemoryCapController(second);
        var now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        for (var tick = 0; tick < 160; tick++)
        {
            var process = new ProcessSnapshot(123, "app", @"C:\Apps\app.exe", null, 400L * 1024 * 1024,
                0, 0, tick == 130, false, true, 90, 133000000000000000 + tick / 145)
                { PageFaultCount = (uint)(tick * (tick < 115 ? 100 : 100000)) };
            var candidates = tick < 10 || tick > 135 ? Array.Empty<MemoryCapCandidate>() : new[] { new MemoryCapCandidate("component", "app", process, 50L * 1024 * 1024) };
            Assert.Equal(JsonSerializer.Serialize(original.Update([process], candidates, tick < 150, now.AddSeconds(tick * 3))),
                JsonSerializer.Serialize(current.Update([process], candidates, tick < 150, now.AddSeconds(tick * 3))));
            Assert.Equal(first.Calls, second.Calls);
            Assert.Equal(JsonSerializer.Serialize(original.CappedProcesses), JsonSerializer.Serialize(current.CappedProcesses));
        }
    }

    [Fact]
    public void FamilyAggregatesMatchLinqForEmptyMutableAndExceptionalValues()
    {
        var members = new List<ProcessSnapshot>();
        var family = new ProcessFamilySnapshot("test", "test", null, members);
        for (var tick = 0; tick < 8; tick++)
        {
            if (tick > 0) members.Add(new ProcessSnapshot(tick, "test", null, null, tick == 7 ? -1 : tick * 100,
                tick == 6 ? double.NaN : tick / 3d, tick == 5 ? double.PositiveInfinity : tick,
                tick % 2 == 0, tick % 3 == 0, tick % 4 == 0, 90, HasMinimizedWindow: tick % 5 == 0));
            Assert.Equal(members.Sum(p => Math.Max(0, p.WorkingSetBytes)), family.WorkingSetBytes);
            Assert.Equal(members.Sum(p => Math.Max(0, p.CpuPercent)), family.CpuPercent);
            Assert.Equal(members.Sum(p => Math.Max(0, p.IoBytesPerSecond)), family.IoBytesPerSecond);
            Assert.Equal(members.Any(p => p.IsForeground), family.HasForegroundProcess);
            Assert.Equal(members.Any(p => p.HasVisibleWindow), family.HasVisibleWindow);
            Assert.Equal(members.Any(p => p.HasMinimizedWindow), family.HasMinimizedWindow);
            Assert.Equal(members.All(p => p.HasReliableActivitySample), family.HasReliableActivitySample);
        }
        members.Add(members[0] with { WorkingSetBytes = long.MaxValue });
        Assert.Throws<OverflowException>(() => members.Sum(p => Math.Max(0, p.WorkingSetBytes)));
        Assert.Throws<OverflowException>(() => family.WorkingSetBytes);
    }

    private sealed class Limiter : IWorkingSetLimiter
    {
        internal List<string> Calls { get; } = new();
        public bool TryApply(int id, long start, long maximum) { Calls.Add($"apply:{id}:{start}:{maximum}"); return true; }
        public bool TryLift(int id, long start, long headroom) { Calls.Add($"lift:{id}:{start}:{headroom}"); return true; }
    }
}
