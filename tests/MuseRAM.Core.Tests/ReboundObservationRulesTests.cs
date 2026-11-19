namespace MuseRAM.Core.Tests;

// Rules agreed for the 120 s rebound observation (2026-11-18):
// 1. After the user brings the program back to the foreground the observation no longer counts
//    as a rebound (no backoff, no benefit averages); a crossing that happened earlier still counts.
// 2. An observation where the program was busy on its own for at least half the time does not
//    count, unless it is the third such observation in a row for the same component.
// 3. Long-term backoff measures growth from the formal anchor when one maps to the component.
public sealed class ReboundObservationRulesTests
{
    private const long Mib = 1024L * 1024;

    [Fact]
    public void ForegroundReturnBeforeTheCrossingDoesNotTriggerBackoff()
    {
        var tracker = new ApplicationReboundBackoffTracker();
        var now = DateTimeOffset.UtcNow;
        tracker.Begin("app", 500, 100, ReboundBackoffSettings.Default, now, learnOutcome: true);

        tracker.Observe(new[] { Family("app", 150, foreground: true) }, now + TimeSpan.FromSeconds(3));
        tracker.Observe(new[] { Family("app", 500) }, now + TimeSpan.FromSeconds(12));
        tracker.Observe(new[] { Family("app", 500) }, now + ReboundBackoffSettings.Default.LateWindow);

        Assert.False(tracker.IsBlocked("app", now + ReboundBackoffSettings.Default.LateWindow));
        Assert.Empty(tracker.LearningRecords);
        Assert.Single(tracker.DrainCompletedOutcomes());
    }

