namespace MuseRAM.Core.Tests;

public sealed class HealthReportTests
{
    private const long Mb = 1024L * 1024;
    private const long Gb = 1024L * Mb;
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateTimeOffset Day = new(2026, 11, 19, 0, 0, 0, Offset);

    [Fact]
    public void SystemProcessQueryReportsPrivateBytesAndHandlesForThisProcess()
    {
        var sampler = new ProcessSampler();
        sampler.Capture();
        var snapshots = sampler.Capture();
        // The sampler skips itself, so check through the raw query instead.
        var query = new SystemProcessQuery();
        var entries = new List<SystemProcessQuery.Entry>();
        Assert.True(query.TryQuery(entries));
        var self = Assert.Single(entries, entry => entry.ProcessId == Environment.ProcessId);
        Assert.True(self.PrivateBytes > 0);
        Assert.True(self.HandleCount > 0);
        Assert.Contains(snapshots, snapshot => snapshot.PrivateBytes > 0 && snapshot.HandleCount > 0);
        // Left out of the snapshots, but its own private working set is kept for the health report.
        Assert.True(sampler.LastSelfPrivateWorkingSetBytes > 0);
    }

    [Fact]
    public void AccumulatorWeighsSamplesByElapsedTimeAndClosesTheHour()
    {
        var accumulator = new HealthAccumulator();
        var start = Day.AddHours(20);
        Assert.Null(accumulator.Observe(start, Memory(80), new[] { Family("app", 100 * Mb, 200 * Mb) }));
        Assert.Null(accumulator.Observe(start.AddSeconds(3), Memory(90), new[] { Family("app", 100 * Mb, 200 * Mb) }));
        // A 10-minute gap (sleep) counts as at most 30 seconds.
        Assert.Null(accumulator.Observe(start.AddMinutes(10), Memory(90), new[] { Family("app", 300 * Mb, 400 * Mb, foreground: true) }));

        var completed = accumulator.Observe(start.AddHours(1), Memory(50), Array.Empty<ProcessFamilySnapshot>());

        Assert.NotNull(completed);
        Assert.Equal(start, completed!.Start);
        Assert.Equal(36, completed.System.CoverageSeconds);
        Assert.Equal(33, completed.System.SecondsAbove85);
        Assert.Equal(33, completed.System.SecondsAbove90);
        Assert.Equal(90, completed.System.PeakLoadPercent);
        var app = Assert.Single(completed.Apps);
        Assert.Equal(30, app.ForegroundSeconds);
        Assert.Equal(6, app.BackgroundSeconds);
        var expectedPrivate = (long)((200d * 6 + 400d * 30) / 36 * Mb);
        Assert.InRange(app.AveragePrivateBytes, expectedPrivate - 1, expectedPrivate + 1);
        Assert.Equal(400 * Mb, app.PeakPrivateBytes);
        Assert.Equal(200 * Mb, app.MainPrivateFirstBytes);
        Assert.Equal(400 * Mb, app.MainPrivateLastBytes);
        Assert.Equal(start.AddHours(1), accumulator.CurrentHourStart);
    }

    [Fact]
    public void SmallQuietFamiliesAreNotRecorded()
    {
        var accumulator = new HealthAccumulator();
        var start = Day.AddHours(9);
        accumulator.Observe(start, Memory(40), new[] { Family("small", 10 * Mb, 10 * Mb), Family("big", 10 * Mb, 80 * Mb) });
        var hour = accumulator.Observe(start.AddHours(1), Memory(40), Array.Empty<ProcessFamilySnapshot>())!;

        Assert.Equal("big", Assert.Single(hour.Apps).Key);
    }

    [Fact]
    public void NewProcessesAreCountedOnlyAfterTheFirstCapture()
    {
        var accumulator = new HealthAccumulator();
        var start = Day.AddHours(9);
        accumulator.Observe(start, Memory(40), new[] { Family("app", 100 * Mb, 100 * Mb, pids: new[] { 1, 2 }) });
        accumulator.Observe(start.AddSeconds(3), Memory(40), new[] { Family("app", 100 * Mb, 100 * Mb, pids: new[] { 1, 2, 3 }) });
        var hour = accumulator.Observe(start.AddHours(1), Memory(40), Array.Empty<ProcessFamilySnapshot>())!;

        Assert.Equal(1, Assert.Single(hour.Apps).NewProcessCount);
    }

