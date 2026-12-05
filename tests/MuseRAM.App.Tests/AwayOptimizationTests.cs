using MuseRAM.App;

namespace MuseRAM.App.Tests;

public sealed class AwayOptimizationTests
{
    private static UserPresenceSnapshot Away => new(TimeSpan.FromMinutes(10), false, false);

    private static AwayOptimizationEvaluation Evaluate(
        UserPresenceSnapshot presence, AwayEpisodeTracker? tracker = null,
        bool memoryPressure = false, bool canRunUnattended = true) =>
        LongIdleOptimizationPolicy.Evaluate(
            presence, 10, memoryPressure, canRunUnattended, tracker?.AlreadyOptimizedThisAway ?? false);

    [Theory]
    [InlineData(599, AwayOptimizationEvaluation.Present)]
    [InlineData(600, AwayOptimizationEvaluation.Due)]
    public void InputIdleThresholdIsInclusive(int seconds, AwayOptimizationEvaluation expected) =>
        Assert.Equal(expected, Evaluate(Away with { InputIdle = TimeSpan.FromSeconds(seconds) }));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void VideoAndPresentationIndependentlyBlock(bool displayRequired, bool fullScreen) =>
        Assert.Equal(AwayOptimizationEvaluation.Presentation, Evaluate(
            Away with { DisplayRequired = displayRequired, FullScreenOrPresentation = fullScreen }));

    [Fact]
    public void MemoryPressureBlocks() =>
        Assert.Equal(AwayOptimizationEvaluation.MemoryPressure, Evaluate(Away, memoryPressure: true));

    [Fact]
    public void UnattendedSafetyBlocks() =>
        Assert.Equal(AwayOptimizationEvaluation.Cooldown, Evaluate(Away, canRunUnattended: false));

    [Theory]
    [InlineData(0, 5)]
    [InlineData(4, 5)]
    [InlineData(10, 10)]
    [InlineData(60, 60)]
    [InlineData(180, 60)]
    public void MinutesAreNormalized(int value, int expected) =>
        Assert.Equal(expected, LongIdleOptimizationPolicy.NormalizeMinutes(value));

    [Fact]
    public void DefaultsAreTenMinutesAndDisabled()
    {
        Assert.Equal(10, LongIdleOptimizationPolicy.DefaultMinutes);
        Assert.Equal(10, new LocalSettings().LongIdleOptimizationMinutes);
        Assert.False(new LocalSettings().LongIdleOptimizationEnabled);
    }

    [Fact]
    public void EmptyOrSkippedRoundCanRetryButSuccessCompletesTheEpisode()
    {
        var tracker = new AwayEpisodeTracker();
        tracker.Observe(Away, 10);
        var episodeId = tracker.EpisodeId;
        var now = DateTimeOffset.UtcNow;
        tracker.RecordOptimization(episodeId, 0); // No candidates, all skipped or all failed.
        tracker.Observe(Away with { InputIdle = TimeSpan.FromSeconds(630) }, 10);
        Assert.Equal(AwayOptimizationEvaluation.Due, Evaluate(Away, tracker));
        Assert.False(LongIdleOptimizationPolicy.CanEvaluate(now, now.AddSeconds(29)));
        Assert.True(LongIdleOptimizationPolicy.CanEvaluate(now, now.AddSeconds(30)));
        tracker.RecordOptimization(episodeId, 1);
        Assert.Equal(AwayOptimizationEvaluation.DoneThisAway, Evaluate(Away, tracker));
        tracker.Observe(Away with { InputIdle = TimeSpan.FromHours(3) }, 10);
        Assert.Equal(AwayOptimizationEvaluation.DoneThisAway, Evaluate(Away, tracker));
    }

    [Fact]
    public void ReturnResetsAndTheNextAbsenceCanRun()
    {
        var tracker = new AwayEpisodeTracker();
        tracker.Observe(Away, 10);
        var previousEpisode = tracker.EpisodeId;
        tracker.RecordOptimization(previousEpisode, 1);
        var returned = Away with { InputIdle = TimeSpan.FromSeconds(599) };
        tracker.Observe(returned, 10);
        Assert.False(tracker.AlreadyOptimizedThisAway);
        Assert.Equal(AwayOptimizationEvaluation.Present, Evaluate(returned, tracker));
        tracker.Observe(Away, 10);
        Assert.Equal(AwayOptimizationEvaluation.Due, Evaluate(Away, tracker));
        tracker.RecordOptimization(previousEpisode, 1);
        Assert.False(tracker.AlreadyOptimizedThisAway); // An older async round cannot complete the new episode.
        tracker.RecordOptimization(tracker.EpisodeId, 1);
        Assert.True(tracker.AlreadyOptimizedThisAway);
    }

    [Fact]
    public void FailedObservationDoesNotResetAnAlreadyCompletedEpisode()
    {
        var tracker = new AwayEpisodeTracker();
        tracker.Observe(Away, 10);
        tracker.RecordOptimization(tracker.EpisodeId, 1);
        tracker.Observe(UserPresenceSnapshot.Unavailable, 10);
        Assert.True(tracker.AlreadyOptimizedThisAway);
        Assert.Equal(AwayOptimizationEvaluation.Present, Evaluate(UserPresenceSnapshot.Unavailable, tracker));
        tracker.Observe(Away, 10);
        Assert.Equal(AwayOptimizationEvaluation.DoneThisAway, Evaluate(Away, tracker));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void EveryQueryFailureOrExceptionProhibitsOptimization(int failingCall, bool throws)
    {
        T? Query<T>(int call, T value) where T : struct => call != failingCall
            ? value
            : throws ? throw new InvalidOperationException("Query failed") : null;
        var reader = new UserPresence(
            () => Query(0, 0u), () => Query(1, 1u), () => Query(2, 1),
            () => Query(3, 600_000u)!.Value);
        var presence = reader.Read();
        Assert.False(presence.IsReliable);
        Assert.Equal(AwayOptimizationEvaluation.Present, Evaluate(presence));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void NotificationStatesMapToPresentation(int state, bool blocks)
    {
        var presence = new UserPresence(() => 0, () => 1, () => state, () => 600_000).Read();
        Assert.True(presence.IsReliable);
        Assert.Equal(blocks, presence.FullScreenOrPresentation);
        Assert.Equal(blocks ? AwayOptimizationEvaluation.Presentation : AwayOptimizationEvaluation.Due,
            Evaluate(presence));
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    [InlineData(3u, true)]
    public void OnlyDisplayRequiredExecutionBitBlocks(uint state, bool blocks)
    {
        var presence = new UserPresence(() => 0, () => state, () => 1, () => 600_000).Read();
        Assert.Equal(blocks, presence.DisplayRequired);
        Assert.Equal(blocks ? AwayOptimizationEvaluation.Presentation : AwayOptimizationEvaluation.Due,
            Evaluate(presence));
    }

    [Fact]
    public void InputIdleUsesUnsignedTickCountWraparound()
    {
        var presence = new UserPresence(
            () => unchecked(100u - 600_000u), () => 1, () => 1, () => 100).Read();
        Assert.Equal(TimeSpan.FromMinutes(10), presence.InputIdle);
        Assert.Equal(AwayOptimizationEvaluation.Due, Evaluate(presence));
    }
}
