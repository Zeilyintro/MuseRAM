using MuseRAM.Core;

namespace MuseRAM.Core.Tests;

public sealed class TaskProcessPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ChildWorkProtectsPythonAndFfmpegAfterThirtyMinutesOfRuntimeThenExpires()
    {
        var families = Chain();
        var tracker = new TaskActivityTracker();
        var working = Replace(families, 104, process => process with { CpuPercent = 6 });
        tracker.Observe(working, Now.AddMinutes(-3));
        tracker.Observe(families, Now);
        var held = tracker.WorkingTaskProcessIds(families, Now);
        Assert.Contains(103, held);
        Assert.Contains(104, held);
        Assert.True(TaskProcessPolicy.IsTaskProcess(families[2].Processes[0], families));
        Assert.True(TaskProcessPolicy.IsTaskProcess(families[3].Processes[0], families));
        var plan = Plan(families, held);
        foreach (var key in new[] { "python", "ffmpeg" })
        {
            Assert.Contains(CandidateExclusionReason.TaskProcessWorking,
                plan.CandidateEvaluations.Single(item => item.FamilyKey == key).ExclusionReasons);
            Assert.DoesNotContain(plan.Candidates, candidate => candidate.Family.Key == key);
        }
        Assert.DoesNotContain(103, tracker.WorkingTaskProcessIds(families, Now.AddMinutes(7)));
        var expired = tracker.WorkingTaskProcessIds(families, Now.AddMinutes(9));
        Assert.DoesNotContain(103, expired);
        Assert.DoesNotContain(104, expired);
        var after = Plan(families, expired);
        foreach (var key in new[] { "python", "ffmpeg" })
        {
            Assert.DoesNotContain(CandidateExclusionReason.TaskProcessWorking,
                after.CandidateEvaluations.Single(item => item.FamilyKey == key).ExclusionReasons);
            Assert.Contains(after.Candidates, candidate => candidate.Family.Key == key);
        }
    }

    [Fact]
    public void ManualPlanningAndLegacyCallsDoNotApplyTaskHold()
    {
        var families = Chain();
        var plan = Plan(families, new HashSet<int> { 103, 104 }, manual: true);
        Assert.Contains(plan.Candidates, candidate => candidate.Family.Key == "python");
        Assert.Contains(plan.Candidates, candidate => candidate.Family.Key == "ffmpeg");
        Assert.All(plan.CandidateEvaluations, evaluation =>
            Assert.DoesNotContain(CandidateExclusionReason.TaskProcessWorking, evaluation.ExclusionReasons));
        Assert.Contains(Plan(families, null).Candidates, candidate => candidate.Family.Key == "python");
        Assert.DoesNotContain(Plan(families, new HashSet<int> { 103 }, manual: true, unattended: true).Candidates,
            candidate => candidate.Family.Key == "python");
    }

    [Theory]
    [InlineData("explorer.exe")]
    [InlineData("services.exe")]
    [InlineData("System")]
    [InlineData("bash.exe")]
    [InlineData("pwsh.exe")]
    [InlineData("wsl.exe")]
    public void SystemOrShellAncestorAloneIsNotLauncher(string name)
    {
        var parent = Process(101, name, null, 1);
        var child = Process(103, "python.exe", 101, 3);
        ProcessFamilySnapshot[] families = [Family("parent", parent), Family("child", child)];
        Assert.False(TaskProcessPolicy.IsTaskProcess(child, families));
    }

    [Theory]
    [InlineData(4L, 3L)]
    [InlineData(3L, 3L)]
    [InlineData(null, 3L)]
    [InlineData(1L, null)]
    public void MissingOrNonEarlierParentStartBreaksChain(long? parentStart, long? childStart)
    {
        var parent = Process(101, "claude.exe", null, parentStart);
        var child = Process(103, "python.exe", 101, childStart);
        ProcessFamilySnapshot[] families = [Family("agent", parent), Family("python", child)];
        Assert.False(TaskProcessPolicy.IsTaskProcess(child, families));
    }

    [Fact]
    public void SameFamilyIsNotOtherApplicationAndWindowsAreNotTasks()
    {
        var parent = Process(101, "app.exe", null, 1);
        var child = Process(103, "worker.exe", 101, 3);
        Assert.False(TaskProcessPolicy.IsTaskProcess(child, [Family("app", parent, child)]));
        foreach (var windowed in new[] { child with { HasVisibleWindow = true }, child with { HasMinimizedWindow = true } })
            Assert.False(TaskProcessPolicy.IsTaskProcess(windowed, [Family("parent", parent), Family("child", windowed)]));
    }

    [Theory]
    [InlineData(0.8, 102400, true, false)]
    [InlineData(1.2, 0, true, true)]
    [InlineData(0, 307200, true, true)]
    [InlineData(1, 0, true, true)]
    [InlineData(0, 262144, true, true)]
    [InlineData(6, 6291456, false, false)]
    public void WorkRequiresReliableSampleAndLowCpuOrIoThreshold(double cpu, double io, bool reliable, bool expected)
    {
        var tracker = new TaskActivityTracker();
        var families = Replace(Chain(), 104, process => process with
        {
            CpuPercent = cpu, IoBytesPerSecond = io, HasReliableActivitySample = reliable
        });
        tracker.Observe(families, Now);
        var held = tracker.WorkingTaskProcessIds(families, Now);
        Assert.Equal(expected, held.Contains(103));
        Assert.Equal(expected, held.Contains(104));
    }

    [Fact]
    public void PidReuseDisappearanceAndInvalidDescendantLinksDoNotTransferWork()
    {
        var tracker = new TaskActivityTracker();
        var families = Chain();
        tracker.Observe(Replace(families, 104, process => process with { CpuPercent = 6 }), Now);
        var reused = Replace(families, 104, process => process with { StartTimeFileTimeUtc = 500 });
        Assert.DoesNotContain(103, tracker.WorkingTaskProcessIds(reused, Now.AddMinutes(1)));
        tracker.Observe(reused, Now.AddMinutes(1));
        Assert.Empty(tracker.WorkingTaskProcessIds(reused, Now.AddMinutes(1)));
        tracker.Observe(Replace(families, 104, process => process with { CpuPercent = 6 }), Now.AddMinutes(2));
        tracker.Observe(families.Take(3).ToArray(), Now.AddMinutes(3));
        Assert.Empty(tracker.WorkingTaskProcessIds(families, Now.AddMinutes(4)));

        var invalidLink = Replace(families, 104, process => process with
        {
            CpuPercent = 6, StartTimeFileTimeUtc = families[2].Processes[0].StartTimeFileTimeUtc
        });
        tracker.Observe(invalidLink, Now.AddMinutes(5));
        Assert.DoesNotContain(103, tracker.WorkingTaskProcessIds(invalidLink, Now.AddMinutes(5)));
    }

    [Fact]
    public void ShellChainIsLimitedToSixteenAncestorsAndCyclesTerminate()
    {
        var processes = Enumerable.Range(1, 19).Select(id => Process(id, id == 1 ? "claude.exe" : "bash.exe",
            id == 1 ? null : id - 1, id)).ToArray();
        var families = processes.Select(process => Family(process.ProcessId.ToString(), process)).ToArray();
        Assert.True(TaskProcessPolicy.IsTaskProcess(processes[16], families));
        Assert.False(TaskProcessPolicy.IsTaskProcess(processes[17], families));
        var cycle = Replace(families, 1, process => process with { ParentProcessId = 19 });
        Assert.False(TaskProcessPolicy.IsTaskProcess(processes[18], cycle));
    }

    private static OptimizationPlan Plan(IReadOnlyList<ProcessFamilySnapshot> families, IReadOnlySet<int>? held,
        bool manual = false, bool unattended = false) => new OptimizationPlanner().CreatePlan(
            new MemorySnapshot(16UL * 1024 * 1024 * 1024, 1UL * 1024 * 1024 * 1024, 94), families,
            OptimizationSettings.For(OptimizationProfile.Turbo) with { IgnoreMemoryPressureThreshold = true },
            new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), Now, manual,
            enforceUnattendedSafety: unattended, workingTaskProcessIds: held);

    private static ProcessFamilySnapshot[] Chain() =>
    [
        Family("agent", Process(101, "claude.exe", null, Now.AddHours(-1).ToFileTime())),
        Family("shell", Process(102, "bash.exe", 101, Now.AddMinutes(-40).ToFileTime())),
        Family("python", Process(103, "python.exe", 102, Now.AddMinutes(-35).ToFileTime())),
        Family("ffmpeg", Process(104, "ffmpeg.exe", 103, Now.AddMinutes(-30).ToFileTime()))
    ];

    private static ProcessSnapshot Process(int id, string name, int? parent, long? start) => new(
        id, name, $@"F:\Apps\{id}\{name}", parent, 256L * 1024 * 1024, 0, 0, false, false, true, 90,
        StartTimeFileTimeUtc: start);

    private static ProcessFamilySnapshot Family(string key, params ProcessSnapshot[] processes) => new(key, key, null, processes);

    private static ProcessFamilySnapshot[] Replace(IReadOnlyList<ProcessFamilySnapshot> families, int id,
        Func<ProcessSnapshot, ProcessSnapshot> change) => families.Select(family => family with
        {
            Processes = family.Processes.Select(process => process.ProcessId == id ? change(process) : process).ToArray()
        }).ToArray();
}
