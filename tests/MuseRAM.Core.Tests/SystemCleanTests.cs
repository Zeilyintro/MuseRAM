using MuseRAM.Core;

namespace MuseRAM.Core.Tests;

public sealed class SystemCleanTests
{
    private const long Mb = 1024 * 1024;
    private const long Gb = 1024 * Mb;
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly SystemCleanReadings Plenty = new(400 * Mb, 200 * Mb, 54 * Mb, 5 * Gb, 700 * Mb, 2 * Mb, 300 * Mb, 16 * Gb);

    private static SystemCleanDecision Decide(SystemCleanItems item, SystemCleanReadings readings, SystemCleanHistory? history = null,
        SystemCleanTrigger trigger = SystemCleanTrigger.Automatic, bool pressure = true, SystemCleanRules? rules = null) =>
        SystemCleanPolicy.Decide(item, trigger, readings, history ?? new(item), pressure, Now, rules ?? SystemCleanRules.Default);

    private static DateTimeOffset? CooldownEnd(SystemCleanHistory history) => SystemCleanPolicy.CooldownEnd(history, Now, SystemCleanRules.Default);

    [Fact]
    public void EveryItemIsOrderedOnceAndRunsWhenItsConditionsHold()
    {
        Assert.Equal(SystemCleanPolicy.All, SystemCleanPolicy.Order.Aggregate((a, b) => a | b));
        Assert.Equal(7, SystemCleanPolicy.Order.Count);
        foreach (var item in SystemCleanPolicy.Order) Assert.Equal(SystemCleanDecision.Run, Decide(item, Plenty));
    }

    [Theory]
    [InlineData(SystemCleanItems.FileCache, 99, SystemCleanDecision.BelowThreshold)]
    [InlineData(SystemCleanItems.FileCache, 100, SystemCleanDecision.Run)]
    [InlineData(SystemCleanItems.LowPriorityStandby, 31, SystemCleanDecision.BelowThreshold)]
    [InlineData(SystemCleanItems.LowPriorityStandby, 32, SystemCleanDecision.Run)]
    [InlineData(SystemCleanItems.ModifiedPages, 511, SystemCleanDecision.BelowThreshold)]
    [InlineData(SystemCleanItems.ModifiedPages, 512, SystemCleanDecision.Run)]
    [InlineData(SystemCleanItems.ModifiedPages, 0, SystemCleanDecision.NothingToClean)]
    public void SizeDecidesOnlyWhereItSaysSomething(SystemCleanItems item, long megabytes, SystemCleanDecision expected) =>
        Assert.Equal(expected, Decide(item, Plenty with { FileCache = megabytes * Mb, LowPriorityStandby = megabytes * Mb, Modified = megabytes * Mb }));

    [Fact]
    public void WholeStandbyNeedsLittleFreeMemoryAndALargeCache()
    {
        Assert.Equal(SystemCleanDecision.EnoughFree, Decide(SystemCleanItems.AllStandby, Plenty with { Free = 512 * Mb }));
        Assert.Equal(SystemCleanDecision.BelowThreshold, Decide(SystemCleanItems.AllStandby, Plenty with { Standby = 4 * Gb - 1 }));
        Assert.Equal(SystemCleanDecision.Unavailable, Decide(SystemCleanItems.AllStandby, Plenty with { Free = null }));
    }

    [Fact]
    public void AutomaticWaitsForPressureExceptForCombining()
    {
        foreach (var item in SystemCleanPolicy.Order)
        {
            Assert.Equal(item == SystemCleanItems.CombinePages ? SystemCleanDecision.Run : SystemCleanDecision.WaitingForPressure, Decide(item, Plenty, pressure: false));
            Assert.Equal(SystemCleanDecision.Run, Decide(item, Plenty, trigger: SystemCleanTrigger.ScheduledGlobalReclaim, pressure: false));
        }
    }

    [Fact]
    public void ManualReclaimSkipsOnlyWhatIsEmptyOrUnreadable()
    {
        var small = new SystemCleanReadings(Mb, 0, null, Gb, Mb, null, 8 * Gb, 16 * Gb);
        SystemCleanDecision Manual(SystemCleanItems item) => Decide(item, small,
            new SystemCleanHistory(item).Ran(Now.AddSeconds(-5), true, 0), SystemCleanTrigger.ManualGlobalReclaim);
        Assert.Equal(SystemCleanDecision.Run, Manual(SystemCleanItems.FileCache));
        Assert.Equal(SystemCleanDecision.NothingToClean, Manual(SystemCleanItems.LowPriorityStandby));
        Assert.Equal(SystemCleanDecision.Run, Manual(SystemCleanItems.Registry));
        Assert.Equal(SystemCleanDecision.Run, Manual(SystemCleanItems.CombinePages));
        Assert.Equal(SystemCleanDecision.Run, Manual(SystemCleanItems.AllStandby));
        Assert.Equal(SystemCleanDecision.Unavailable, Manual(SystemCleanItems.ModifiedFileCache));
    }

    [Fact]
    public void RegistryRunsOnceADayUnlessSetOtherwise()
    {
        var ran = new SystemCleanHistory(SystemCleanItems.Registry).Ran(Now.AddMinutes(-61), true, null).Measured(Mb);
        Assert.Equal(SystemCleanDecision.CoolingDown, Decide(SystemCleanItems.Registry, Plenty, ran));
        Assert.Equal(Now.AddMinutes(-61).AddHours(24), CooldownEnd(ran));
        Assert.Equal(SystemCleanDecision.Run, Decide(SystemCleanItems.Registry, Plenty, ran, rules: new() { RegistryMinutes = 60 }));
    }

