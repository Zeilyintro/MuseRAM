namespace MuseRAM.Core.Tests;

public sealed class BackgroundMemoryCapTests
{
    private const long Mb = 1024L * 1024;
    private const long Start = 133_000_000_000_000_000;
    private static readonly MemoryCapSettings Settings = MemoryCapSettings.Default;

    [Fact]
    public void TargetIsAnchorPlusTheLargerOfHalfTheAnchorAndTheMinimumHeadroom()
    {
        Assert.Equal(150 * Mb, MemoryCapPolicy.TargetBytes(100 * Mb, Settings));
        Assert.Equal(44 * Mb, MemoryCapPolicy.TargetBytes(20 * Mb, Settings));
        Assert.Equal(1500 * Mb, MemoryCapPolicy.TargetBytes(1000 * Mb, Settings));
    }

    [Fact]
    public void SmallProgramWellAboveItsAnchorIsCapped()
    {
        // 2026-11-22 machine data: verge-mihomo anchor 49 MB, 82 MB in the background. The first
        // version's target (49 + 96 + 64 = 209 MB) never capped it.
        var limiter = new FakeLimiter();
        var controller = new BackgroundMemoryCapController(limiter);
        var now = DateTimeOffset.UtcNow;
        var candidate = new MemoryCapCandidate("mihomo|component:main", "mihomo", Process(82 * Mb), 49 * Mb);

        controller.Update(new[] { candidate.Process }, new[] { candidate }, true, now);
        var applied = Assert.Single(controller.Update(new[] { candidate.Process }, new[] { candidate }, true, now.AddMinutes(3)));

        Assert.Equal(MemoryCapPolicy.TargetBytes(49 * Mb, Settings), applied.CapBytes); // 73.5 MB
    }

    [Fact]
    public void SustainedModerateFaultingLiftsTheCapAndKeepsTheComponentUncapped()
    {
        var limiter = new FakeLimiter();
        var (controller, candidate, now) = Capped(limiter);
        uint faults = 1000;
        var lifts = new List<MemoryCapAction>();
        for (var second = 3; second <= 60 && lifts.Count == 0; second += 3)
        {
            faults += 15_000; // 5k faults/s: below the storm guard (20k/s), above the sustained guard (2k/s)
            var process = Process(150 * Mb, faults: faults);
            lifts.AddRange(controller.Update(new[] { process }, new[] { candidate with { Process = process } }, true,
                    now.AddMinutes(10).AddSeconds(second))
                .Where(action => action.Kind == MemoryCapActionKind.Lifted));
        }

        var lifted = Assert.Single(lifts);
        Assert.Equal(MemoryCapLiftReason.SustainedFaults, lifted.Reason);
        var again = Candidate(Process(1000 * Mb, faults: faults));
        for (var minute = 11; minute <= 60; minute += 5)
            controller.Update(new[] { again.Process }, new[] { again }, true, now.AddMinutes(minute));
        Assert.Empty(controller.CappedComponentKeys);
    }

    [Fact]
    public void BriefModerateFaultingDoesNotLiftTheCap()
    {
        var limiter = new FakeLimiter();
        var (controller, candidate, now) = Capped(limiter);
        uint faults = 1000;
        for (var second = 3; second <= 120; second += 3)
        {
            faults += second % 30 < 15 ? 15_000u : 300u; // bursts of 5 samples, then quiet
            var process = Process(150 * Mb, faults: faults);
            Assert.DoesNotContain(controller.Update(new[] { process }, new[] { candidate with { Process = process } }, true,
                    now.AddMinutes(10).AddSeconds(second)),
                action => action.Kind == MemoryCapActionKind.Lifted);
        }
        Assert.Single(controller.CappedProcesses);
    }

    [Fact]
    public void LargeReductionsAreMadeInHalvingSteps()
    {
        Assert.Equal(600 * Mb, MemoryCapPolicy.NextStep(1000 * Mb, 200 * Mb, Settings));
        Assert.Equal(200 * Mb, MemoryCapPolicy.NextStep(350 * Mb, 200 * Mb, Settings));
        Assert.Equal(200 * Mb, MemoryCapPolicy.NextStep(150 * Mb, 200 * Mb, Settings));
    }

