namespace MuseRAM.Core.Tests;

public sealed class ProcessFreezeTests
{
    private const long Mb = 1024L * 1024;
    private const long Start = 133_000_000_000_000_000;
    private static readonly IReadOnlySet<int> NoAudio = new HashSet<int>();
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public void FreezeSuspendsEveryProcessThenTrims()
    {
        var suspender = new FakeSuspender();
        var controller = new ProcessFreezeController(suspender, selfProcessId: 999);
        var family = Family(Process(1), Process(2));

        var result = controller.Freeze(family, isProtected: false, NoAudio, Now);

        Assert.True(result.Succeeded);
        Assert.Equal(new[] { "suspend 1", "suspend 2", "trim 1", "trim 2" }, suspender.Calls);
        Assert.Equal(new HashSet<int> { 1, 2 }, controller.FrozenProcessIds);
        Assert.Single(controller.FrozenComponentKeys);
    }

    [Fact]
    public void FailedSuspendResumesTheOnesAlreadySuspended()
    {
        var suspender = new FakeSuspender { FailSuspend = { 2 } };
        var controller = new ProcessFreezeController(suspender, selfProcessId: 999);

        var result = controller.Freeze(Family(Process(1), Process(2), Process(3)), false, NoAudio, Now);

        Assert.Equal(FreezeRefusal.SuspendFailed, result.Refusal);
        Assert.Equal(2, result.FailedProcessId);
        Assert.Equal(new[] { "suspend 1", "suspend 2", "resume 1" }, suspender.Calls);
        Assert.Empty(controller.FrozenApplications);
    }

    [Theory]
    [InlineData(FreezeRefusal.Protected)]
    [InlineData(FreezeRefusal.Foreground)]
    [InlineData(FreezeRefusal.VisibleWindow)]
    [InlineData(FreezeRefusal.AudioActive)]
    [InlineData(FreezeRefusal.MuseRamProcess)]
    [InlineData(FreezeRefusal.SystemProcess)]
    [InlineData(FreezeRefusal.MissingIdentity)]
    public void UnsafeFamiliesAreRefusedWithoutTouchingThem(FreezeRefusal expected)
    {
        var suspender = new FakeSuspender();
        var controller = new ProcessFreezeController(suspender, selfProcessId: 999);
        var second = expected switch
        {
            FreezeRefusal.Foreground => Process(2) with { IsForeground = true },
            FreezeRefusal.VisibleWindow => Process(2) with { HasVisibleWindow = true },
            FreezeRefusal.MuseRamProcess => Process(999),
            FreezeRefusal.SystemProcess => Process(2) with { Name = "dwm" },
            FreezeRefusal.MissingIdentity => Process(2) with { StartTimeFileTimeUtc = null },
            _ => Process(2)
        };
        var audio = expected == FreezeRefusal.AudioActive ? new HashSet<int> { 2 } : new HashSet<int>();

        var result = controller.Freeze(Family(Process(1), second), expected == FreezeRefusal.Protected, audio, Now);

        Assert.Equal(expected, result.Refusal);
        Assert.Empty(suspender.Calls);
        Assert.Empty(controller.FrozenApplications);
    }

    [Fact]
    public void SecondFreezeOfTheSameFamilyIsRefused()
    {
        var controller = new ProcessFreezeController(new FakeSuspender(), selfProcessId: 999);
        var family = Family(Process(1));
        controller.Freeze(family, false, NoAudio, Now);

        Assert.Equal(FreezeRefusal.AlreadyFrozen, controller.Freeze(family, false, NoAudio, Now).Refusal);
    }

    [Fact]
    public void ThawingAnyProcessResumesTheWholeFamilyOnce()
    {
        var suspender = new FakeSuspender();
        var controller = new ProcessFreezeController(suspender, selfProcessId: 999);
        controller.Freeze(Family(Process(1), Process(2)), false, NoAudio, Now);
        suspender.Calls.Clear();

        var thawed = controller.ThawProcess(2, ThawReason.Foreground);

        Assert.NotNull(thawed);
        Assert.Equal(ThawReason.Foreground, thawed.Reason);
        Assert.Equal(new[] { "resume 1", "resume 2" }, suspender.Calls);
        Assert.Null(controller.ThawProcess(1, ThawReason.Foreground));
        Assert.Empty(controller.FrozenApplications);
    }

