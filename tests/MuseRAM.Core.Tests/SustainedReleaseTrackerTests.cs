using MuseRAM.Core;

namespace MuseRAM.Core.Tests;

public sealed class SustainedReleaseTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HorizonWithoutRegrowthRetainsAllReleaseAndFirst120SecondSample()
    {
        var tracker = Begin();
        tracker.Observe([Family(100)], Start.AddSeconds(119));
        tracker.Observe([Family(100)], Start.AddSeconds(121));
        tracker.Observe([Family(100)], Start.AddMinutes(15));

        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.Horizon, outcome.EndReason);
        Assert.Equal(200, outcome.SustainedReleasedBytes);
        Assert.Equal(100, outcome.WorkingSetAt120SecondsBytes);
        Assert.Equal(100, outcome.MaxWorkingSetBytes);
        Assert.Equal(3, outcome.SampleCount);
        Assert.Empty(tracker.DrainCompleted());
    }

    [Fact]
    public void NextTrimAfterFullBackgroundRegrowthRetainsNoRelease()
    {
        var tracker = Begin();
        tracker.Observe([Family(100)], Start.AddSeconds(120));
        tracker.Observe([Family(300)], Start.AddMinutes(3));
        tracker.Begin(Family(300), [1], 100, 200, null, Start.AddMinutes(4));

        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.NextTrim, outcome.EndReason);
        Assert.Equal(300, outcome.EndWorkingSetBytes);
        Assert.Equal(0, outcome.SustainedReleasedBytes);
        Assert.Equal(200, outcome.RegrowthBeforeForegroundBytes);
        Assert.Null(outcome.FirstForegroundReturnSeconds);
    }

    [Fact]
    public void ForegroundReturnFreezesRegrowthAtPreviousSample()
    {
        var tracker = Begin();
        tracker.Observe([Family(120)], Start.AddSeconds(30));
        tracker.Observe([Family(180, foreground: true)], Start.AddSeconds(60));
        tracker.Observe([Family(300, foreground: true)], Start.AddSeconds(120));
        tracker.Observe([Family(300)], Start.AddMinutes(15));

        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(60d, outcome.FirstForegroundReturnSeconds);
        Assert.Equal(20, outcome.RegrowthBeforeForegroundBytes);
        Assert.Equal(2, outcome.ForegroundSampleCount);
        Assert.Equal(0, outcome.SustainedReleasedBytes);
    }

    [Fact]
    public void AllTrimmedProcessesExitUsesLastValidSample()
    {
        var tracker = Begin();
        // An unrelated member of the family must not enter the measured working set.
        tracker.Observe([Family(140) with { Processes = [Process(1, 140), Process(2, 900)] }],
            Start.AddSeconds(30));
        tracker.Observe([Family(900) with { Processes = [Process(2, 900)] }], Start.AddSeconds(60));

        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.ProcessesExited, outcome.EndReason);
        Assert.Equal(140, outcome.EndWorkingSetBytes);
        Assert.Equal(1, outcome.SampleCount);
        Assert.Null(outcome.WorkingSetAt120SecondsBytes);
    }

    [Fact]
    public void RhythmCountsOnlyRecentEntriesAndCapturesTrimMetadata()
    {
        var tracker = new SustainedReleaseTracker();
        foreach (var minutes in new[] { -121, -90, -60, -1 })
        {
            tracker.Observe([Family(300, foreground: true)], Start.AddMinutes(minutes));
            tracker.Observe([Family(300)], Start.AddMinutes(minutes).AddSeconds(10));
        }
        var family = Family(300, lastForegroundAt: Start.AddMinutes(-1));
        tracker.Begin(family, [1], 100, 200, null, Start);
        tracker.Stop(Start.AddSeconds(1));

        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(3, outcome.ForegroundEntriesLast2HoursAtTrim);
        Assert.Equal(60d, outcome.SecondsSinceLastForegroundAtTrim);
        Assert.True(outcome.HadVisibleWindowAtTrim);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveReleaseDoesNotStartTracking(long released)
    {
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(300), [1], 100, released, null, Start);
        tracker.Stop(Start.AddMinutes(15));
        Assert.Empty(tracker.DrainCompleted());
    }

    [Fact]
    public void EmptyProcessIdsDoNotStartTracking()
    {
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(300), [], 100, 200, null, Start);
        tracker.Stop(Start.AddMinutes(15));
        Assert.Empty(tracker.DrainCompleted());
    }

    [Fact]
    public void StopCompletesAllTrackingAndClearsRhythm()
    {
        var tracker = Begin();
        tracker.Begin(Family(300) with { Key = "other" }, [2], 100, 200, null, Start);
        tracker.Observe([Family(120, foreground: true),
            Family(130) with { Key = "other", Processes = [Process(2, 130)] }], Start.AddSeconds(10));
        tracker.Stop(Start.AddSeconds(20));
        var outcomes = tracker.DrainCompleted();
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, outcome => Assert.Equal(SustainedReleaseEndReason.Stopped, outcome.EndReason));
        tracker.Stop(Start.AddSeconds(21));
        Assert.Empty(tracker.DrainCompleted());

        tracker.Begin(Family(300), [1], 100, 200, null, Start.AddSeconds(30));
        tracker.Stop(Start.AddSeconds(40));
        var restarted = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(0, restarted.ForegroundEntriesLast2HoursAtTrim);
        Assert.Null(restarted.SecondsSinceLastForegroundAtTrim);
        Assert.Null(restarted.FirstForegroundReturnSeconds);
    }

    [Fact]
    public void NextTrimUsesExplicitPreviousWorkingSetAndPreservesContext()
    {
        var context = new OptimizationRunContext("test", OptimizationProfile.Turbo,
            OptimizationTriggerKind.Manual, "test");
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(300), [1], 100, 200, context, Start);
        tracker.Observe([Family(120)], Start.AddSeconds(30));
        tracker.Begin(Family(280), [2], 90, 190, null, Start.AddSeconds(60),
            workingSetBeforeTrimBytesForPrevious: 280);

        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.NextTrim, outcome.EndReason);
        Assert.Equal(280, outcome.EndWorkingSetBytes);
        Assert.Equal(280, outcome.MaxWorkingSetBytes);
        Assert.Equal(20, outcome.SustainedReleasedBytes);
        Assert.Equal(180, outcome.RegrowthBeforeForegroundBytes);
        Assert.Same(context, outcome.RunContext);
        Assert.Null(outcome.WorkingSetAt120SecondsBytes);
    }

    [Fact]
    public void RhythmCapsAt64AndDoesNotCountConsecutiveForegroundSamples()
    {
        var tracker = new SustainedReleaseTracker();
        for (var i = 0; i < 70; i++)
        {
            var now = Start.AddSeconds(i * 3 - 210);
            tracker.Observe([Family(300, foreground: true)], now);
            tracker.Observe([Family(300, foreground: true)], now.AddSeconds(1));
            tracker.Observe([], now.AddSeconds(2));
        }
        tracker.Begin(Family(300), [1], 100, 200, null, Start);
        tracker.Stop(Start);
        Assert.Equal(64, Assert.Single(tracker.DrainCompleted()).ForegroundEntriesLast2HoursAtTrim);
    }

    [Fact]
    public void ReusedPidEndsTrackingWithoutCountingReplacementSample()
    {
        var tracker = new SustainedReleaseTracker();
        var original = Family(300) with
        {
            Processes = [Process(1, 300) with { StartTimeFileTimeUtc = 100 }]
        };
        tracker.Begin(original, [1], 100, 200, null, Start);
        tracker.Observe([original with
        {
            Processes = [original.Processes[0] with { WorkingSetBytes = 140 }]
        }], Start.AddSeconds(30));
        Assert.Equal(0.8d, tracker.CurrentRetentionRatio("app"));

        tracker.Observe([original with
        {
            Processes = [original.Processes[0] with { StartTimeFileTimeUtc = 200, WorkingSetBytes = 900 }]
        }], Start.AddSeconds(60));

        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.ProcessesExited, outcome.EndReason);
        Assert.Equal(140, outcome.EndWorkingSetBytes);
        Assert.Equal(140, outcome.MaxWorkingSetBytes);
        Assert.Equal(160, outcome.SustainedReleasedBytes);
        Assert.Equal(1, outcome.SampleCount);
        Assert.Null(tracker.CurrentRetentionRatio("app"));
        Assert.Empty(tracker.TrackingFamilyKeys());
    }

    [Fact]
    public void ReusedPidIsExcludedWhileOtherTrimmedProcessRemains()
    {
        var tracker = new SustainedReleaseTracker();
        var original = Family(300) with
        {
            Processes = [Process(1, 150) with { StartTimeFileTimeUtc = 100 },
                Process(2, 150) with { StartTimeFileTimeUtc = 200 }]
        };
        tracker.Begin(original, [1, 2], 100, 200, null, Start);
        tracker.Observe([original with
        {
            Processes = [original.Processes[0] with { StartTimeFileTimeUtc = 300, WorkingSetBytes = 900 },
                original.Processes[1] with { WorkingSetBytes = 140 }]
        }], Start.AddSeconds(30));

        Assert.Equal(0.8d, tracker.CurrentRetentionRatio("app"));
        Assert.Empty(tracker.DrainCompleted());
        tracker.Observe([original with
        {
            Processes = [original.Processes[0] with { StartTimeFileTimeUtc = 300, WorkingSetBytes = 900 }]
        }], Start.AddSeconds(60));
        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.ProcessesExited, outcome.EndReason);
        Assert.Equal(140, outcome.EndWorkingSetBytes);
        Assert.Equal(1, outcome.SampleCount);
    }

    [Fact]
    public void KnownIdentityDoesNotMatchSampleWithMissingStartTime()
    {
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(300) with
        {
            Processes = [Process(1, 300) with { StartTimeFileTimeUtc = 100 }]
        }, [1], 100, 200, null, Start);
        tracker.Observe([Family(900)], Start.AddSeconds(30));
        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.ProcessesExited, outcome.EndReason);
        Assert.Equal(0, outcome.SampleCount);
        Assert.Equal(100, outcome.EndWorkingSetBytes);
        Assert.Null(tracker.CurrentRetentionRatio("app"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownInitialStartTimeFallsBackToPid(bool missingProcessAtBegin)
    {
        var tracker = new SustainedReleaseTracker();
        var family = missingProcessAtBegin ? Family(300) with { Processes = [] } : Family(300);
        tracker.Begin(family, [1], 100, 200, null, Start);
        tracker.Observe([Family(140) with
        {
            Processes = [Process(1, 140) with { StartTimeFileTimeUtc = 200 }]
        }], Start.AddSeconds(30));
        Assert.Equal(0.8d, tracker.CurrentRetentionRatio("app"));
        Assert.Empty(tracker.DrainCompleted());
        tracker.Observe([], Start.AddSeconds(60));
        var outcome = Assert.Single(tracker.DrainCompleted());
        Assert.Equal(SustainedReleaseEndReason.ProcessesExited, outcome.EndReason);
        Assert.Equal(140, outcome.EndWorkingSetBytes);
        Assert.Equal(1, outcome.SampleCount);
    }

    private static SustainedReleaseTracker Begin()
    {
        var tracker = new SustainedReleaseTracker();
        tracker.Begin(Family(300), [1], 100, 200, null, Start);
        return tracker;
    }

    private static ProcessFamilySnapshot Family(long workingSet, bool foreground = false,
        DateTimeOffset? lastForegroundAt = null) =>
        new("app", "App", null, [Process(1, workingSet, foreground, lastForegroundAt)]);

    private static ProcessSnapshot Process(int id, long workingSet, bool foreground = false,
        DateTimeOffset? lastForegroundAt = null) =>
        new(id, "app", null, null, workingSet, 0, 0, foreground, true, true, 100,
            LastForegroundAt: lastForegroundAt);
}
