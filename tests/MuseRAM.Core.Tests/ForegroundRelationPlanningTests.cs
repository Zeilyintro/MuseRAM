namespace MuseRAM.Core.Tests;

// Planning must agree with the pre-trim check: a foreground ancestor or descendant blocks trimming,
// even for helper processes (2026-11-19: steamwebhelper under the Steam window was selected and
// skipped every 90 s while the user stayed in Steam).
public sealed class ForegroundRelationPlanningTests
{
    private const long Mb = 1024L * 1024;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void HelperOfAForegroundParentIsNotSelected()
    {
        var plan = Plan(parentForeground: true, parentCpu: 0, OptimizationProfile.Turbo);

        Assert.DoesNotContain(plan.Candidates.SelectMany(candidate => candidate.TargetProcesses),
            process => process.ProcessId == 2);
        Assert.Contains(plan.CandidateEvaluations,
            evaluation => evaluation.ExclusionReasons.Contains(CandidateExclusionReason.ActiveProcessRelationship));
    }

    [Fact]
    public void HelperOfABusyButBackgroundParentKeepsTheHelperExemption()
    {
        var plan = Plan(parentForeground: false, parentCpu: 30, OptimizationProfile.Turbo);

        Assert.Contains(plan.Candidates.SelectMany(candidate => candidate.TargetProcesses),
            process => process.ProcessId == 2);
    }

    [Fact]
    public void ProfilesThatAllowForegroundTrimAreUnchanged()
    {
        var plan = Plan(parentForeground: true, parentCpu: 0, OptimizationProfile.Ultimate);

        Assert.Contains(plan.Candidates.SelectMany(candidate => candidate.TargetProcesses),
            process => process.ProcessId == 2);
    }

    private static OptimizationPlan Plan(bool parentForeground, double parentCpu, OptimizationProfile profile)
    {
        var parent = new ProcessSnapshot(1, "steam", @"C:\Steam\steam.exe", null, 120 * Mb, parentCpu, 0,
            parentForeground, parentForeground, true, 90, 1001);
        var helper = new ProcessSnapshot(2, "steamwebhelper", @"C:\Steam\bin\cef\steamwebhelper.exe", 1, 300 * Mb, 0, 0,
            false, false, true, 90, 1002);
        var family = new ProcessFamilySnapshot("steam", "Steam", @"C:\Steam", new[] { parent, helper });
        var settings = OptimizationSettings.For(profile) with
        {
            IgnoreMemoryPressureThreshold = true,
            MinimumFamilyWorkingSetBytes = 0,
            MinimumProcessWorkingSetBytes = 0,
            MinimumIdleScore = 0,
            ProcessCooldown = TimeSpan.Zero,
            VisibleWindowIdleDelay = TimeSpan.Zero,
            EnhancedSafety = false
        };
        return new OptimizationPlanner().CreatePlan(
            new MemorySnapshot(1, 1, 0), new[] { family }, settings,
            new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), Now, manual: true);
    }
}