    [Fact]
    public void AFileCacheThatFillsUpAgainAtOnceWaitsLonger()
    {
        var history = new SystemCleanHistory(SystemCleanItems.FileCache);
        foreach (var minutes in new[] { 10, 15, 15 })
        {
            history = history.Ran(Now, true, 700 * Mb).Retained(300 * Mb);
            Assert.Equal(Now.AddMinutes(minutes), CooldownEnd(history));
            Assert.Equal(SystemCleanDecision.LowYield, Decide(SystemCleanItems.FileCache, Plenty, history));
        }
        // The next run alone does not forget it; staying clean does.
        history = history.Ran(Now, true, 700 * Mb);
        Assert.Equal(Now.AddMinutes(15), CooldownEnd(history));
        Assert.Equal(Now.AddMinutes(5), CooldownEnd(history.Retained(600 * Mb)));
    }

    [Fact]
    public void AdjustedRulesDecideAndStayWithinTheirLimits()
    {
        var rules = new SystemCleanRules { FileCacheMegabytes = 500, AllStandbyFreeBelowMegabytes = 256, CombinePagesMinutes = 60 };
        Assert.Equal(SystemCleanDecision.BelowThreshold, Decide(SystemCleanItems.FileCache, Plenty, rules: rules));
        Assert.Equal(SystemCleanDecision.EnoughFree, Decide(SystemCleanItems.AllStandby, Plenty, rules: rules));
        Assert.Equal(TimeSpan.FromHours(4), SystemCleanPolicy.Interval(SystemCleanItems.CombinePages, 2, rules));
        Assert.Equal(TimeSpan.FromHours(4), SystemCleanPolicy.Interval(SystemCleanItems.CombinePages, 9, rules));

        Assert.Equal(SystemCleanRules.Default, SystemCleanRules.Default.Normalize());
        var wild = SystemCleanPolicy.Order.Aggregate(SystemCleanRules.Default, (all, item) => all.WithMinutes(item, 0).WithMegabytes(item, int.MaxValue)).Normalize();
        foreach (var item in SystemCleanPolicy.Order)
        {
            var minutes = SystemCleanRules.MinutesRange(item);
            Assert.Equal(minutes.Minimum, wild.Minutes(item));
            // Every default sits on a step of its slider.
            Assert.Equal(0, (minutes.Default - minutes.Minimum) % minutes.Step);
            if (SystemCleanRules.MegabytesRange(item) is not { } size) { Assert.Null(wild.Megabytes(item)); continue; }
            Assert.Equal(size.Maximum, wild.Megabytes(item));
            Assert.Equal(0, (size.Default - size.Minimum) % size.Step);
        }
    }

    [Fact]
    public void OnlyItemsWithoutALargeDrawbackAreSuggested() => Assert.Equal(
        SystemCleanItems.FileCache | SystemCleanItems.LowPriorityStandby | SystemCleanItems.Registry | SystemCleanItems.CombinePages,
        SystemCleanPolicy.Recommended);

    [Fact]
    public void CombiningBacksOffToFourHoursAndRecovers()
    {
        var history = new SystemCleanHistory(SystemCleanItems.CombinePages);
        foreach (var minutes in new[] { 60, 120, 240, 240, 240 })
        {
            history = history.Ran(Now, true, 10 * Mb);
            Assert.Equal(Now.AddMinutes(minutes), CooldownEnd(history));
        }
        history = history.Ran(Now, true, 300 * Mb);
        Assert.Equal(Now.AddMinutes(30), CooldownEnd(history));
    }

    [Fact]
    public void ClockSetBackDoesNotBlockAndTotalsRestartEachDay()
    {
        Assert.Null(CooldownEnd(new SystemCleanHistory(SystemCleanItems.FileCache).Ran(Now.AddHours(3), true, 1)));
        var history = new SystemCleanHistory(SystemCleanItems.FileCache).Ran(Now, true, 100 * Mb).Ran(Now.AddMinutes(10), true, 50 * Mb);
        Assert.Equal((150 * Mb, 2), (history.DayBytes, history.DayCount));
        history = history.Ran(Now.AddDays(1), false, null);
        Assert.Equal((0L, 1, true), (history.DayBytes, history.DayCount, history.LastFailed));
    }

    [Fact]
    public void RecentResultsKeepTheLatestTwelveKnownOnes()
    {
        var history = new SystemCleanHistory(SystemCleanItems.FileCache).Ran(Now, false, null);
        Assert.Null(history.Recent);
        for (var run = 1; run <= 14; run++) history = history.Ran(Now, true, run);
        Assert.Equal(Enumerable.Range(3, 12).Select(run => (long)run), history.Recent!);
    }

    [Fact]
    public void ReadingsComeFromWindowsWithoutChangingAnything()
    {
        var readings = new SystemCleaner().Read(16 * Gb, null);
        Assert.True(readings.FileCache > 0);
        Assert.True(readings.DirtyFileCache is null or >= 0);
        // The lists need elevation; both or neither are readable.
        Assert.Equal(readings.Standby is null, readings.LowPriorityStandby is null);
        if (readings.Standby is { } standby) Assert.InRange(readings.LowPriorityStandby!.Value, 0, standby);
    }
}