    [Fact]
    public void CrossingBeforeTheForegroundReturnStillTriggersBackoff()
    {
        var tracker = new ApplicationReboundBackoffTracker();
        var now = DateTimeOffset.UtcNow;
        tracker.Begin("app", 500, 100, ReboundBackoffSettings.Default, now, learnOutcome: true);

        tracker.Observe(new[] { Family("app", 500) }, now + TimeSpan.FromSeconds(12));
        tracker.Observe(new[] { Family("app", 500, foreground: true) }, now + TimeSpan.FromSeconds(20));

        Assert.True(tracker.IsBlocked("app", now + TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void BusyObservationsCountOnlyFromTheThirdInARow()
    {
        var tracker = new ApplicationReboundBackoffTracker();
        var now = DateTimeOffset.UtcNow;

        for (var pass = 0; pass < 3; pass++)
        {
            var started = now + TimeSpan.FromHours(pass * 2);
            RunObservation(tracker, started, cpuPercent: 20, reboundTo: 500);
            var blocked = tracker.IsBlocked("app", started + ReboundBackoffSettings.Default.LateWindow);
            if (pass < 2) Assert.False(blocked);
            else Assert.True(blocked);
        }
    }

    [Fact]
    public void AQuietObservationResetsTheBusyStreak()
    {
        var tracker = new ApplicationReboundBackoffTracker();
        var now = DateTimeOffset.UtcNow;

        RunObservation(tracker, now, cpuPercent: 20, reboundTo: 500);
        RunObservation(tracker, now + TimeSpan.FromHours(2), cpuPercent: 20, reboundTo: 500);
        RunObservation(tracker, now + TimeSpan.FromHours(4), cpuPercent: 0, reboundTo: 120);
        var third = now + TimeSpan.FromHours(6);
        RunObservation(tracker, third, cpuPercent: 20, reboundTo: 500);

        Assert.False(tracker.IsBlocked("app", third + ReboundBackoffSettings.Default.LateWindow));
    }

    [Fact]
    public void BusyObservationDoesNotMoveTheBenefitAverages()
    {
        var tracker = new ApplicationReboundBackoffTracker();
        var now = DateTimeOffset.UtcNow;
        RunObservation(tracker, now, cpuPercent: 0, reboundTo: 150);
        var first = Assert.Single(tracker.LearningRecords);

        RunObservation(tracker, now + TimeSpan.FromHours(2), cpuPercent: 20, reboundTo: 450);

        var record = Assert.Single(tracker.LearningRecords);
        Assert.Equal(first.ValidSampleCount, record.ValidSampleCount);
        Assert.Equal(first.AverageReboundPercent, record.AverageReboundPercent);
    }

    [Fact]
    public void LongTermBackoffMeasuresGrowthFromTheFormalAnchor()
    {
        var now = DateTimeOffset.UtcNow;
        var anchor = new ApplicationStableLearningRecord("app", new[] { 100 * Mib }, now.AddHours(-1), "launch-0")
        {
            ComponentKeys = new[] { "app" },
            ModelVersion = StableStateSuppressionPolicy.NaturalStableStateModelVersion,
            StableSamples = new[]
            {
                new ApplicationStableSample(100 * Mib, now.AddHours(-1), "launch-0", "history", 1, PendingHigh: false)
            },
            AnchorGeneration = 1,
            AnchorGenerationBaselineBytes = 100 * Mib,
            LastStableLaunchSampleCount = 1
        };

        var withAnchor = new ApplicationReboundBackoffTracker(familyStableLearningRecords: new[] { anchor });
        var withoutAnchor = new ApplicationReboundBackoffTracker();
        var enteredAt = EnterLongTermBackoff(withAnchor, now);
        EnterLongTermBackoff(withoutAnchor, now);

        Assert.Equal(100 * Mib, Assert.Single(withAnchor.CaptureProgress(enteredAt)).LongTermBaselineWorkingSetBytes);
        Assert.Equal(500 * Mib, Assert.Single(withoutAnchor.CaptureProgress(enteredAt)).LongTermBaselineWorkingSetBytes);
    }

    [Fact]
    public void AnchorThatCoversSeveralComponentsIsNotUsedForOneOfThem()
    {
        var now = DateTimeOffset.UtcNow;
        var sharedAnchor = new ApplicationStableLearningRecord("app", new[] { 100 * Mib }, now.AddHours(-1), "launch-0")
        {
            ComponentKeys = new[] { "app", "app|component:helper" },
            ModelVersion = StableStateSuppressionPolicy.NaturalStableStateModelVersion,
            StableSamples = new[]
            {
                new ApplicationStableSample(100 * Mib, now.AddHours(-1), "launch-0", "history", 1, PendingHigh: false)
            },
            AnchorGeneration = 1,
            AnchorGenerationBaselineBytes = 100 * Mib,
            LastStableLaunchSignature = "launch-0"
        };
        var tracker = new ApplicationReboundBackoffTracker(familyStableLearningRecords: new[] { sharedAnchor });

        var enteredAt = EnterLongTermBackoff(tracker, now);

        Assert.Equal(500 * Mib, Assert.Single(tracker.CaptureProgress(enteredAt)).LongTermBaselineWorkingSetBytes);
    }

    private static void RunObservation(
        ApplicationReboundBackoffTracker tracker,
        DateTimeOffset started,
        double cpuPercent,
        long reboundTo)
    {
        tracker.Begin("app", 500, 100, ReboundBackoffSettings.Default, started, learnOutcome: true);
        tracker.Observe(new[] { Family("app", 150, cpuPercent: cpuPercent) }, started + TimeSpan.FromSeconds(3));
        tracker.Observe(new[] { Family("app", reboundTo, cpuPercent: cpuPercent) }, started + TimeSpan.FromSeconds(12));
        tracker.Observe(new[] { Family("app", reboundTo, cpuPercent: cpuPercent) }, started + ReboundBackoffSettings.Default.LateWindow);
    }

    private static DateTimeOffset EnterLongTermBackoff(ApplicationReboundBackoffTracker tracker, DateTimeOffset now)
    {
        DateTimeOffset detectedAt = default;
        for (var pass = 0; pass < 3; pass++)
        {
            var started = now + TimeSpan.FromHours(pass * 2);
            detectedAt = started + TimeSpan.FromSeconds(12);
            tracker.Begin("app", 500 * Mib, 100 * Mib, ReboundBackoffSettings.Default, started);
            tracker.Observe(new[] { Family("app", 500 * Mib) }, detectedAt);
            tracker.Observe(new[] { Family("app", 500 * Mib) }, started + ReboundBackoffSettings.Default.LateWindow);
        }
        return detectedAt;
    }

    private static ProcessFamilySnapshot Family(
        string key,
        long workingSet,
        bool foreground = false,
        double cpuPercent = 0) => new(
        key,
        key,
        null,
        new[]
        {
            new ProcessSnapshot(1, key, null, null, workingSet, cpuPercent, 0, foreground, false, true, 90)
        });
}