    [Fact]
    public void StoreRoundTripsAndMergesPartialHours()
    {
        var directory = TemporaryDirectory();
        try
        {
            var store = new HealthDataStore(directory);
            var start = Day.AddHours(10);
            store.Append(Hour(start, 1200, load: 60, apps: new[] { App("app", 1200, privateBytes: 100 * Mb, mainFirst: 100 * Mb, mainLast: 120 * Mb) }));
            store.Append(Hour(start, 1800, load: 90, apps: new[] { App("app", 1800, privateBytes: 200 * Mb, mainFirst: 120 * Mb, mainLast: 150 * Mb) }));
            store.Append(Hour(start.AddHours(1), 3600, load: 50));

            var hours = store.Load(start.AddHours(2));

            Assert.Equal(2, hours.Count);
            var merged = hours[0];
            Assert.Equal(3000, merged.System.CoverageSeconds);
            Assert.Equal((60d * 1200 + 90 * 1800) / 3000, merged.System.AverageLoadPercent, 3);
            var app = Assert.Single(merged.Apps);
            Assert.Equal(3000, app.CoverageSeconds);
            var expectedPrivate = (long)((100d * 1200 + 200 * 1800) / 3000 * Mb);
            Assert.InRange(app.AveragePrivateBytes, expectedPrivate - 1, expectedPrivate + 1);
            Assert.Equal(100 * Mb, app.MainPrivateFirstBytes);
            Assert.Equal(150 * Mb, app.MainPrivateLastBytes);
            Assert.True(File.Exists(store.FileFor(start)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void StoreSkipsDamagedLinesAndPrunesOldDays()
    {
        var directory = TemporaryDirectory();
        try
        {
            var store = new HealthDataStore(directory);
            var now = Day.AddHours(12);
            store.Append(Hour(Day.AddHours(1), 3600, load: 40));
            File.AppendAllText(store.FileFor(Day), "{not json\n");
            store.Append(Hour(Day.AddDays(-9).AddHours(1), 3600, load: 40));

            Assert.Single(store.Load(now));
            Assert.Equal(1, store.Prune(now));
            Assert.False(File.Exists(store.FileFor(Day.AddDays(-9))));
            Assert.True(File.Exists(store.FileFor(Day)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void SerializedHourIsCompact()
    {
        var apps = Enumerable.Range(0, 30)
            .Select(index => App($@"directory:c:\program files\vendor{index}\app", 3600, privateBytes: 300 * Mb + index))
            .ToArray();
        var line = HealthDataStore.Serialize(Hour(Day.AddHours(5), 3600, load: 70, apps: apps));

        // About 30 apps an hour for 24 hours should stay in the low hundreds of KB a day.
        Assert.InRange(line.Length * 24, 1, 200 * 1024);
        Assert.True(HealthDataStore.TryDeserialize(line, out var hour));
        Assert.Equal(30, hour.Apps.Count);
    }

    [Fact]
    public void ReportSummarisesTightTimeAndTopApps()
    {
        var hours = new List<HealthHour>();
        for (var hour = 0; hour < 24; hour++)
        {
            var tight = hour is >= 20 and <= 22;
            hours.Add(Hour(Day.AddHours(hour), 3600, load: tight ? 92 : 60, above85: tight ? 3600 : 0, commit: tight ? 88 : 50, apps: new[]
            {
                App("big", 3600, privateBytes: 2 * Gb),
                App("mid", 3600, privateBytes: 1 * Gb, foreground: 1800)
            }));
        }

        var report = HealthReportBuilder.Build(hours, Day.AddHours(23).AddMinutes(59), 24);

        Assert.Equal(1, report.DaysWithData);
        Assert.Equal(24, report.CoveredHours, 3);
        Assert.Equal(180, report.MinutesAbove85PerDay, 3);
        Assert.Equal(88, report.PeakCommitPercent);
        Assert.Equal(20, report.BusiestHourOfDay);
        Assert.Equal(new[] { "big", "mid" }, report.TopApps.Select(app => app.Key));
        Assert.Equal(0.5, report.TopApps[1].ForegroundShare, 3);
        Assert.Equal(92, Assert.Single(report.Heat).HourlyLoad[21]);
    }

    [Fact]
    public void HeatGridCoversEveryDayOfTheRangeEvenWithoutRecords()
    {
        var now = Day.AddHours(13).AddMinutes(20);
        var hours = new[]
        {
            Hour(Day.AddHours(12), 3600, load: 88, above85: 1200, apps: new[] { App("big", 3600, privateBytes: 2 * Gb), App("small", 3600, privateBytes: 300 * Mb) })
        };

        var weekly = HealthReportBuilder.Build(hours, now, 168);
        var daily = HealthReportBuilder.Build(hours, now, 24);

        Assert.Equal(7, weekly.Heat.Count);
        Assert.Equal(DateOnly.FromDateTime(Day.Date).AddDays(-6), weekly.Heat[0].Date);
        Assert.All(weekly.Heat.Take(6), day => Assert.All(day.Cells, cell => Assert.Null(cell)));
        var today = weekly.Heat[^1];
        Assert.Equal(14, today.FirstFutureHour);
        var cell = Assert.IsType<HealthHeatCell>(today.Cells[12]);
        Assert.Equal("big", cell.TopAppName);
        Assert.Equal(88, cell.PeakLoadPercent);
        Assert.Equal(7, weekly.DailyTight.Count);
        Assert.Equal(20, weekly.DailyTight[^1].MinutesAbove85, 3);
        // 24 hours from 13:00 reaches back into yesterday: both days get a row.
        Assert.Equal(2, daily.Heat.Count);
    }

    [Fact]
    public void TrendStacksTopConsumersAndFoldsTheRestIntoOther()
    {
        var now = Day.AddHours(3).AddMinutes(10);
        var apps = Enumerable.Range(0, 7)
            .Select(index => App($"app{index}", 3600, privateBytes: (700 - index * 100) * Mb))
            .ToArray();
        var hours = new[]
        {
            Hour(Day.AddHours(1), 3600, load: 70, apps: apps),
            Hour(Day.AddHours(2), 3600, load: 91, above85: 1800, apps: apps),
            // app0 is not running in this hour: its line must break, not drop to zero.
            Hour(Day.AddHours(3), 600, load: 60, apps: apps.Skip(1).Select(app => app with { CoverageSeconds = 600 }).ToArray())
        };

        var report = HealthReportBuilder.Build(hours, now, 24);

        Assert.Equal(24, report.Trend.Hours.Count);
        Assert.Equal(6, report.Trend.Series.Count);
        Assert.Equal(new[] { "app0", "app1", "app2", "app3", "app4" }, report.Trend.Series.Take(5).Select(series => series.Key));
        var other = report.Trend.Series[^1];
        Assert.True(other.IsOther);
        var hourIndex = report.Trend.Hours.ToList().IndexOf(Day.AddHours(2));
        Assert.Equal((200 + 100) * Mb, other.Values[hourIndex]);
        // "Other" lists what it holds in each hour, largest first; unrecorded hours list nothing.
        var held = other.Breakdown[hourIndex]!;
        Assert.Equal(new[] { "app5", "app6" }, held.Largest.Select(app => app.Key));
        Assert.Equal(200 * Mb, held.Largest[0].Bytes);
        Assert.Equal(0, held.RestCount);
        Assert.Null(other.Breakdown[0]);
        Assert.Empty(report.Trend.Series[0].Breakdown);
        Assert.Null(report.Trend.Series[0].Values[hourIndex + 1]);
        Assert.Equal(600 * Mb, report.Trend.Series[1].Values[hourIndex + 1]);
        Assert.Equal(Day.AddHours(2), report.PeakLoadAt);
        Assert.Equal(0.5, report.HoursAbove85, 3);

        var (_, privateBytes, workingSet) = HealthReportBuilder.AppSeries(hours, now, 24, "app1");
        Assert.Equal(600 * Mb, privateBytes[hourIndex]);
        Assert.Equal(300 * Mb, workingSet[hourIndex]);
    }

    [Fact]
    public void CompositionPartsAddUpToTheTotalAndNeverExceedWhatIsInUse()
    {
        var lists = new MemoryListCounts(ModifiedBytes: 200 * Mb, StandbyBytes: 5 * Gb, FreeBytes: 800 * Mb);
        var composition = MemoryComposition.Compose(16 * Gb, 6 * Gb, new ProcessCaptureTotals(7 * Gb, 600 * Mb), 1 * Gb, lists);

        Assert.True(composition.HasLists);
        Assert.Equal(16 * Gb, composition.Processes + composition.Kernel + composition.Compression + composition.SharedOther
                              + composition.Modified + composition.Standby + composition.Free);
        Assert.Equal(16 * Gb - 200 * Mb - 5 * Gb - 800 * Mb - 7 * Gb - 600 * Mb - 1 * Gb, composition.SharedOther);

        // Measured parts larger than what is in use are clipped; nothing goes negative.
        var tight = MemoryComposition.Compose(8 * Gb, 1 * Gb, new ProcessCaptureTotals(9 * Gb, 0), 1 * Gb, null);
        Assert.False(tight.HasLists);
        Assert.Equal(1 * Gb, tight.Free);
        Assert.Equal(7 * Gb, tight.Processes);
        Assert.Equal(0, tight.Kernel);
        Assert.Equal(0, tight.SharedOther);
    }

    [Fact]
    public void LiveCompositionOfThisMachineAddsUp()
    {
        var reader = new MemoryCompositionReader();
        Assert.True(new MemoryStatusService().TryGetSnapshot(out var memory));
        var sampler = new ProcessSampler();
        sampler.Capture();

        var composition = reader.Read(memory, sampler.LastCaptureTotals);

        Assert.NotNull(composition);
        Assert.True(sampler.LastCaptureTotals.PrivateWorkingSetBytes > 0);
        Assert.Equal(composition!.Total, composition.Processes + composition.Kernel + composition.Compression + composition.SharedOther
                                         + composition.Modified + composition.Standby + composition.Free);
    }

    [Fact]
    public void ElevatedProcessesCanReadThePageLists()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)) return;

        var lists = new MemoryCompositionReader().ReadLists();

        // MuseRAM always runs elevated; there the standby/modified/free split must be available.
        Assert.NotNull(lists);
        Assert.True(lists!.Value.StandbyBytes + lists.Value.FreeBytes > 0);
    }

    [Fact]
    public void OwnMemoryIsRecordedPerHourWithWindowTimeAndSummarised()
    {
        var accumulator = new HealthAccumulator();
        var start = Day.AddHours(8);
        // 3 s at 30 MB, 3 s at 60 MB with the window open, then 30 s (capped) at 20 MB.
        accumulator.Observe(start, Memory(50), Array.Empty<ProcessFamilySnapshot>(), null, 30 * Mb, windowOpen: false);
        accumulator.Observe(start.AddSeconds(3), Memory(50), Array.Empty<ProcessFamilySnapshot>(), null, 60 * Mb, windowOpen: true);
        accumulator.Observe(start.AddSeconds(63), Memory(50), Array.Empty<ProcessFamilySnapshot>(), null, 20 * Mb, windowOpen: false);
        var hour = accumulator.Observe(start.AddHours(1), Memory(50), Array.Empty<ProcessFamilySnapshot>())!;

        var self = Assert.IsType<HealthSelfHour>(hour.Self);
        Assert.Equal(36, self.CoverageSeconds);
        Assert.Equal((long)((3d * 30 + 3d * 60 + 30d * 20) / 36 * Mb), self.AveragePrivateWorkingSetBytes);
        Assert.Equal(60 * Mb, self.PeakPrivateWorkingSetBytes);
        Assert.Equal(20 * Mb, self.MinimumPrivateWorkingSetBytes);
        Assert.Equal(3, self.WindowOpenSeconds);
        Assert.True(HealthDataStore.TryDeserialize(HealthDataStore.Serialize(hour), out var read));
        Assert.Equal(self, read.Self);

        // A restart within the hour is merged on read.
        var merged = HealthDataStore.Merge(new[]
        {
            hour,
            hour with { Self = new HealthSelfHour(36, 40 * Mb, 90 * Mb, 25 * Mb, 30) }
        });
        var both = Assert.Single(merged).Self!;
        Assert.Equal(72, both.CoverageSeconds);
        Assert.Equal(90 * Mb, both.PeakPrivateWorkingSetBytes);
        Assert.Equal(20 * Mb, both.MinimumPrivateWorkingSetBytes);
        Assert.Equal(33, both.WindowOpenSeconds);

        // The report: per hour aligned with the range, median of the hourly averages, latest hour.
        var hours = new[]
        {
            Hour(Day.AddHours(1), 3600, load: 50) with { Self = new HealthSelfHour(3600, 30 * Mb, 40 * Mb, 25 * Mb, 0) },
            Hour(Day.AddHours(2), 3600, load: 50),
            Hour(Day.AddHours(3), 3600, load: 50) with { Self = new HealthSelfHour(3600, 50 * Mb, 70 * Mb, 28 * Mb, 600) },
            Hour(Day.AddHours(4), 3600, load: 50) with { Self = new HealthSelfHour(3600, 34 * Mb, 36 * Mb, 30 * Mb, 0) }
        };
        var report = HealthReportBuilder.Build(hours, Day.AddHours(4).AddMinutes(30), 24);
        var trend = Assert.IsType<HealthSelfTrend>(report.Self);
        Assert.Equal(24, trend.Values.Count);
        Assert.Equal(3, trend.Values.Count(value => value is not null));
        Assert.Equal(34 * Mb, trend.Median);
        Assert.Equal(25 * Mb, trend.Minimum);
        Assert.Equal(70 * Mb, trend.Peak);
        Assert.Equal(34 * Mb, trend.Latest);
        Assert.Equal(38 * Mb, trend.Average);
        Assert.Equal(600, trend.WindowOpenSeconds);
        // Only hours with the window closed throughout count as the tray level.
        Assert.Equal(32 * Mb, trend.TrayAverage);
        // "Start over": only tray hours starting at or after the reset count; none yet gives null.
        Assert.Equal(32 * Mb, trend.TrayAverageSince(null));
        Assert.Equal(34 * Mb, trend.TrayAverageSince(Day.AddHours(1).AddMinutes(10)));
        Assert.Equal(34 * Mb, trend.TrayAverageSince(Day.AddHours(4)));
        Assert.Null(trend.TrayAverageSince(Day.AddHours(4).AddMinutes(1)));
        Assert.Equal(20 * Mb, SelfMemory.Reclaimable(80 * Mb, 60 * Mb, 50 * Mb));
        Assert.Equal(10 * Mb, SelfMemory.Reclaimable(80 * Mb, 60 * Mb, 10 * Mb));
        Assert.Equal(0, SelfMemory.Reclaimable(50 * Mb, 60 * Mb, 50 * Mb));
        var live = SelfMemory.Read();
        Assert.NotNull(live);
        Assert.InRange(live!.Value.Reclaimable, 0, live.Value.PrivateWorkingSet);
        Assert.Null(HealthReportBuilder.Build(new[] { Hour(Day.AddHours(1), 3600, load: 50) }, Day.AddHours(2), 24).Self);
    }

    [Fact]
    public void HourlyCompositionIsAveragedStoredAndOldFilesStillLoad()
    {
        var accumulator = new HealthAccumulator();
        var start = Day.AddHours(8);
        var first = MemoryComposition.Compose(16 * Gb, 8 * Gb, new ProcessCaptureTotals(4 * Gb, 0), 1 * Gb, new MemoryListCounts(0, 6 * Gb, 2 * Gb));
        var second = MemoryComposition.Compose(16 * Gb, 4 * Gb, new ProcessCaptureTotals(8 * Gb, 0), 1 * Gb, new MemoryListCounts(0, 3 * Gb, 1 * Gb));
        accumulator.Observe(start, Memory(50), new[] { Family("app", 100 * Mb, 200 * Mb) }, first);
        accumulator.Observe(start.AddSeconds(3), Memory(75), new[] { Family("app", 100 * Mb, 200 * Mb) }, second);
        var hour = accumulator.Observe(start.AddHours(1), Memory(50), Array.Empty<ProcessFamilySnapshot>())!;

        var composition = Assert.IsType<HealthCompositionHour>(hour.System.Composition);
        Assert.Equal(6 * Gb, composition.Processes);
        Assert.Equal((long)(4.5 * Gb), composition.Standby);
        Assert.True(HealthDataStore.TryDeserialize(HealthDataStore.Serialize(hour), out var read));
        Assert.Equal(composition, read.System.Composition);
        Assert.Equal(hour.Apps[0].AveragePrivateWorkingSetBytes, read.Apps[0].AveragePrivateWorkingSetBytes);

        // A line written before composition was recorded: 8 system numbers, 18 per app.
        const string old = "{\"t\":\"2026-11-19T09:00:00+08:00\",\"s\":[3600,60,64,0,0,50,55,17179869184],\"a\":[[\"k\",\"n\",3600,1,1,1,1,0,3600,0,0,0,1,1,1,1,1,1]]}";
        Assert.True(HealthDataStore.TryDeserialize(old, out var legacy));
        Assert.Null(legacy.System.Composition);
        Assert.Equal(0, legacy.Apps[0].AveragePrivateWorkingSetBytes);
        Assert.Null(legacy.Self);

        // An hour without page lists does not hide the lists of the hours that had them.
        var noLists = new HealthCompositionHour(600, 1 * Gb, 0, 0, 0, 0, 0, 9 * Gb, false);
        var mixed = HealthCompositionHour.Average(new HealthCompositionHour?[] { composition, noLists });
        Assert.True(mixed!.HasLists);
        Assert.Equal(composition.Standby, mixed.Standby);
    }

    [Fact]
    public void SteadyBackgroundGrowthOfOneProcessIsReported()
    {
        var hours = GrowthHours(startMb: 400, stepMb: 150, count: 6, foregroundSeconds: 0);

        var anomaly = Assert.Single(HealthReportBuilder.Build(hours, Day.AddHours(6), 24).Anomalies);

        Assert.Equal(HealthAnomalyKind.GrowingMemory, anomaly.Kind);
        Assert.Equal(400 * Mb, anomaly.StartValue);
        Assert.Equal(1300 * Mb, anomaly.EndValue);
        Assert.Equal(6, anomaly.Hours);
    }

    [Fact]
    public void GrowthWhileInUseOrAcrossARestartIsNotReported()
    {
        var inUse = GrowthHours(startMb: 400, stepMb: 150, count: 6, foregroundSeconds: 3000);
        Assert.Empty(HealthReportBuilder.Build(inUse, Day.AddHours(6), 24).Anomalies);

        var restarted = GrowthHours(startMb: 400, stepMb: 150, count: 6, foregroundSeconds: 0)
            .Select((hour, index) => index == 3
                ? hour with { Apps = hour.Apps.Select(app => app with { MainStartFileTimeUtc = 999 }).ToArray() }
                : hour)
            .ToArray();
        Assert.Empty(HealthReportBuilder.Build(restarted, Day.AddHours(6), 24).Anomalies);

        var small = GrowthHours(startMb: 400, stepMb: 30, count: 6, foregroundSeconds: 0);
        Assert.Empty(HealthReportBuilder.Build(small, Day.AddHours(6), 24).Anomalies);
    }

    [Fact]
    public void SustainedBackgroundCpuIsReported()
    {
        var hours = Enumerable.Range(0, 4)
            .Select(index => Hour(Day.AddHours(index), 3600, load: 50, apps: new[]
            {
                App("busy", 3600, privateBytes: 100 * Mb, backgroundCpu: index == 0 ? 1 : 7),
                App("calm", 3600, privateBytes: 100 * Mb, backgroundCpu: 7, foreground: 3600)
            }))
            .ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(hours, Day.AddHours(4), 24).Anomalies);

        Assert.Equal(HealthAnomalyKind.BusyInBackground, anomaly.Kind);
        Assert.Equal("busy", anomaly.Key);
        Assert.Equal(3, anomaly.Hours);
        Assert.Equal(7, anomaly.Rate, 3);
    }

    [Fact]
    public void HandlesThatOnlyClimbAreReportedButBusyOnesAreNot()
    {
        HealthHour[] Handles(bool givesBack) => Enumerable.Range(0, 6)
            .Select(index =>
            {
                var first = 8_000 + index * 1_000L;
                return Hour(Day.AddHours(index), 3600, load: 50, apps: new[]
                {
                    App("app", 3600, privateBytes: 100 * Mb, handlesFirst: first, handlesLast: first + 1_000,
                        handlesMin: givesBack && index == 3 ? first / 2 : first)
                });
            })
            .ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(Handles(false), Day.AddHours(6), 24).Anomalies);
        Assert.Equal(HealthAnomalyKind.GrowingHandles, anomaly.Kind);
        Assert.Equal(14_000, anomaly.EndValue);
        Assert.Empty(HealthReportBuilder.Build(Handles(true), Day.AddHours(6), 24).Anomalies);
    }

    [Fact]
    public void LatestHourFarAboveTheUsualSizeIsReportedOnlyWithEnoughHistory()
    {
        HealthHour[] History(int days) => Enumerable.Range(1, days)
            .SelectMany(day => Enumerable.Range(0, 4).Select(hour =>
                Hour(Day.AddDays(-day).AddHours(10 + hour), 3600, load: 50, apps: new[] { App("app", 3600, privateBytes: 300 * Mb) })))
            .Append(Hour(Day.AddHours(10), 3600, load: 50, apps: new[] { App("app", 3600, privateBytes: 900 * Mb) }))
            .ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(History(3), Day.AddHours(11).AddMinutes(5), 168).Anomalies);
        Assert.Equal(HealthAnomalyKind.LargerThanUsual, anomaly.Kind);
        Assert.Equal(300 * Mb, anomaly.StartValue);
        Assert.Equal(900 * Mb, anomaly.EndValue);

        Assert.Empty(HealthReportBuilder.Build(History(2), Day.AddHours(11).AddMinutes(5), 168).Anomalies);
        // A stale reading (app no longer running) is not "right now".
        Assert.Empty(HealthReportBuilder.Build(History(3), Day.AddHours(15), 168).Anomalies);
    }

    [Fact]
    public void MoreMemoryIsSuggestedOnlyWhenTrimmingCannotHelp()
    {
        var tight = new HealthReport(Day, 168, 3, 48, 80, 98, 90, 120, 30, 21,
            Array.Empty<HealthHeatDay>(), Array.Empty<HealthTopApp>(), Array.Empty<HealthAnomaly>());

        Assert.True(HealthReportBuilder.SuggestsMoreMemory(tight, retainedRatio: 0.3));
        Assert.False(HealthReportBuilder.SuggestsMoreMemory(tight, retainedRatio: 0.7));
        Assert.False(HealthReportBuilder.SuggestsMoreMemory(tight with { PeakCommitPercent = 70 }, 0.3));
        Assert.False(HealthReportBuilder.SuggestsMoreMemory(tight with { CoveredHours = 5 }, 0.3));
    }

    [Fact]
    public void AccumulatorNamesAndTracksTheLargestProcessInsteadOfTheLauncher()
    {
        var accumulator = new HealthAccumulator();
        var start = Day.AddHours(9);
        var launcher = Family("bootstrapper", 5 * Mb, 5 * Mb).Processes[0];
        var game = Family("cod", 8 * Gb, 8 * Gb, pids: new[] { 2 }).Processes[0];
        var family = new ProcessFamilySnapshot("game", "bootstrapper", null, new[] { launcher, game });

        accumulator.Observe(start, Memory(60), new[] { family });
        accumulator.Observe(start.AddSeconds(3), Memory(60), new[]
        {
            new ProcessFamilySnapshot("game", "bootstrapper", null, new[] { launcher, game with { PrivateBytes = 9 * Gb, HandleCount = 200 } })
        });

        var app = Assert.Single(accumulator.Snapshot()!.Apps);
        Assert.Equal("cod", app.Name);
        Assert.Equal(game.StartTimeFileTimeUtc, app.MainStartFileTimeUtc);
        Assert.Equal(8 * Gb, app.MainPrivateFirstBytes);
        Assert.Equal(9 * Gb, app.MainPrivateLastBytes);
        Assert.Equal(100, app.MainHandlesFirst);
        Assert.Equal(200, app.MainHandlesLast);
    }

    [Fact]
    public void AccumulatorKeepsTheSubjectWhileItHasAtLeastHalfTheLargestPrivateMemory()
    {
        var accumulator = new HealthAccumulator();
        var first = Family("first", 100 * Mb, 100 * Mb).Processes[0];
        var second = Family("second", 100 * Mb, 90 * Mb, pids: new[] { 2 }).Processes[0];
        var sizes = new[] { (100L, 90L), (90L, 100L), (100L, 90L), (50L, 100L) };
        for (var index = 0; index < sizes.Length; index++)
        {
            accumulator.Observe(Day.AddSeconds(index * 3), Memory(50), new[]
            {
                new ProcessFamilySnapshot("app", "display", null, new[]
                {
                    first with { PrivateBytes = sizes[index].Item1 * Mb },
                    second with { PrivateBytes = sizes[index].Item2 * Mb }
                })
            });
            var app = Assert.Single(accumulator.Snapshot()!.Apps);
            Assert.Equal("first", app.Name);
            Assert.Equal(first.StartTimeFileTimeUtc, app.MainStartFileTimeUtc);
            Assert.Equal(100 * Mb, app.MainPrivateFirstBytes);
            Assert.Equal(sizes[index].Item1 * Mb, app.MainPrivateLastBytes);
        }
    }

    [Theory]
    [InlineData(true, false, false)] // The subject exits.
    [InlineData(false, false, false)] // The subject drops below half the largest process.
    [InlineData(true, true, false)] // Same start time, different PID.
    [InlineData(true, false, true)] // Same PID, different start time.
    public void AccumulatorRestartsTheMainSeriesWhenTheSubjectChanges(bool exits, bool sameStart, bool samePid)
    {
        var accumulator = new HealthAccumulator();
        var first = Family("first", 200 * Mb, 200 * Mb).Processes[0] with { HandleCount = 300 };
        var second = Family("second", 100 * Mb, 100 * Mb, pids: new[] { 2 }).Processes[0] with
        {
            StartTimeFileTimeUtc = sameStart ? first.StartTimeFileTimeUtc : 2000,
            ProcessId = samePid ? first.ProcessId : 2,
            HandleCount = 700
        };
        accumulator.Observe(Day, Memory(50), new[]
        {
            new ProcessFamilySnapshot("app", "display", null, new[] { first })
        });
        accumulator.Observe(Day.AddSeconds(3), Memory(50), new[]
        {
            new ProcessFamilySnapshot("app", "display", null, exits
                ? new[] { second }
                : new[] { first with { PrivateBytes = 49 * Mb }, second })
        });
        accumulator.Observe(Day.AddSeconds(6), Memory(50), new[]
        {
            new ProcessFamilySnapshot("app", "display", null, new[] { second with { PrivateBytes = 120 * Mb, HandleCount = 800 } })
        });

        var app = Assert.Single(accumulator.Snapshot()!.Apps);
        Assert.Equal("second", app.Name);
        Assert.Equal(second.StartTimeFileTimeUtc, app.MainStartFileTimeUtc);
        Assert.Equal(100 * Mb, app.MainPrivateFirstBytes);
        Assert.Equal(120 * Mb, app.MainPrivateLastBytes);
        Assert.Equal(700, app.MainHandlesFirst);
        Assert.Equal(800, app.MainHandlesLast);
        Assert.Equal(700, app.MainHandlesMin);
    }

    [Fact]
    public void AccumulatorTracksTheLargestProcessEvenWithoutAKnownStartTime()
    {
        var accumulator = new HealthAccumulator();
        var process = Family("app", 100 * Mb, 100 * Mb).Processes[0] with { StartTimeFileTimeUtc = null };
        accumulator.Observe(Day, Memory(50), new[] { new ProcessFamilySnapshot("key", "display", null, new[] { process }) });

        var app = Assert.Single(accumulator.Snapshot()!.Apps);
        Assert.Equal("app", app.Name);
        Assert.Equal(0, app.MainStartFileTimeUtc);
        Assert.Equal(100 * Mb, app.MainPrivateFirstBytes);
        Assert.Equal(100, app.MainHandlesFirst);
    }

    [Fact]
    public void TrendAddsHourlyLeadersInRankedHourAndAverageOrderWithinTheSeriesLimit()
    {
        var hours = Enumerable.Range(0, 24).Select(index =>
        {
            var apps = Enumerable.Range(0, 5)
                .Select(rank => App($"steady{rank}", 3600, privateBytes: (700 - rank * 10) * Mb))
                .Append(App("rest", 3600, privateBytes: 50 * Mb))
                .ToList();
            if (index < 3) apps.Add(App("threeHours", 3600, privateBytes: 1000 * Mb));
            if (index is >= 3 and < 5) apps.Add(App("twoHoursHigh", 3600, privateBytes: 1200 * Mb));
            if (index is >= 5 and < 7) apps.Add(App("twoHoursLow", 3600, privateBytes: 1100 * Mb));
            if (index == 7) apps.Add(App("oneHour", 3600, privateBytes: 2000 * Mb));
            return Hour(Day.AddHours(index), 3600, load: 60, apps: apps.ToArray());
        }).ToArray();

        var report = HealthReportBuilder.Build(hours, Day.AddHours(23).AddMinutes(59), 24);

        var expectedTop = Enumerable.Range(0, 5).Select(index => $"steady{index}").ToArray();
        Assert.Equal(expectedTop, report.TopApps.Select(app => app.Key));
        var named = report.Trend.Series.Where(series => !series.IsOther).ToArray();
        Assert.Equal(expectedTop.Concat(new[] { "threeHours", "twoHoursHigh" }), named.Select(series => series.Key));
        Assert.Equal(7, named.Length);
        Assert.Equal(1000 * Mb, named[5].Values[0]);
        Assert.Null(named[5].Values[3]);
        var other = report.Trend.Series[^1];
        Assert.True(other.IsOther);
        Assert.Single(report.Trend.Series.Where(series => series.IsOther));
        Assert.Equal(50 * Mb, other.Values[0]);
        Assert.Equal(1150 * Mb, other.Values[5]);
        Assert.Equal(2050 * Mb, other.Values[7]);
        Assert.All(other.Breakdown, breakdown => Assert.DoesNotContain(breakdown!.Largest,
            app => app.Key is "threeHours" or "twoHoursHigh"));
    }

    [Fact]
    public void TrendRequiresTwoRankedHoursInsideTheSelectedRange()
    {
        var steady = Enumerable.Range(0, 5)
            .Select(index => App($"steady{index}", 3600, privateBytes: (700 - index * 10) * Mb)).ToArray();
        var hours = Enumerable.Range(-1, 25).Select(index => Hour(Day.AddHours(index), 3600, load: 50,
            apps: index <= 0 ? steady.Append(App("brief", 3600, privateBytes: 1000 * Mb)).ToArray() : steady)).ToArray();

        var report = HealthReportBuilder.Build(hours, Day.AddHours(23).AddMinutes(59), 24);

        Assert.Equal(5, report.TopApps.Count);
        Assert.Equal(6, report.Trend.Series.Count);
        Assert.DoesNotContain(report.Trend.Series, series => series.Key == "brief");
        Assert.Equal(1000 * Mb, report.Trend.Series[^1].Values[0]);
    }

    [Fact]
    public void BackgroundActivityReportsTheLatestQualifyingStreakInsteadOfTheLongest()
    {
        var hours = Enumerable.Range(0, 10).Select(index => Hour(Day.AddHours(index), 3600, 50,
            apps: new[] { App("busy", 3600, 100 * Mb, backgroundCpu: index < 5 || index is 7 or 8 ? 7 : 0) })).ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(hours, Day.AddHours(10), 168).Anomalies);

        Assert.Equal(HealthAnomalyKind.BusyInBackground, anomaly.Kind);
        Assert.Equal(Day.AddHours(7), anomaly.From);
        Assert.Equal(Day.AddHours(9), anomaly.To);
        Assert.Equal(2, anomaly.Hours);
        Assert.False(anomaly.IsOngoing);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(4, true)] // Exactly two hours since the last hour ended.
    [InlineData(4.01, false)]
    [InlineData(8, false)] // Ended six hours ago.
    [InlineData(1.5, true)] // The current hour is still partial.
    public void BackgroundActivityOngoingUsesTheLastHourEnd(double nowHour, bool ongoing)
    {
        var hours = Enumerable.Range(0, 2).Select(index => Hour(Day.AddHours(index), 3600, 50,
            apps: new[] { App("busy", 3600, 100 * Mb, backgroundCpu: 7) })).ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(hours, Day.AddHours(nowHour), 24).Anomalies);

        Assert.Equal(ongoing, anomaly.IsOngoing);
    }

