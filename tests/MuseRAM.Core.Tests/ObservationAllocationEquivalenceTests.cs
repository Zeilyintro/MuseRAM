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
}