    [Fact]
    public void CapsOnlyAfterSustainedExcessThenStepsDownToTheTarget()
    {
        var limiter = new FakeLimiter();
        var controller = new BackgroundMemoryCapController(limiter);
        var now = DateTimeOffset.UtcNow;
        var candidate = Candidate(Process(1000 * Mb));
        var target = MemoryCapPolicy.TargetBytes(100 * Mb, Settings); // 150 MB

        Assert.Empty(controller.Update(new[] { candidate.Process }, new[] { candidate }, true, now));
        Assert.Empty(controller.Update(new[] { candidate.Process }, new[] { candidate }, true, now.AddMinutes(2)));
        var applied = Assert.Single(controller.Update(new[] { candidate.Process }, new[] { candidate }, true, now.AddMinutes(3)));
        Assert.Equal(MemoryCapActionKind.Applied, applied.Kind);
        Assert.Equal(1000 * Mb - (1000 * Mb - target) / 2, applied.CapBytes);

        var capped = candidate with { Process = Process(applied.CapBytes) };
        var steps = new List<long>();
        for (var i = 0; i < 6; i++)
            steps.AddRange(controller.Update(new[] { capped.Process }, new[] { capped }, true, now.AddMinutes(4 + i))
                .Where(action => action.Kind == MemoryCapActionKind.Lowered).Select(action => action.CapBytes));
        Assert.Equal(target, steps[^1]);
        Assert.True(steps.SequenceEqual(steps.OrderByDescending(value => value)));
        Assert.Contains(candidate.ComponentKey, controller.CappedComponentKeys);
    }

    [Fact]
    public void NothingHappensWhileAtOrBelowTheTargetOrBusy()
    {
        var limiter = new FakeLimiter();
        var controller = new BackgroundMemoryCapController(limiter);
        var now = DateTimeOffset.UtcNow;
        var small = Candidate(Process(150 * Mb));
        var busy = Candidate(Process(1000 * Mb, cpu: 20), "busy");
        for (var minute = 0; minute <= 10; minute++)
            Assert.Empty(controller.Update(new[] { small.Process, busy.Process }, new[] { small, busy }, true, now.AddMinutes(minute)));
        Assert.Empty(limiter.Applied);
    }

    [Theory]
    [InlineData("foreground", MemoryCapLiftReason.Foreground)]
    [InlineData("visible", MemoryCapLiftReason.VisibleWindow)]
    [InlineData("active", MemoryCapLiftReason.Activity)]
    [InlineData("ineligible", MemoryCapLiftReason.NoLongerEligible)]
    [InlineData("disabled", MemoryCapLiftReason.Disabled)]
    public void LiftsWithoutTrimmingWhenTheProgramNeedsItsMemory(string change, MemoryCapLiftReason expected)
    {
        var limiter = new FakeLimiter();
        var (controller, candidate, now) = Capped(limiter);
        var process = change switch
        {
            "foreground" => Process(150 * Mb, foreground: true),
            "visible" => Process(150 * Mb, visible: true),
            "active" => Process(150 * Mb, cpu: 30),
            _ => Process(150 * Mb)
        };
        var eligible = change == "ineligible" ? Array.Empty<MemoryCapCandidate>() : new[] { candidate with { Process = process } };

        var lifted = Assert.Single(controller.Update(new[] { process }, eligible, change != "disabled", now.AddMinutes(10)));

        Assert.Equal(MemoryCapActionKind.Lifted, lifted.Kind);
        Assert.Equal(expected, lifted.Reason);
        Assert.Single(limiter.Lifted);
        Assert.Empty(controller.CappedComponentKeys);
    }

    [Fact]
    public void ProcessThatExitedOrWasReplacedIsForgottenWithoutTouchingTheNewOne()
    {
        var limiter = new FakeLimiter();
        var (controller, candidate, now) = Capped(limiter);
        var reused = Process(150 * Mb, start: Start + 1);

        var action = Assert.Single(controller.Update(new[] { reused }, new[] { candidate with { Process = reused } }, true, now.AddMinutes(10)));

        Assert.Equal(MemoryCapLiftReason.ProcessGone, action.Reason);
        Assert.Empty(limiter.Lifted);
    }

