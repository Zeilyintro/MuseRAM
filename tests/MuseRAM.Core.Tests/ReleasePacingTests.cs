using MuseRAM.Core;

namespace MuseRAM.Core.Tests;

public sealed class ReleasePacingTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PoorOutcomesDoubleIntervalUntilFourHoursAndUseStrictDeadline()
    {
        var policy = new ReleasePacingPolicy();
        foreach (var minutes in new[] { 10, 20, 40, 80, 160, 240, 240 })
        {
            policy.RecordOutcome(Outcome(30));
            Assert.True(policy.IsBlocked("APP", Start.AddMinutes(minutes).AddTicks(-1)));
            Assert.False(policy.IsBlocked("app", Start.AddMinutes(minutes)));
        }
    }

    [Theory]
    [InlineData(50)]
    [InlineData(100)]
    public void GoodOutcomeClearsIntervalAndNextPoorOutcomeStartsAtTenMinutes(long retained)
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(retained));
        Assert.False(policy.IsBlocked("app", Start));
        policy.RecordOutcome(Outcome(30));
        Assert.False(policy.IsBlocked("app", Start.AddMinutes(10)));
        Assert.True(policy.IsBlocked("app", Start.AddMinutes(9)));
    }

    [Theory]
    [InlineData(SustainedReleaseEndReason.ProcessesExited)]
    [InlineData(SustainedReleaseEndReason.Stopped)]
    public void IgnoredEndReasonsNeitherClearNorDoubleInterval(SustainedReleaseEndReason reason)
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(100) with { EndReason = reason });
        policy.RecordOutcome(Outcome(0) with { EndReason = reason });
        Assert.True(policy.IsBlocked("app", Start.AddMinutes(9)));
        Assert.False(policy.IsBlocked("app", Start.AddMinutes(10)));
        policy.RecordOutcome(Outcome(30));
        Assert.False(policy.IsBlocked("app", Start.AddMinutes(20)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonpositiveReleaseIsIgnored(long released)
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(0) with { ReleasedBytes = released });
        Assert.True(policy.IsBlocked("app", Start.AddMinutes(9)));
        Assert.False(policy.IsBlocked("app", Start.AddMinutes(10)));
    }

    [Fact]
    public void PendingRetentionClampsLatestSample()
    {
        var tracker = new SustainedReleaseTracker();
        Assert.Null(tracker.CurrentRetentionRatio("app"));
        tracker.Begin(Family(100), [10001], 100, 200, null, Start);
        Assert.Equal(1d, tracker.CurrentRetentionRatio("APP"));
        tracker.Observe([Family(200)], Start.AddMinutes(1));
        Assert.Equal(0.5d, tracker.CurrentRetentionRatio("app"));
        tracker.Observe([Family(900)], Start.AddMinutes(3));
        Assert.Equal(0d, tracker.CurrentRetentionRatio("app"));
        tracker.Observe([Family(90)], Start.AddMinutes(4));
        Assert.Equal(1d, tracker.CurrentRetentionRatio("app"));
        tracker.Stop(Start.AddMinutes(5));
        Assert.Null(tracker.CurrentRetentionRatio("app"));
    }

    [Fact]
    public void TrackedFamilyIsTrimmedAgainOnlyAfterGrowingPastItsSizeBeforeTrim()
    {
        var policy = new ReleasePacingPolicy();
        var tracker = new SustainedReleaseTracker();
        Assert.Null(tracker.HasGrownPastSizeBeforeTrim("app"));
        tracker.Begin(Family(1000), [10001], 100, 900, null, Start);
        Assert.Contains("app", policy.BlockedFamilyKeys(Start, tracker));
        tracker.Observe([Family(600)], Start.AddMinutes(1));
        Assert.Contains("app", policy.BlockedFamilyKeys(Start.AddMinutes(1), tracker));
        tracker.Observe([Family(1000)], Start.AddMinutes(2));
        Assert.Contains("APP", policy.BlockedFamilyKeys(Start.AddMinutes(2), tracker));
        tracker.Observe([Family(1001)], Start.AddMinutes(3));
        Assert.True(tracker.HasGrownPastSizeBeforeTrim("app"));
        Assert.Empty(policy.BlockedFamilyKeys(Start.AddMinutes(3), tracker));
        tracker.Observe([Family(400)], Start.AddMinutes(4));
        Assert.Contains("app", policy.BlockedFamilyKeys(Start.AddMinutes(4), tracker));
        tracker.Stop(Start.AddMinutes(5));
        Assert.Null(tracker.HasGrownPastSizeBeforeTrim("app"));
        Assert.Empty(policy.BlockedFamilyKeys(Start.AddMinutes(5), tracker));
    }

    [Fact]
    public void GrowthInAnotherProcessOfTheFamilyCountsAsNewMemory()
    {
        var policy = new ReleasePacingPolicy();
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(1000), [10001], 100, 900, null, Start);
        var trimmed = Family(150).Processes[0];
        var grown = Family(150) with { Processes = [trimmed, trimmed with { ProcessId = 10002, WorkingSetBytes = 900 }] };
        tracker.Observe([grown], Start.AddMinutes(1));
        Assert.Empty(policy.BlockedFamilyKeys(Start.AddMinutes(1), tracker));
    }

    [Fact]
    public void PoorOutcomeBlockStillAppliesAfterTrackingEnds()
    {
        var policy = new ReleasePacingPolicy();
        var tracker = new SustainedReleaseTracker();
        policy.RecordOutcome(Outcome(30));
        tracker.Begin(Family(1000), [10001], 100, 900, null, Start);
        tracker.Observe([Family(2000)], Start.AddMinutes(1));
        Assert.Contains("app", policy.BlockedFamilyKeys(Start.AddMinutes(1), tracker));
    }

    [Fact]
    public void FamilyPacingExcludesEveryMemberOnlyForAutomaticOrUnattendedPlans()
    {
        var family = Family(256L * 1024 * 1024);
        family = family with { Processes = [family.Processes[0], family.Processes[0] with { ProcessId = 10002 }] };
        var auto = Plan(family, manual: false, pacing: new HashSet<string> { "app" });
        Assert.Empty(auto.Candidates);
        Assert.Contains(CandidateExclusionReason.ReleasePacing, Assert.Single(auto.CandidateEvaluations).ExclusionReasons);
        var manual = Plan(family, manual: true, pacing: new HashSet<string> { "app" });
        Assert.Equal(2, Assert.Single(manual.Candidates).TargetProcesses.Count);
        Assert.DoesNotContain(CandidateExclusionReason.ReleasePacing, Assert.Single(manual.CandidateEvaluations).ExclusionReasons);
        Assert.Empty(Plan(family, manual: true, pacing: new HashSet<string> { "app" }, unattended: true).Candidates);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OnlyWindowlessProcessesWaitTwoMinutes(bool visible, bool minimized)
    {
        var family = Family(256L * 1024 * 1024);
        family = family with { Processes = [family.Processes[0] with { HasVisibleWindow = visible, HasMinimizedWindow = minimized }] };
        var tracker = new CandidateIdleTracker();
        tracker.Observe([family], Settings, Start);
        var readiness = tracker.Observe([family], Settings, Start.AddSeconds(30));
        var early = Plan(family, readiness: readiness, now: Start.AddSeconds(30), quiet: true);
        Assert.Equal(!visible && !minimized,
            Assert.Single(early.CandidateEvaluations).ExclusionReasons.Contains(CandidateExclusionReason.IdleConfirmationPending));
        var ready = Plan(family, readiness: readiness, now: Start.AddMinutes(2), quiet: true);
        Assert.DoesNotContain(CandidateExclusionReason.IdleConfirmationPending, Assert.Single(ready.CandidateEvaluations).ExclusionReasons);
        Assert.Single(ready.Candidates);
        Assert.Single(Plan(family, manual: true, readiness: readiness, now: Start.AddSeconds(30), quiet: true).Candidates);
    }

    [Fact]
    public void QuietPeriodIsOptInAndMissingTimestampWaitsWhenEnabled()
    {
        var family = Family(256L * 1024 * 1024);
        var legacy = new Dictionary<int, CandidateIdleReadiness> { [10001] = new(10001, 2, true) };
        Assert.Single(Plan(family, readiness: legacy).Candidates);
        Assert.Contains(CandidateExclusionReason.IdleConfirmationPending,
            Assert.Single(Plan(family, readiness: legacy, quiet: true).CandidateEvaluations).ExclusionReasons);
        Assert.Empty(Plan(family, quiet: true).Candidates);
    }

    [Fact]
    public void ActivityUnreliableSampleAndPidReuseResetContinuousQuietTime()
    {
        var family = Family(256L * 1024 * 1024);
        var tracker = new CandidateIdleTracker();
        Assert.Equal(Start, tracker.Observe([family], Settings, Start)[10001].LowActivitySince);
        var active = family with { Processes = [family.Processes[0] with { CpuPercent = 9 }] };
        Assert.Null(tracker.Observe([active], Settings, Start.AddSeconds(40))[10001].LowActivitySince);
        Assert.Equal(Start.AddSeconds(50), tracker.Observe([family], Settings, Start.AddSeconds(50))[10001].LowActivitySince);
        var unreliable = family with { Processes = [family.Processes[0] with { HasReliableActivitySample = false }] };
        Assert.Null(tracker.Observe([unreliable], Settings, Start.AddMinutes(1))[10001].LowActivitySince);
        var reused = family with { Processes = [family.Processes[0] with { StartTimeFileTimeUtc = 200 }] };
        Assert.Equal(Start.AddMinutes(2), tracker.Observe([reused], Settings, Start.AddMinutes(2))[10001].LowActivitySince);
    }

    [Theory]
    [InlineData(CandidateExclusionReason.ReleasePacing, false, true)]
    [InlineData(CandidateExclusionReason.ReleasePacing, true, false)]
    [InlineData(CandidateExclusionReason.TaskProcessWorking, true, false)]
    public void NewReasonsRemainVisibleAsTemporaryHolds(CandidateExclusionReason reason, bool eligible, bool lifecycle)
    {
        var evaluation = new CandidateEvaluation("app", "app", false, 1, 0, [reason]);
        Assert.True(CandidatePreviewPolicy.IsTemporarilyBlocked(evaluation, eligible, lifecycle));
    }

    [Fact]
    public void GoodOutcomeDeletesFamilyStateWithoutRemovingOtherFamilies()
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(30) with { FamilyKey = "other" });
        Assert.Equal(2, policy.TrackedFamilyCount);
        policy.RecordOutcome(Outcome(50) with { FamilyKey = "APP" });
        Assert.Equal(1, policy.TrackedFamilyCount);
        Assert.False(policy.IsBlocked("app", Start));
        Assert.True(policy.IsBlocked("other", Start));
        policy.RecordOutcome(Outcome(100) with { FamilyKey = "never-poor" });
        Assert.Equal(1, policy.TrackedFamilyCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueriesForgetStatesOnlyAfterTwentyFourHoursAndDoublingRestarts(bool queryFamilySet)
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(30));
        void Query(DateTimeOffset now)
        {
            if (queryFamilySet) Assert.Empty(policy.BlockedFamilyKeys(now, new SustainedReleaseTracker()));
            else Assert.False(policy.IsBlocked("unrelated", now));
        }
        Query(Start + ReleasePacingPolicy.ForgetAfter);
        Assert.Equal(1, policy.TrackedFamilyCount);
        var later = Start + ReleasePacingPolicy.ForgetAfter + TimeSpan.FromTicks(1);
        Query(later);
        Assert.Equal(0, policy.TrackedFamilyCount);
        policy.RecordOutcome(Outcome(30) with { EndedAt = later });
        Assert.True(policy.IsBlocked("app", later.AddMinutes(9)));
        Assert.False(policy.IsBlocked("app", later.AddMinutes(10)));
    }

    [Fact]
    public void OutcomeAfterLongGapRestartsEvenWithoutInterveningQuery()
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(30));
        var later = Start.AddHours(25);
        policy.RecordOutcome(Outcome(30) with { EndedAt = later });
        Assert.Equal(1, policy.TrackedFamilyCount);
        Assert.True(policy.IsBlocked("app", later.AddMinutes(9)));
        Assert.False(policy.IsBlocked("app", later.AddMinutes(10)));
    }

    [Fact]
    public void ForgettingUsesMostRecentOutcomeRatherThanFirstOutcome()
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(30) with { EndedAt = Start.AddHours(23) });
        Assert.False(policy.IsBlocked("app", Start.AddHours(25)));
        Assert.Equal(1, policy.TrackedFamilyCount);
        policy.RecordOutcome(Outcome(30) with { EndedAt = Start.AddHours(25) });
        Assert.True(policy.IsBlocked("app", Start.AddHours(25).AddMinutes(39)));
        Assert.False(policy.IsBlocked("app", Start.AddHours(25).AddMinutes(40)));
    }

    [Fact]
    public void CapacityEvictsExpiredStateBeforeStillBlockedStates()
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30) with { FamilyKey = "expired", EndedAt = Start.AddHours(-1) });
        for (var i = 0; i < 255; i++)
            policy.RecordOutcome(Outcome(30) with { FamilyKey = $"active-{i}" });
        Assert.Equal(256, policy.TrackedFamilyCount);
        policy.RecordOutcome(Outcome(30) with { FamilyKey = "overflow" });
        Assert.Equal(256, policy.TrackedFamilyCount);
        Assert.Equal(256, policy.BlockedFamilyKeys(Start, new SustainedReleaseTracker()).Count);
        Assert.True(policy.IsBlocked("active-0", Start));
        policy.RecordOutcome(Outcome(50) with { FamilyKey = "active-0" });
        policy.RecordOutcome(Outcome(30) with { FamilyKey = "expired" });
        Assert.True(policy.IsBlocked("expired", Start.AddMinutes(9)));
        Assert.False(policy.IsBlocked("expired", Start.AddMinutes(10)));
    }

    [Fact]
    public void CapacityEvictsEarliestDeadlineRatherThanOldestInsertedState()
    {
        var policy = new ReleasePacingPolicy();
        for (var i = 0; i < 6; i++)
            policy.RecordOutcome(Outcome(30) with { FamilyKey = "long-block" });
        for (var i = 0; i < 255; i++)
            policy.RecordOutcome(Outcome(30) with { FamilyKey = $"short-{i}", EndedAt = Start.AddSeconds(i) });
        policy.RecordOutcome(Outcome(30) with { FamilyKey = "overflow", EndedAt = Start.AddMinutes(5) });
        Assert.Equal(256, policy.TrackedFamilyCount);
        Assert.True(policy.IsBlocked("long-block", Start.AddMinutes(5)));
        Assert.False(policy.IsBlocked("short-0", Start.AddMinutes(5)));
        Assert.True(policy.IsBlocked("short-1", Start.AddMinutes(5)));
        Assert.True(policy.IsBlocked("overflow", Start.AddMinutes(5)));
    }

    [Fact]
    public void ExportedPacingSurvivesARestart()
    {
        var policy = new ReleasePacingPolicy();
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(30));
        policy.RecordOutcome(Outcome(30) with { FamilyKey = "other", EndedAt = Start.AddHours(-30) });

        var restarted = new ReleasePacingPolicy();
        restarted.Import(policy.Export(), Start.AddMinutes(5));

        Assert.Equal(1, restarted.TrackedFamilyCount);
        Assert.True(restarted.IsBlocked("APP", Start.AddMinutes(20).AddTicks(-1)));
        Assert.False(restarted.IsBlocked("app", Start.AddMinutes(20)));
        restarted.RecordOutcome(Outcome(30) with { EndedAt = Start.AddMinutes(30) });
        Assert.True(restarted.IsBlocked("app", Start.AddMinutes(69)));
        Assert.False(restarted.IsBlocked("app", Start.AddMinutes(70)));
    }

    [Fact]
    public void ImportClampsCorruptIntervalsAndDeadlines()
    {
        var policy = new ReleasePacingPolicy();
        policy.Import([
            new ReleasePacingState("app", TimeSpan.FromDays(30), Start.AddDays(30), Start),
            new ReleasePacingState("future", TimeSpan.FromMinutes(10), Start.AddDays(2), Start.AddDays(1)),
            new ReleasePacingState("", TimeSpan.FromMinutes(10), Start.AddMinutes(10), Start)
        ], Start);

        Assert.Equal(1, policy.TrackedFamilyCount);
        Assert.True(policy.IsBlocked("app", Start + ReleasePacingPolicy.MaximumInterval - TimeSpan.FromTicks(1)));
        Assert.False(policy.IsBlocked("app", Start + ReleasePacingPolicy.MaximumInterval));
    }

    [Fact]
    public void RestoredTrackedTrimKeepsTheRegrowHoldAfterARestart()
    {
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(1000), [10001], 100, 900, null, Start);
        tracker.Observe([Family(400)], Start.AddMinutes(2));
        var saved = tracker.ExportPending();

        var policy = new ReleasePacingPolicy();
        var restarted = new SustainedReleaseTracker();
        restarted.RestorePending(saved, Start.AddMinutes(3));
        Assert.Contains("app", policy.BlockedFamilyKeys(Start.AddMinutes(3), restarted));
        restarted.Observe([Family(700)], Start.AddMinutes(4));
        Assert.Contains("app", policy.BlockedFamilyKeys(Start.AddMinutes(4), restarted));
        restarted.Observe([Family(1001)], Start.AddMinutes(5));
        Assert.Empty(policy.BlockedFamilyKeys(Start.AddMinutes(5), restarted));

        restarted.Observe([Family(950)], Start.AddMinutes(15));
        var outcome = Assert.Single(restarted.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.Horizon, outcome.EndReason);
        Assert.Equal(900, outcome.ReleasedBytes);
        Assert.Equal(50, outcome.SustainedReleasedBytes);
        policy.RecordOutcome(outcome);
        Assert.True(policy.IsBlocked("app", Start.AddMinutes(24)));
    }

    [Fact]
    public void RestoreDropsTrimsPastTheHorizonAndTrimsOfExitedProcesses()
    {
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(1000), [10001], 100, 900, null, Start);
        var saved = tracker.ExportPending();

        var late = new SustainedReleaseTracker();
        late.RestorePending(saved, Start + SustainedReleaseTracker.Horizon);
        Assert.Empty(late.TrackingFamilyKeys());

        var reused = new SustainedReleaseTracker();
        reused.RestorePending(saved, Start.AddMinutes(1));
        var newProcess = Family(100) with { Processes = [Family(100).Processes[0] with { StartTimeFileTimeUtc = 999 }] };
        reused.Observe([newProcess], Start.AddMinutes(2));
        Assert.Equal(SustainedReleaseEndReason.ProcessesExited, Assert.Single(reused.DrainCompleted()).EndReason);
        Assert.Empty(new ReleasePacingPolicy().BlockedFamilyKeys(Start.AddMinutes(2), reused));
    }

    private static readonly OptimizationSettings Settings = OptimizationSettings.For(OptimizationProfile.Turbo) with
    {
        IgnoreMemoryPressureThreshold = true,
        VisibleWindowIdleDelay = TimeSpan.Zero
    };

    private static OptimizationPlan Plan(ProcessFamilySnapshot family, bool manual = false,
        IReadOnlySet<string>? pacing = null, IReadOnlyDictionary<int, CandidateIdleReadiness>? readiness = null,
        DateTimeOffset? now = null, bool quiet = false, bool unattended = false) => new OptimizationPlanner().CreatePlan(
            new MemorySnapshot(16UL * 1024 * 1024 * 1024, 1UL * 1024 * 1024 * 1024, 94), [family], Settings,
            new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), now ?? Start, manual,
            candidateIdleReadiness: readiness, enforceUnattendedSafety: unattended,
            releasePacingFamilies: pacing, enforceWindowlessQuietPeriod: quiet);

    private static ProcessFamilySnapshot Family(long bytes) => new("app", "app", @"F:\Apps\App",
        [new ProcessSnapshot(10001, "app", @"F:\Apps\App\app.exe", null, bytes, 0, 0, false, false, true, 90,
            StartTimeFileTimeUtc: 100)]);

    private static SustainedReleaseOutcome Outcome(long retained) => new(
        "app", null, Start.AddMinutes(-15), Start, SustainedReleaseEndReason.Horizon, 100, 100, null,
        200 - retained, 200, retained, 100 - retained, null, 0, 1, null, false, 0);
}