    [Fact]
    public void ANewProcessInTheFamilyThawsIt()
    {
        // The user starts the program again: the new instance may wait on the frozen one.
        var suspender = new FakeSuspender();
        var controller = new ProcessFreezeController(suspender, selfProcessId: 999);
        controller.Freeze(Family(Process(1)), false, NoAudio, Now);

        Assert.Empty(controller.Reconcile(new[] { Family(Process(1)) }));
        var thawed = Assert.Single(controller.Reconcile(new[] { Family(Process(1), Process(5)) }));

        Assert.Equal(ThawReason.NewProcess, thawed.Reason);
        Assert.Contains("resume 1", suspender.Calls);
    }

    [Fact]
    public void AReusedProcessIdCountsAsANewProcess()
    {
        var controller = new ProcessFreezeController(new FakeSuspender(), selfProcessId: 999);
        controller.Freeze(Family(Process(1), Process(2)), false, NoAudio, Now);

        var thawed = Assert.Single(controller.Reconcile(new[] { Family(Process(1), Process(2) with { StartTimeFileTimeUtc = Start + 99 }) }));

        Assert.Equal(ThawReason.NewProcess, thawed.Reason);
    }

    [Fact]
    public void AnApplicationWhoseProcessesExitedIsDroppedWithoutResuming()
    {
        var suspender = new FakeSuspender();
        var controller = new ProcessFreezeController(suspender, selfProcessId: 999);
        controller.Freeze(Family(Process(1)), false, NoAudio, Now);
        suspender.Calls.Clear();

        var gone = Assert.Single(controller.Reconcile(Array.Empty<ProcessFamilySnapshot>()));

        Assert.Equal(ThawReason.ProcessGone, gone.Reason);
        Assert.Empty(suspender.Calls);
        Assert.Empty(controller.FrozenApplications);
    }

    [Fact]
    public void ThawAllResumesEverything()
    {
        var suspender = new FakeSuspender();
        var controller = new ProcessFreezeController(suspender, selfProcessId: 999);
        controller.Freeze(Family(Process(1)), false, NoAudio, Now);
        controller.Freeze(Family(Process(7)) with { Key = "other", DisplayName = "Other" }, false, NoAudio, Now);

        var results = controller.ThawAll(ThawReason.Exit);

        Assert.Equal(2, results.Count);
        Assert.Contains("resume 1", suspender.Calls);
        Assert.Contains("resume 7", suspender.Calls);
        Assert.Empty(controller.FrozenApplications);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FrozenComponentIsNotTrimmedEvenManually(bool manual)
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
        var frozen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ApplicationComponentIdentity.ForExecutable(family.Key, path)
        };

        var plan = new OptimizationPlanner().CreatePlan(new MemorySnapshot(1, 1, 0), new[] { family }, settings,
            new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), Now, manual: manual,
            frozenComponents: frozen);

        Assert.Empty(plan.Candidates);
        Assert.Contains(plan.CandidateEvaluations,
            evaluation => evaluation.ExclusionReasons.Contains(CandidateExclusionReason.Frozen));
    }

    private static ProcessFamilySnapshot Family(params ProcessSnapshot[] processes) =>
        new("app", "App", @"C:\Apps\App", processes);

    private static ProcessSnapshot Process(int id) =>
        new(id, "app", @"C:\Apps\App\app.exe", null, 200 * Mb, 0, 0, false, false, true, 90, Start + id);

    private sealed class FakeSuspender : IProcessSuspender
    {
        public List<string> Calls { get; } = new();
        public HashSet<int> FailSuspend { get; } = new();

        public bool TrySuspend(int processId, long startTimeFileTimeUtc)
        {
            Calls.Add($"suspend {processId}");
            return !FailSuspend.Contains(processId);
        }

        public bool TryResume(int processId, long startTimeFileTimeUtc)
        {
            Calls.Add($"resume {processId}");
            return true;
        }

        public bool TryTrim(int processId, long startTimeFileTimeUtc)
        {
            Calls.Add($"trim {processId}");
            return true;
        }
    }
}