    [Fact]
    public void FaultStormLiftsTheCapAndKeepsTheComponentUncappedForAWhile()
    {
        var limiter = new FakeLimiter();
        var (controller, candidate, now) = Capped(limiter);
        uint faults = 1000;
        MemoryCapAction? lifted = null;
        for (var second = 3; second <= 30 && lifted is null; second += 3)
        {
            faults += 300_000; // 100k faults/s
            var process = Process(196 * Mb, faults: faults);
            lifted = controller.Update(new[] { process }, new[] { candidate with { Process = process } }, true,
                    now.AddMinutes(10).AddSeconds(second))
                .FirstOrDefault(action => action.Kind == MemoryCapActionKind.Lifted);
        }
        Assert.Equal(MemoryCapLiftReason.FaultStorm, lifted?.Reason);

        // Grows again right away: not capped again within the incompatibility window.
        var big = Candidate(Process(1000 * Mb, faults: faults));
        for (var minute = 11; minute <= 60; minute += 5)
            controller.Update(new[] { big.Process }, new[] { big }, true, now.AddMinutes(minute));
        Assert.Empty(controller.CappedComponentKeys);
    }

    [Fact]
    public void ForegroundHookLiftsImmediatelyByProcessId()
    {
        var limiter = new FakeLimiter();
        var (controller, _, _) = Capped(limiter);

        var action = controller.LiftProcess(42, MemoryCapLiftReason.Foreground);

        Assert.Equal(MemoryCapActionKind.Lifted, action?.Kind);
        Assert.Null(controller.LiftProcess(42, MemoryCapLiftReason.Foreground));
        Assert.Empty(controller.CappedProcesses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CappedComponentIsNotTrimmedEvenManually(bool manual)
    {
        const string path = @"C:\Apps\Suite\main.exe";
        var process = new ProcessSnapshot(1, "main", path, null, 300 * Mb, 0, 0, false, false, true, 90);
        var family = new ProcessFamilySnapshot("suite", "Suite", @"C:\Apps\Suite", new[] { process });
        var settings = OptimizationSettings.For(OptimizationProfile.Turbo) with
        {
            IgnoreMemoryPressureThreshold = true,
            MinimumFamilyWorkingSetBytes = 0,
            MinimumProcessWorkingSetBytes = 0,
            MinimumIdleScore = 0,
            ProcessCooldown = TimeSpan.Zero
        };
        var capped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ApplicationComponentIdentity.ForExecutable(family.Key, path)
        };
        var planner = new OptimizationPlanner();
        var now = DateTimeOffset.UtcNow;

        var withCap = planner.CreatePlan(new MemorySnapshot(1, 1, 0), new[] { family }, settings,
            new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), now, manual: manual,
            cappedComponents: capped);
        var withoutCap = planner.CreatePlan(new MemorySnapshot(1, 1, 0), new[] { family }, settings,
            new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), now, manual: true);

        Assert.Empty(withCap.Candidates);
        Assert.Contains(withCap.CandidateEvaluations,
            evaluation => evaluation.ExclusionReasons.Contains(CandidateExclusionReason.MemoryCapped));
        Assert.Single(withoutCap.Candidates);
    }

    private static (BackgroundMemoryCapController Controller, MemoryCapCandidate Candidate, DateTimeOffset Now) Capped(FakeLimiter limiter)
    {
        var controller = new BackgroundMemoryCapController(limiter);
        var now = DateTimeOffset.UtcNow;
        var candidate = Candidate(Process(300 * Mb));
        controller.Update(new[] { candidate.Process }, new[] { candidate }, true, now);
        controller.Update(new[] { candidate.Process }, new[] { candidate }, true, now.AddMinutes(3));
        Assert.Single(controller.CappedProcesses);
        return (controller, candidate, now);
    }

    private static MemoryCapCandidate Candidate(ProcessSnapshot process, string key = "app|component:main") =>
        new(key, "App", process, 100 * Mb);

    private static ProcessSnapshot Process(
        long workingSet,
        bool foreground = false,
        bool visible = false,
        double cpu = 0,
        uint faults = 1000,
        long start = Start) =>
        new(42, "app", @"C:\App\app.exe", null, workingSet, cpu, 0, foreground, visible, true, 90, start)
        {
            PageFaultCount = faults
        };

    private sealed class FakeLimiter : IWorkingSetLimiter
    {
        public List<(int Pid, long Max)> Applied { get; } = new();
        public List<int> Lifted { get; } = new();

        public bool TryApply(int processId, long startTimeFileTimeUtc, long maximumBytes)
        {
            Applied.Add((processId, maximumBytes));
            return true;
        }

        public bool TryLift(int processId, long startTimeFileTimeUtc, long headroomBytes)
        {
            Lifted.Add(processId);
            return true;
        }
    }
}