    [Fact]
    public void ANewerLowCoverageAppearanceEndsThePreviousActivityRecord()
    {
        var hours = Enumerable.Range(0, 3).Select(index => Hour(Day.AddHours(index), 3600, 50,
            apps: new[] { App("busy", index == 2 ? 60 : 3600, 100 * Mb, backgroundCpu: 7) })).ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(hours, Day.AddHours(3), 24).Anomalies);

        Assert.Equal(Day.AddHours(2), anomaly.To);
        Assert.False(anomaly.IsOngoing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MemoryGrowthReportsTheLatestQualifyingRunAcrossRestarts(bool secondGrows)
    {
        var first = GrowthHours(400, 150, 6, 0);
        var second = GrowthHours(400, secondGrows ? 150 : 0, 6, 0)
            .Select(hour => hour with
            {
                Start = hour.Start.AddHours(6),
                Apps = hour.Apps.Select(app => app with { MainStartFileTimeUtc = 999 }).ToArray()
            });

        var anomaly = Assert.Single(HealthReportBuilder.Build(first.Concat(second).ToArray(), Day.AddHours(12), 24).Anomalies);

        Assert.Equal(HealthAnomalyKind.GrowingMemory, anomaly.Kind);
        Assert.Equal(Day.AddHours(secondGrows ? 6 : 0), anomaly.From);
        Assert.Equal(Day.AddHours(secondGrows ? 12 : 6), anomaly.To);
        Assert.Equal(400 * Mb, anomaly.StartValue);
        Assert.Equal(1300 * Mb, anomaly.EndValue);
        Assert.Equal(secondGrows, anomaly.IsOngoing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandleGrowthReportsTheLatestQualifyingRunAcrossRestarts(bool secondGrows)
    {
        var hours = Enumerable.Range(0, 12).Select(index =>
        {
            var first = 8_000 + index % 6 * 1_000L;
            var grows = index < 6 || secondGrows;
            return Hour(Day.AddHours(index), 3600, 50, apps: new[]
            {
                App("handles", 3600, 100 * Mb,
                    handlesFirst: grows ? first : 500, handlesLast: grows ? first + 1_000 : 500) with
                {
                    MainStartFileTimeUtc = index < 6 ? 1001 : 999
                }
            });
        }).ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(hours, Day.AddHours(12), 24).Anomalies);

        Assert.Equal(HealthAnomalyKind.GrowingHandles, anomaly.Kind);
        Assert.Equal(Day.AddHours(secondGrows ? 6 : 0), anomaly.From);
        Assert.Equal(Day.AddHours(secondGrows ? 12 : 6), anomaly.To);
        Assert.Equal(8_000, anomaly.StartValue);
        Assert.Equal(14_000, anomaly.EndValue);
        Assert.Equal(secondGrows, anomaly.IsOngoing);
    }

    [Fact]
    public void MemoryGrowthDoesNotSearchOutsideTheSelectedRange()
    {
        var first = GrowthHours(400, 150, 6, 0);
        var second = Hour(Day.AddHours(30), 3600, 50,
            apps: new[] { App("leaky", 3600, 100 * Mb) with { MainStartFileTimeUtc = 999 } });

        Assert.Empty(HealthReportBuilder.Build(first.Append(second).ToArray(), Day.AddHours(31), 24).Anomalies);
    }

    [Fact]
    public void LargerThanUsualIsOngoingWhenItsHourIsTheLastAppearance()
    {
        var history = Enumerable.Range(1, 3).Select(day => Hour(Day.AddDays(-day), 3600, 50,
            apps: new[] { App("large", 3600, 300 * Mb) }))
            .Append(Hour(Day, 3600, 50, apps: new[] { App("large", 3600, 900 * Mb) })).ToArray();

        var anomaly = Assert.Single(HealthReportBuilder.Build(history, Day.AddHours(1), 168).Anomalies);

        Assert.Equal(HealthAnomalyKind.LargerThanUsual, anomaly.Kind);
        Assert.True(anomaly.IsOngoing);
        Assert.Equal(Day, anomaly.From);
        Assert.Equal(Day.AddHours(1), anomaly.To);

        var newerAppearance = Hour(Day.AddHours(1), 3600, 50, apps: new[] { App("large", 60, 900 * Mb) });
        Assert.False(Assert.Single(HealthReportBuilder.Build(history.Append(newerAppearance).ToArray(),
            Day.AddHours(1.5), 168).Anomalies).IsOngoing);
    }

    [Fact]
    public void AnomaliesSortOngoingFirstThenEndedByMostRecentEnd()
    {
        var hours = Enumerable.Range(0, 12).Select(index =>
        {
            var apps = new List<HealthAppHour>();
            if (index < 6)
                apps.Add(App("old", 3600, 400 * Mb, mainFirst: (400 + index * 150) * Mb,
                    mainLast: (550 + index * 150) * Mb));
            if (index is 7 or 8) apps.Add(App("recent", 3600, 100 * Mb, backgroundCpu: 7));
            if (index >= 10) apps.Add(App("ongoing", 3600, 100 * Mb, backgroundCpu: 7));
            return Hour(Day.AddHours(index), 3600, 50, apps: apps.ToArray());
        }).ToArray();

        var anomalies = HealthReportBuilder.Build(hours, Day.AddHours(12), 24).Anomalies;

        Assert.Equal(new[] { "ongoing", "recent", "old" }, anomalies.Select(anomaly => anomaly.Key));
        Assert.Equal(new[] { true, false, false }, anomalies.Select(anomaly => anomaly.IsOngoing));
        Assert.Equal(new[] { Day.AddHours(12), Day.AddHours(9), Day.AddHours(6) }, anomalies.Select(anomaly => anomaly.To));
    }

    private static HealthHour[] GrowthHours(long startMb, long stepMb, int count, double foregroundSeconds) =>
        Enumerable.Range(0, count)
            .Select(index => Hour(Day.AddHours(index), 3600, load: 60, apps: new[]
            {
                App("leaky", 3600,
                    privateBytes: (startMb + stepMb * index) * Mb,
                    mainFirst: (startMb + stepMb * index) * Mb,
                    mainLast: (startMb + stepMb * (index + 1)) * Mb,
                    foreground: foregroundSeconds)
            }))
            .ToArray();

    private static MemorySnapshot Memory(uint load) =>
        new(16 * Gb, (ulong)(16 * Gb * (100 - load) / 100), load) { CommitLimitBytes = 32UL * (ulong)Gb, AvailableCommitBytes = 16UL * (ulong)Gb };

    private static ProcessFamilySnapshot Family(string key, long workingSet, long privateBytes, bool foreground = false, int[]? pids = null)
    {
        var ids = pids ?? new[] { 1 };
        var processes = ids.Select(pid => new ProcessSnapshot(
                pid, key, null, null, workingSet / ids.Length, 0, 0, foreground && pid == ids[0], false, true, 50,
                StartTimeFileTimeUtc: 1000 + pid)
            {
                PrivateBytes = privateBytes / ids.Length,
                HandleCount = 100
            })
            .ToArray();
        return new ProcessFamilySnapshot(key, key, null, processes);
    }

    private static HealthHour Hour(DateTimeOffset start, double coverage, double load, double above85 = 0, double commit = 50, HealthAppHour[]? apps = null) =>
        new(start,
            new HealthSystemHour(coverage, load, load, above85, 0, commit, commit, 16 * Gb),
            apps ?? Array.Empty<HealthAppHour>());

    private static HealthAppHour App(
        string key,
        double coverage,
        long privateBytes,
        double foreground = 0,
        double backgroundCpu = 0,
        long? mainFirst = null,
        long? mainLast = null,
        long handlesFirst = 500,
        long handlesLast = 500,
        long? handlesMin = null) =>
        new(key, key, coverage, privateBytes / 2, privateBytes / 2, privateBytes, privateBytes,
            foreground, coverage - foreground, backgroundCpu, 0, 0, 1001,
            mainFirst ?? privateBytes, mainLast ?? privateBytes, handlesFirst, handlesLast, handlesMin ?? handlesFirst);

    private static string TemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-health-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
