using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Clipboard = System.Windows.Clipboard;

namespace MuseRAM.App;

/// <summary>
/// One entry of the health observations. <paramref name="Note"/> states the recording rule (or,
/// for a machine-level risk, what can be done). Observations only state facts: whether they
/// matter depends on how the machine is used, so the user can mark them as normal (<see cref="Id"/>).
/// <see cref="SeenId"/> also carries when the episode began, so a new episode counts as new.
/// </summary>
public sealed record HealthAnomalyRow(
    string Id,
    string SeenId,
    bool IsRisk,
    string Name,
    string KindLabel,
    string Evidence,
    string Note,
    IReadOnlyList<double> Series,
    string SeriesHelp)
{
    public bool HasSeries => Series.Count > 1;
    public bool CanAcknowledge => !IsRisk;
    /// <summary>When it happened, e.g. "进行中 · 自 11-27 09:00 起" or "已结束 · 11-26 14:00–18:00"; empty when not applicable.</summary>
    public string Period { get; init; } = string.Empty;
    public bool HasPeriod => Period.Length > 0;
    /// <summary>Ended episodes stay listed as a record, drawn quieter than ongoing ones.</summary>
    public bool IsEnded { get; init; }
}

/// <summary>One legend entry under a chart.</summary>
public sealed record HealthLegendItem(string Name, System.Windows.Media.Brush Brush, int Index = 0, bool IsFocused = true)
{
    /// <summary>The trend legend's leading "All" entry (Index -1): shows every line.</summary>
    public bool IsAll { get; init; }
}

public sealed record HealthTopRow(
    string Key,
    string Name,
    string AveragePrivate,
    string AverageWorkingSet,
    string ForegroundShare,
    IReadOnlyList<double> Series,
    string SeriesHelp);

// Memory health report. Every process capture is folded into the current clock hour (no extra
// sampling); finished hours go to health\yyyy-MM-dd.json. The report is computed only while its
// page is open, plus once an hour for the anomaly hint on the sidebar memory card.
public partial class MainWindow
{
    private static readonly TimeSpan HealthBadgeStartupDelay = TimeSpan.FromSeconds(30);
    private int _healthRangeHours = 168;
    private int _healthRefreshVersion;
    private string _healthReportText = string.Empty;
    private HealthHeatMetric _healthHeatMetric = HealthHeatMetric.Average;
    // Held only while the report page is visible, for the process detail view.
    private IReadOnlyList<HealthHour>? _healthHours;
    private HealthReport? _healthReport;
    private static readonly TimeSpan HealthReuseWindow = TimeSpan.FromSeconds(60);
    private DateTimeOffset _healthRenderedAt;
    private int _healthRenderedRange;
    private string? _healthDetailKey;
    // Focused line in each trend chart, kept across refreshes by series name.
    private string? _healthTrendFocusName;
    private int _healthDetailFocus;

    private DispatcherTimer? _healthBadgeStartupTimer;

    private void InitializeHealth()
    {
        _ = _engineClient!.SetHealthWindowVisibleAsync(IsVisible && WindowState != WindowState.Minimized);
        StateChanged += (_, _) => _ = _engineClient!.SetHealthWindowVisibleAsync(IsVisible && WindowState != WindowState.Minimized);
        var timer = _healthBadgeStartupTimer = new DispatcherTimer { Interval = HealthBadgeStartupDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RefreshHealthBadge();
        };
        timer.Start();
        StateChanged += (_, _) => UpdateHealthSelfLive();
        HealthPage.IsVisibleChanged += (_, _) =>
        {
            UpdateHealthSelfLive();
            if (HealthPage.IsVisible)
            {
                RefreshSystemCleanStatus();
                // Coming back from another page shortly after a render: the charts are still
                // current, skip the re-render that made every switch to this page hitch.
                if (_healthReport is null || _healthRenderedRange != _healthRangeHours ||
                    DateTimeOffset.Now - _healthRenderedAt >= HealthReuseWindow)
                    RefreshHealthReport();
                return;
            }
            // Leaving for another page keeps the data; only the tray drops it (below).
            if (!IsVisible) DropHealthData();
        };
        // The tray should not keep a week of parsed hours around.
        IsVisibleChanged += (_, _) =>
        {
            _ = _engineClient!.SetHealthWindowVisibleAsync(IsVisible && WindowState != WindowState.Minimized);
            if (!IsVisible) DropHealthData();
        };
        HealthTopBars.ItemActivated += (_, index) => ToggleHealthDetail(index);
        HealthTopBars.HoveredItemChanged += (_, index) => PreviewTopAppInTrend(index);
    }

    private void DropHealthData()
    {
        _healthHours = null;
        _healthReport = null;
    }

    private async void RefreshHealthBadge()
    {
        if (DeferWhileHidden(HiddenStale.HealthBadge)) return;
        var now = DateTimeOffset.Now;
        var response = await _engineClient!.GetHealthHoursAsync(now);
        if (response.HealthHours is not { } hours) return;
        var report = await Task.Run(() => HealthReportBuilder.Build(hours, now, 168));
        ApplyHealthBadge(HealthBadgeCount(CreateObservationRows(report, report)));
    }

    /// <summary>
    /// The sidebar dot: machine-level risks, plus observations not marked as normal and not yet
    /// seen on the health page. Looking at the page clears the rest (it used to count every
    /// finding of the past week, so it never went out).
    /// </summary>
    private int HealthBadgeCount(IReadOnlyList<HealthAnomalyRow> rows)
    {
        var seen = _settings.HealthSeenIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return rows.Count(row => row.IsRisk || !seen.Contains(row.SeenId));
    }

    /// <summary>Every row of the observations card, without those the user marked as normal.</summary>
    private IReadOnlyList<HealthAnomalyRow> CreateObservationRows(HealthReport report, HealthReport weekly)
    {
        var names = HealthPageNames(report);
        var acknowledged = _settings.HealthAcknowledgedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return CreateShortageRows(weekly, RetainedShare())
            .Concat(report.Anomalies.Select(anomaly => CreateHealthAnomalyRow(
                anomaly with { Name = names.TryGetValue(anomaly.Key, out var name) ? name : anomaly.Name })))
            .Concat(CreateReboundAnomalyRows())
            .Where(row => row.IsRisk || !acknowledged.Contains(row.Id))
            .ToArray();
    }

    private int AcknowledgedObservationCount(HealthReport report)
    {
        var acknowledged = _settings.HealthAcknowledgedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return report.Anomalies.Select(AnomalyId)
            .Concat(_currentProtectionSuggestions.Select(suggestion => ReboundId(suggestion.FamilyKey)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(acknowledged.Contains);
    }

    private static string AnomalyId(HealthAnomaly anomaly) => $"{anomaly.Kind}|{anomaly.Key}";
    private static string ReboundId(string familyKey) => $"Rebound|{familyKey}";

    /// <summary>Remembers what the page has shown, so only later findings light the sidebar dot.</summary>
    private async Task MarkHealthRowsSeenAsync(IReadOnlyList<HealthAnomalyRow> rows)
    {
        var current = rows.Where(row => !row.IsRisk).Select(row => row.SeenId).ToArray();
        if (current.All(id => _settings.HealthSeenIds.Contains(id, StringComparer.OrdinalIgnoreCase))) return;
        await TryUpdateSettingsAsync(settings => settings.HealthSeenIds = settings.HealthSeenIds
            .Concat(current)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .TakeLast(512)
            .ToList());
    }

    private async void HealthAcknowledge_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || string.IsNullOrWhiteSpace(id)) return;
        if (!await TryUpdateSettingsAsync(settings =>
            {
                if (!settings.HealthAcknowledgedIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                    settings.HealthAcknowledgedIds.Add(id);
            })) return;
        RefreshHealthReport();
    }

    private bool _healthHistoryShown;

    private void ApplyHealthHistoryToggle(int endedCount)
    {
        HealthHistoryToggle.Visibility = endedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        HealthHistoryToggle.Content = _healthHistoryShown ? T("HealthHistoryHide") : TF("HealthHistoryShowFormat", endedCount);
        HealthAnomalyHistoryList.Visibility = _healthHistoryShown && endedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HealthHistoryToggle_OnClick(object sender, RoutedEventArgs e)
    {
        _healthHistoryShown = !_healthHistoryShown;
        ApplyHealthHistoryToggle(HealthAnomalyHistoryList.Items.Count);
    }

    private async void HealthRestoreAcknowledged_OnClick(object sender, RoutedEventArgs e)
    {
        if (!await TryUpdateSettingsAsync(settings => settings.HealthAcknowledgedIds.Clear())) return;
        RefreshHealthReport();
    }

    private void ApplyHealthBadge(int count)
    {
        SidebarHealthDot.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count > 0)
        {
            SidebarHealthHint.Text = TF("HealthAnomalyCountFormat", count);
            SidebarHealthHint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "WarningBrush");
        }
        else
        {
            SidebarHealthHint.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "HealthReportShort");
            SidebarHealthHint.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "MutedBrush");
        }
    }

    private void HealthRange_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !int.TryParse(tag, out var hours)) return;
        _healthRangeHours = hours;
        SyncHealthRangeButtons(animate: true);
        RefreshHealthReport();
    }

    private void SyncHealthRangeButtons(bool animate)
    {
        HealthRange24Button.IsChecked = _healthRangeHours == 24;
        HealthRange7Button.IsChecked = _healthRangeHours != 24;
        SegmentIndicator.MoveTo(HealthRangeIndicator, _healthRangeHours == 24 ? HealthRange24Button : HealthRange7Button, animate);
    }

    private async void RefreshHealthReport()
    {
        if (!HealthPage.IsVisible) return;
        SyncHealthRangeButtons(animate: true);
        SyncHealthHeatMetricButtons(animate: true);
        var version = ++_healthRefreshVersion;
        var now = DateTimeOffset.Now;
        var range = _healthRangeHours;
        var response = await _engineClient!.GetHealthHoursAsync(now);
        if (response.HealthHours is not { } queriedHours) return;
        var (report, weekly, hours) = await Task.Run(() =>
        {
            var hours = queriedHours;
            var selected = HealthReportBuilder.Build(hours, now, range);
            return (selected, range == 168 ? selected : HealthReportBuilder.Build(hours, now, 168), hours);
        });
        if (version != _healthRefreshVersion || !HealthPage.IsVisible) return;
        _healthHours = hours;
        _healthReport = report;
        var renderStarted = Stopwatch.StartNew();
        RenderHealthReport(report, weekly);
        _healthRenderedAt = DateTimeOffset.Now;
        _healthRenderedRange = range;
        if (renderStarted.ElapsedMilliseconds >= 16)
            _diagnosticLog.Info($"Health report render {renderStarted.ElapsedMilliseconds} ms.");
        // The dot counts the past week; the page lists the selected range.
        var weeklyRows = CreateObservationRows(weekly, weekly);
        await MarkHealthRowsSeenAsync(weeklyRows);
        ApplyHealthBadge(HealthBadgeCount(weeklyRows));
    }

    private void RenderHealthReport(HealthReport report, HealthReport weekly)
    {
        var rangeText = T(report.RangeHours == 24 ? "HealthRangeText24" : "HealthRangeText7");
        var tight = FormatHealthDuration(report.MinutesAbove85PerDay);
        HealthHeadline.Text = !report.HasData
            ? T("HealthHeadlineNoData")
            : report.MinutesAbove85PerDay >= 1
                ? report.BusiestHourOfDay is { } hour
                    ? TF("HealthHeadlineTightFormat", rangeText, tight, hour)
                    : TF("HealthHeadlineTightNoHourFormat", rangeText, tight)
                : TF("HealthHeadlineCalmFormat", rangeText, report.AverageLoadPercent);
        HealthCoverageText.Text = !report.HasData
            ? T("HealthCoverageNone")
            : weekly.DaysWithData >= HealthRecordingPolicy.RetentionDays
                ? TF("HealthCoverageCompleteFormat", weekly.DaysWithData, weekly.CoveredHours)
                : TF("HealthCoverageFormat", weekly.DaysWithData, weekly.CoveredHours,
                    HealthRecordingPolicy.RetentionDays - weekly.DaysWithData);

        HealthStatAverage.Text = report.HasData ? $"{report.AverageLoadPercent:0}%" : "--";
        HealthStatPeak.Text = report.HasData ? $"{report.PeakLoadPercent:0}%" : "--";
        HealthStatTight.Text = report.HasData ? tight : "--";
        HealthStatCommit.Text = report.HasData ? $"{report.PeakCommitPercent:0}%" : "--";
        HealthAverageMeter.Value = report.HasData ? report.AverageLoadPercent : 0;
        HealthPeakMeter.Value = report.HasData ? report.PeakLoadPercent : 0;
        HealthCommitMeter.Value = report.HasData ? report.PeakCommitPercent : 0;
        // 7 days: one bar per day. 24 hours: two days would make two wide bars, so one bar per hour.
        HealthTightBars.Values = report.RangeHours <= 24
            ? report.HourlyTightMinutes
            : report.DailyTight.Select(day => day.MinutesAbove85).ToArray();
        HealthTightBars.SetResourceReference(ToolTipProperty, report.RangeHours <= 24 ? "HealthTightBarsHourlyHelp" : "HealthTightBarsHelp");

        var retained = RetainedShare();
        var names = HealthPageNames(report);
        string Name(string key, string fallback) => names.TryGetValue(key, out var name) ? name : fallback;
        var anomalies = CreateObservationRows(report, weekly);
        // Ongoing findings stay in view; ended ones are a record behind the history button (2026-12-08).
        var ongoing = anomalies.Where(row => !row.IsEnded).ToArray();
        var ended = anomalies.Where(row => row.IsEnded).ToArray();
        HealthAnomalyList.ItemsSource = ongoing;
        HealthAnomalyHistoryList.ItemsSource = ended;
        if (ended.Length == 0) _healthHistoryShown = false;
        ApplyHealthHistoryToggle(ended.Length);
        HealthAnomalyEmpty.Text = ongoing.Length > 0
            ? string.Empty
            : ended.Length > 0
                ? T("HealthAnomalyNoneOngoing")
                : T(weekly.CoveredHours >= 24 ? "HealthAnomalyNone" : "HealthAnomalyNoneYet");
        HealthAnomalyEmpty.Visibility = ongoing.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        var acknowledgedCount = AcknowledgedObservationCount(report);
        HealthAcknowledgedText.Text = TF("HealthAcknowledgedFormat", acknowledgedCount);
        HealthAcknowledgedPanel.Visibility = acknowledgedCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        HealthHeat.Days = report.Heat
            .Select(day => day with
            {
                Cells = day.Cells.Select(cell => cell is { TopAppKey: { } key } ? cell with { TopAppName = Name(key, cell.TopAppName ?? key) } : cell).ToArray()
            })
            .ToArray();
        HealthHeat.Metric = _healthHeatMetric;
        HealthHeatSummary.Text = report.HasData && report.PeakLoadAt is { } peakAt
            ? TF("HealthHeatSummaryFormat", report.CoveredHours, report.HoursAbove85, report.PeakLoadPercent, peakAt.LocalDateTime)
            : string.Empty;
        RenderHealthTrend(report);
        HealthTags.ItemsSource = CreateHealthTags(report, weekly);
        RenderComposition();
        HealthTightHoursText.Text = T(report.Heat.Count > 0 ? "HealthTightHoursDescription" : "HealthTightHoursEmpty");

        HealthEffectTrim.Text = FormatMetricBytes(_cumulativeTrimBytes);
        HealthEffectNetGain.Text = FormatMetricBytes(_cumulativeNetGainBytes);
        HealthEffectRetained.Text = retained is { } share ? $"{share * 100:0}%" : "--";
        HealthRetainedMeter.Value = retained is { } value ? value * 100 : 0;
        HealthEffectSuggestions.Text = TF("HealthCountFormat", _currentProtectionSuggestions.Count);

        var top = report.TopApps.Select(app => new HealthTopRow(
                app.Key,
                Name(app.Key, app.Name),
                DisplayFormat.Bytes(app.AveragePrivateBytes),
                DisplayFormat.Bytes(app.AverageWorkingSetBytes),
                $"{app.ForegroundShare * 100:0}%",
                app.Series,
                T("HealthSeriesHelpPrivate")))
            .ToArray();
        HealthTopBars.Items = report.TopApps.Zip(top, (app, row) => new HealthRankItem(
                row.Name,
                app.AveragePrivateBytes,
                row.AveragePrivate,
                TF("HealthTopSecondaryFormat", row.AverageWorkingSet, row.ForegroundShare),
                new[]
                {
                    (T("HealthAveragePrivate"), row.AveragePrivate),
                    (T("HealthPeakPrivate"), DisplayFormat.Bytes(app.PeakPrivateBytes)),
                    (T("HealthAverageWorkingSet"), row.AverageWorkingSet),
                    (T("HealthForegroundShare"), row.ForegroundShare)
                }))
            .ToArray();
        HealthTopBars.Height = top.Length * HealthRankBars.RowHeight;
        // Keep the open detail when its process is still listed; otherwise close it.
        var detailIndex = _healthDetailKey is null ? -1 : report.TopApps.ToList().FindIndex(app =>
            string.Equals(app.Key, _healthDetailKey, StringComparison.OrdinalIgnoreCase));
        if (detailIndex < 0) CloseHealthDetail();
        else ShowHealthDetail(detailIndex, reveal: false);
        HealthTopBars.Visibility = top.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        HealthTopEmpty.Text = T("HealthTopEmpty");
        HealthTopEmpty.Visibility = top.Length > 0 ? Visibility.Collapsed : Visibility.Visible;

        _healthReportText = BuildHealthReportText(report, anomalies, top);
    }

    private static readonly string[] HealthSeriesBrushKeys =
    {
        "ChartSeries1Brush", "ChartSeries2Brush", "ChartSeries3Brush", "ChartSeries4Brush",
        "ChartSeries5Brush", "ChartSeries6Brush", "ChartSeries7Brush"
    };

    // Trend series index by program key, for previewing a line from the ranked list.
    private Dictionary<string, int> _healthTrendIndexByKey = new(StringComparer.OrdinalIgnoreCase);

    private System.Windows.Media.Brush HealthBrush(string key) =>
        TryFindResource(key) as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;

    /// <summary>Stacked hourly private memory of the top consumers plus "other", with its legend.</summary>
    private void RenderHealthTrend(HealthReport report)
    {
        // Programs inside "other" are named the same way as everywhere else on the page.
        var names = HealthPageNames(report, report.Trend.Series
            .SelectMany(entry => entry.Breakdown)
            .Where(hour => hour is not null)
            .SelectMany(hour => hour!.Largest.Select(app => (app.Key, app.Name))));
        IReadOnlyList<(string Label, string Value)>? Details(HealthTrendBreakdown? hour)
        {
            if (hour is null) return null;
            var rows = hour.Largest
                .Select(app => (names.GetValueOrDefault(app.Key, app.Name), DisplayFormat.Bytes((long)app.Bytes)))
                .ToList();
            if (hour.RestCount > 0) rows.Add((TF("HealthTrendRestFormat", hour.RestCount), DisplayFormat.Bytes((long)hour.RestBytes)));
            return rows;
        }
        var series = report.Trend.Series
            .Select((entry, index) => new HealthChartSeries(
                entry.IsOther ? T("HealthTrendOther") : names.GetValueOrDefault(entry.Key, entry.Name),
                HealthBrush(entry.IsOther ? "ChartOtherBrush" : HealthSeriesBrushKeys[Math.Min(index, HealthSeriesBrushKeys.Length - 1)]),
                entry.Values)
            {
                Details = entry.Breakdown.Select(Details).ToArray(),
                IsOther = entry.IsOther
            })
            .ToArray();
        _healthTrendIndexByKey = report.Trend.Series
            .Select((entry, index) => (entry, index))
            .Where(pair => !pair.entry.IsOther)
            .GroupBy(pair => pair.entry.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().index, StringComparer.OrdinalIgnoreCase);
        HealthTrend.Hours = report.Trend.Hours;
        HealthTrend.Series = series;
        // No focus until a legend entry is clicked: every line is shown alike.
        SetHealthTrendFocus(_healthTrendFocusName is null ? -1 : Array.FindIndex(series, entry => entry.Name == _healthTrendFocusName));
        var empty = series.Length == 0;
        HealthTrend.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        HealthTrendNowCaption.Visibility = HealthTrendNowValue.Visibility = HealthTrend.Visibility;
        HealthTrendEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RenderHealthSelf(report.Self);
    }

    /// <summary>The tray average for the live chart's reference line; the live part runs on its own timer.</summary>
    private void RenderHealthSelf(HealthSelfTrend? self) =>
        HealthSelfLive.TrayAverage = self?.TrayAverageSince(_settings.HealthSelfSince) is { } tray ? tray : null;

    // Runs only while the health page is on screen; null otherwise, so the tray holds no timer.
    private DispatcherTimer? _healthSelfTimer;

    /// <summary>
    /// Reads MuseRAM's own memory every second while the health page is on screen, and stops
    /// when the page is left, the window goes to the tray or is minimized. The trace keeps the
    /// background sampler's readings in between (<see cref="KeepHealthSelfReading"/>), so it
    /// picks up where it was rather than starting over.
    /// </summary>
    private void UpdateHealthSelfLive()
    {
        var shown = HealthPage.IsVisible && WindowState != WindowState.Minimized;
        if (shown && _healthSelfTimer is null)
        {
            _healthSelfTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _healthSelfTimer.Tick += (_, _) => SampleHealthSelf();
            _healthSelfTimer.Start();
            SampleHealthSelf();
        }
        else if (!shown && _healthSelfTimer is not null)
        {
            _healthSelfTimer.Stop();
            _healthSelfTimer = null;
        }
    }

    /// <summary>
    /// After each background capture: keeps its reading of MuseRAM itself for the trace (no extra
    /// sampling). Skipped while the page reads every second itself.
    /// </summary>
    private void KeepHealthSelfReading(DateTimeOffset at, long bytes)
    {
        if (_healthSelfTimer is not null) return;
        // The sample is the engine's own reading; this window adds the interface (2026-12-08:
        // the trace showed the engine alone while the figure beside it included both).
        if (bytes > 0) HealthSelfLive.Add(at, bytes + (IsInterfaceRole ? SelfMemory.Read()?.PrivateWorkingSet ?? 0 : 0), double.NaN);
    }

    private void SampleHealthSelf()
    {
        // A one-second reading can wait out a wheel glide; it would otherwise land mid-scroll.
        if (SmoothScroll.IsGliding) return;
        if (SelfMemory.Read() is not { } reading)
        {
            HealthSelfPanel.Visibility = Visibility.Collapsed;
            return;
        }
        // One figure for MuseRAM as a whole: engine plus this interface, and the trace follows it.
        var engineBytes = IsInterfaceRole ? _engineClient?.LatestSnapshot?.EnginePrivateWorkingSetBytes ?? 0 : 0;
        if (IsInterfaceRole && engineBytes <= 0) return;
        var total = engineBytes + reading.PrivateWorkingSet;
        HealthSelfLive.Add(DateTimeOffset.UtcNow, total, double.NaN);
        HealthSelfValue.Text = DisplayFormat.Bytes(total);
        HealthSelfPanel.Visibility = Visibility.Visible;
    }

    private async void HealthSelfReset_OnClick(object sender, RoutedEventArgs e)
    {
        var since = DateTimeOffset.Now;
        if (!await TryUpdateSettingsAsync(settings => settings.HealthSelfSince = since)) return;
        RenderHealthSelf(_healthReport?.Self);
    }

    private void SetHealthTrendFocus(int focus)
    {
        var series = HealthTrend.Series;
        if (series.Count == 0)
        {
            HealthTrendLegend.ItemsSource = Array.Empty<HealthLegendItem>();
            return;
        }
        // -1 (or a series that is no longer there): every line alike.
        if (focus >= series.Count) focus = -1;
        _healthTrendFocusName = focus >= 0 ? series[focus].Name : null;
        HealthTrend.FocusIndex = focus;
        // "All" leads the legend, filled while every line is shown, so the way back stays visible.
        HealthTrendLegend.ItemsSource = series
            .Select((entry, index) => new HealthLegendItem(entry.Name, entry.Brush, index, focus < 0 || index == focus))
            .Prepend(new HealthLegendItem(T("HealthTrendAll"), System.Windows.Media.Brushes.Transparent, -1, focus < 0) { IsAll = true })
            .ToArray();
        if (focus >= 0)
        {
            var (_, last, _) = HealthTrendChart.Change(series[focus].Values);
            HealthTrendNowCaption.Text = TF("HealthTrendNowFormat", series[focus].Name);
            HealthTrendNowValue.Text = last is { } value ? DisplayFormat.Bytes((long)value) : "--";
            return;
        }
        // All lines: the sum of every series in the latest recorded hour.
        var latest = Enumerable.Range(0, HealthTrend.Hours.Count)
            .LastOrDefault(hour => series.Any(entry => hour < entry.Values.Count && entry.Values[hour].HasValue), -1);
        HealthTrendNowCaption.Text = TF("HealthTrendNowFormat", T("HealthTrendTotal"));
        HealthTrendNowValue.Text = latest < 0
            ? "--"
            : DisplayFormat.Bytes((long)series.Sum(entry => latest < entry.Values.Count ? entry.Values[latest] ?? 0 : 0));
    }

    /// <summary>
    /// Clicking a legend entry focuses it; "All" (index -1), or the focused entry again, shows every line.
    /// </summary>
    private void HealthTrendLegend_OnMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int index })
            SetHealthTrendFocus(index < 0 || HealthTrend.FocusIndex == index ? -1 : index);
    }

    /// <summary>Hovering a legend entry previews its line (fill and weight) while every line is shown.</summary>
    private void HealthTrendLegend_OnMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int index }) HealthTrend.PreviewIndex = index;
    }

    private void HealthTrendLegend_OnMouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => HealthTrend.PreviewIndex = -1;

    /// <summary>Clicking the chart itself returns to every line.</summary>
    private void HealthTrend_OnMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (HealthTrend.FocusIndex >= 0) SetHealthTrendFocus(-1);
    }

    private void HealthDetailLegend_OnMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: int index }) return;
        _healthDetailFocus = index;
        HealthDetailChart.FocusIndex = index;
        HealthDetailLegend.ItemsSource = HealthDetailChart.Series
            .Select((entry, position) => new HealthLegendItem(entry.Name, entry.Brush, position, position == index)).ToArray();
    }

    private void HealthHeatMetric_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag } || !Enum.TryParse<HealthHeatMetric>(tag, out var metric)) return;
        _healthHeatMetric = metric;
        HealthHeat.Metric = metric;
        SyncHealthHeatMetricButtons(animate: true);
    }

    private void SyncHealthHeatMetricButtons(bool animate)
    {
        var buttons = new (ToggleButton Button, HealthHeatMetric Metric)[]
        {
            (HealthHeatAverageButton, HealthHeatMetric.Average),
            (HealthHeatPeakButton, HealthHeatMetric.Peak),
            (HealthHeatCommitButton, HealthHeatMetric.Commit)
        };
        foreach (var (button, metric) in buttons) button.IsChecked = metric == _healthHeatMetric;
        SegmentIndicator.MoveTo(HealthHeatMetricIndicator, buttons.First(pair => pair.Metric == _healthHeatMetric).Button, animate);
    }

    /// <summary>Clicking a ranked row opens its detail below the list; clicking it again closes it.</summary>
    private void ToggleHealthDetail(int index)
    {
        if (_healthReport is not { } report || index < 0 || index >= report.TopApps.Count) return;
        if (string.Equals(_healthDetailKey, report.TopApps[index].Key, StringComparison.OrdinalIgnoreCase))
        {
            CloseHealthDetail();
            return;
        }
        ShowHealthDetail(index, reveal: true);
    }

    private void HealthDetailClose_OnClick(object sender, RoutedEventArgs e) => CloseHealthDetail();

    private void CloseHealthDetail()
    {
        _healthDetailKey = null;
        HealthTopBars.SelectedIndex = -1;
        HealthDetailPanel.Visibility = Visibility.Collapsed;
    }

    private void ShowHealthDetail(int index, bool reveal)
    {
        if (_healthReport is not { } report || _healthHours is not { } hours || index >= report.TopApps.Count) return;
        var app = report.TopApps[index];
        _healthDetailKey = app.Key;
        HealthTopBars.SelectedIndex = index;

        var (hourStarts, privateBytes, workingSet) = HealthReportBuilder.AppSeries(hours, report.GeneratedAt, report.RangeHours, app.Key);
        var recordedHours = privateBytes.Count(value => value.HasValue);
        HealthDetailTitle.Text = HealthPageNames(report).GetValueOrDefault(app.Key, app.Name);
        HealthDetailSubtitle.Text = TF("HealthDetailSubtitleFormat", recordedHours);

        HealthDetailStats.Children.Clear();
        foreach (var (label, value) in new[]
                 {
                     (T("HealthAveragePrivate"), DisplayFormat.Bytes(app.AveragePrivateBytes)),
                     (T("HealthPeakPrivate"), DisplayFormat.Bytes(app.PeakPrivateBytes)),
                     (T("HealthAverageWorkingSet"), DisplayFormat.Bytes(app.AverageWorkingSetBytes)),
                     (T("HealthForegroundShare"), $"{app.ForegroundShare * 100:0}%")
                 })
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var caption = new TextBlock { Text = label, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            var number = new TextBlock { Text = value, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 0, 0) };
            number.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            cell.Children.Add(caption);
            cell.Children.Add(number);
            HealthDetailStats.Children.Add(cell);
        }

        var series = new[]
        {
            new HealthChartSeries(T("HealthDetailPrivate"), HealthBrush("ChartSeries1Brush"), privateBytes),
            new HealthChartSeries(T("HealthDetailWorkingSet"), HealthBrush("ChartSeries3Brush"), workingSet)
        };
        HealthDetailChart.Hours = hourStarts;
        HealthDetailChart.Series = series;
        _healthDetailFocus = Math.Clamp(_healthDetailFocus, 0, series.Length - 1);
        HealthDetailChart.FocusIndex = _healthDetailFocus;
        HealthDetailLegend.ItemsSource = series.Select((entry, position) => new HealthLegendItem(entry.Name, entry.Brush, position, position == _healthDetailFocus)).ToArray();

        var findings = report.Anomalies
            .Where(anomaly => string.Equals(anomaly.Key, app.Key, StringComparison.OrdinalIgnoreCase))
            .Select(CreateHealthAnomalyRow)
            .Concat(CreateReboundAnomalyRows().Where(row => string.Equals(row.Name, app.Name, StringComparison.CurrentCultureIgnoreCase)))
            .Select(row => TF("HealthDetailFindingFormat", row.KindLabel, row.Evidence))
            .ToArray();
        HealthDetailFindings.Text = findings.Length == 0 ? T("HealthDetailNoFindings") : string.Join(Environment.NewLine, findings);

        var wasHidden = HealthDetailPanel.Visibility != Visibility.Visible;
        HealthDetailPanel.Visibility = Visibility.Visible;
        if (reveal && wasHidden && IsLoaded) Reveal.Show(HealthDetailPanel, rise: 6);
        // Opened by a click: bring it into view instead of leaving it below the fold.
        if (reveal && IsLoaded)
            _ = Dispatcher.BeginInvoke(() => HealthDetailPanel.BringIntoView(), DispatcherPriority.Loaded);
    }

    /// <summary>Hovering a ranked row previews that program's line in the trend chart, when it has one.</summary>
    private void PreviewTopAppInTrend(int index)
    {
        if (HealthTrend.FocusIndex >= 0) return;
        HealthTrend.PreviewIndex = _healthReport is { } report && index >= 0 && index < report.TopApps.Count &&
                                   _healthTrendIndexByKey.TryGetValue(report.TopApps[index].Key, out var series)
            ? series
            : -1;
    }

    /// <summary>
    /// The machine-level finding: memory is often tight, commit nears its limit and trimming keeps
    /// little. Only then is it reported, as one more anomaly; MuseRAM cannot fix this case.
    /// </summary>
    private IEnumerable<HealthAnomalyRow> CreateShortageRows(HealthReport weekly, double? retained)
    {
        // Without learning samples the retention rate is unknown, so no conclusion is drawn.
        if (retained is not { } share || !HealthReportBuilder.SuggestsMoreMemory(weekly, share)) yield break;
        yield return new HealthAnomalyRow(
            "Shortage",
            "Shortage",
            true,
            T("HealthWholeSystem"),
            T("HealthKindShortage"),
            TF("HealthEvidenceShortageFormat", FormatHealthDuration(weekly.MinutesAbove85PerDay), weekly.PeakCommitPercent, (retained ?? 0) * 100),
            T("HealthAdviceShortage"),
            Array.Empty<double>(),
            string.Empty);
    }

    private HealthAnomalyRow CreateHealthAnomalyRow(HealthAnomaly anomaly)
    {
        var id = AnomalyId(anomaly);
        var seenId = $"{id}|{anomaly.From.ToUniversalTime():yyyyMMddHH}";
        return (anomaly.Kind switch
    {
        HealthAnomalyKind.GrowingMemory => new HealthAnomalyRow(
            id, seenId, false,
            anomaly.Name,
            T("HealthKindGrowingMemory"),
            TF("HealthEvidenceGrowingFormat", anomaly.From.LocalDateTime, anomaly.Hours,
                DisplayFormat.Bytes(anomaly.StartValue), DisplayFormat.Bytes(anomaly.EndValue)),
            TF("HealthRuleGrowingFormat", HealthReportBuilder.GrowthMinimumHours,
                DisplayFormat.Bytes(HealthReportBuilder.GrowthMinimumBytes), HealthReportBuilder.GrowthMinimumRatio * 100),
            anomaly.Series,
            T("HealthSeriesHelpPrivate")),
        HealthAnomalyKind.BusyInBackground => new HealthAnomalyRow(
            id, seenId, false,
            anomaly.Name,
            T("HealthKindBusy"),
            // Disk I/O is only worth mentioning when it is what made the app busy.
            anomaly.EndValue >= HealthReportBuilder.BusyIoBytesPerSecond
                ? TF("HealthEvidenceBusyFormat", anomaly.Hours, anomaly.Rate, DisplayFormat.Bytes(anomaly.EndValue))
                : TF("HealthEvidenceBusyCpuFormat", anomaly.Hours, anomaly.Rate),
            TF("HealthRuleBusyFormat", HealthReportBuilder.BusyMinimumHours, HealthReportBuilder.BusyCpuPercent,
                DisplayFormat.Bytes((long)HealthReportBuilder.BusyIoBytesPerSecond)),
            anomaly.Series,
            T("HealthSeriesHelpCpu")),
        HealthAnomalyKind.GrowingHandles => new HealthAnomalyRow(
            id, seenId, false,
            anomaly.Name,
            T("HealthKindHandles"),
            TF("HealthEvidenceHandlesFormat", anomaly.Hours, anomaly.StartValue, anomaly.EndValue),
            TF("HealthRuleHandlesFormat", HealthReportBuilder.HandleMinimumHours,
                HealthReportBuilder.HandleGrowthRatio * 100, HealthReportBuilder.HandleMinimum),
            anomaly.Series,
            T("HealthSeriesHelpHandles")),
        _ => new HealthAnomalyRow(
            id, seenId, false,
            anomaly.Name,
            T("HealthKindLarger"),
            TF("HealthEvidenceLargerFormat", DisplayFormat.Bytes(anomaly.EndValue), DisplayFormat.Bytes(anomaly.StartValue), anomaly.Rate),
            TF("HealthRuleLargerFormat", HealthReportBuilder.UsualMinimumDays, HealthReportBuilder.UsualRatio,
                DisplayFormat.Bytes(HealthReportBuilder.UsualMinimumExtraBytes)),
            anomaly.Series,
            T("HealthSeriesHelpPrivate"))
    }) with
        {
            Period = HealthPeriod(anomaly),
            IsEnded = !anomaly.IsOngoing
        };
    }

    private string HealthPeriod(HealthAnomaly anomaly)
    {
        var from = anomaly.From.LocalDateTime;
        if (anomaly.IsOngoing) return TF("HealthPeriodOngoingFormat", from);
        var to = anomaly.To.LocalDateTime;
        var end = to.Date == from.Date || (to.TimeOfDay == TimeSpan.Zero && to.Date == from.Date.AddDays(1))
            ? to.ToString("HH:mm", CultureInfo.InvariantCulture)
            : to.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        return TF("HealthPeriodEndedFormat", from, end);
    }

    /// <summary>"Trimmed but comes right back": the existing protection suggestions, not a new rule.</summary>
    private IEnumerable<HealthAnomalyRow> CreateReboundAnomalyRows() => _currentProtectionSuggestions
        .GroupBy(suggestion => suggestion.FamilyKey, StringComparer.OrdinalIgnoreCase)
        .Select(group =>
        {
            var suggestion = group.OrderByDescending(item => item.SampleCount).First();
            var name = _families.FirstOrDefault(family =>
                           string.Equals(family.Key, group.Key, StringComparison.OrdinalIgnoreCase))?.DisplayName ??
                       (string.IsNullOrWhiteSpace(suggestion.ExecutablePath)
                           ? T("UnknownApplication")
                           : Path.GetFileNameWithoutExtension(suggestion.ExecutablePath));
            var id = ReboundId(group.Key);
            return new HealthAnomalyRow(
                id,
                id,
                false,
                name,
                T("HealthKindRebound"),
                TF("HealthEvidenceReboundFormat", suggestion.AverageReboundPercent, suggestion.BackoffTriggerCount),
                T("HealthRuleRebound"),
                Array.Empty<double>(),
                string.Empty);
        });

    /// <summary>Share of trimmed memory still free 120 s later, from benefit learning; null without samples.</summary>
    private double? RetainedShare()
    {
        double released = 0, retained = 0;
        foreach (var record in _learningData.Records)
        {
            if (record.ValidSampleCount <= 0 || record.AverageReleasedBytes <= 0) continue;
            released += (double)record.AverageReleasedBytes * record.ValidSampleCount;
            retained += (double)Math.Clamp(record.AverageRetainedBytes, 0, record.AverageReleasedBytes) * record.ValidSampleCount;
        }
        return released > 0 ? retained / released : null;
    }

    private string FormatHealthDuration(double minutes) => minutes >= 60
        ? TF("HealthHoursFormat", minutes / 60)
        : TF("HealthMinutesFormat", Math.Round(minutes));

    /// <summary>Plain text for sharing: names and numbers only, no window titles or paths.</summary>
    private string BuildHealthReportText(
        HealthReport report,
        IReadOnlyList<HealthAnomalyRow> anomalies,
        IReadOnlyList<HealthTopRow> top)
    {
        var text = new StringBuilder();
        text.AppendLine($"{T("HealthReportTextTitle")} · MuseRAM {AppVersion.Current} · {report.GeneratedAt.LocalDateTime:yyyy-MM-dd HH:mm}");
        text.AppendLine(HealthHeadline.Text);
        text.AppendLine(HealthCoverageText.Text);
        text.AppendLine();
        text.AppendLine($"{T("HealthAverageLoad")}: {HealthStatAverage.Text}  {T("HealthPeakLoad")}: {HealthStatPeak.Text}  " +
                        $"{T("HealthTightTime")}: {HealthStatTight.Text}  {T("HealthPeakCommit")}: {HealthStatCommit.Text}");
        if (_currentMemory.TotalPhysicalBytes > 0)
            text.AppendLine($"{T("PhysicalMemory")}: {DisplayFormat.Bytes(_currentMemory.TotalPhysicalBytes)}");
        text.AppendLine();
        text.AppendLine($"[{T("HealthAnomaliesTitle")}]");
        if (anomalies.Count == 0) text.AppendLine(HealthAnomalyEmpty.Text);
        foreach (var anomaly in anomalies)
            text.AppendLine($"- {anomaly.Name} · {anomaly.KindLabel}: {anomaly.Evidence}");
        text.AppendLine();
        text.AppendLine($"[{T("HealthTopAppsTitle")}]");
        foreach (var app in top)
            text.AppendLine($"- {app.Name}: {T("HealthAveragePrivate")} {app.AveragePrivate}, {T("HealthAverageWorkingSet")} {app.AverageWorkingSet}, {T("HealthForegroundShare")} {app.ForegroundShare}");
        text.AppendLine();
        text.AppendLine($"[{T("HealthEffectTitle")}]");
        text.AppendLine($"{T("CumulativeTrim")}: {HealthEffectTrim.Text}  {T("CumulativeNetGain")}: {HealthEffectNetGain.Text}  {T("HealthRetainedShare")}: {HealthEffectRetained.Text}");
        AppendSystemCleanReport(text);
        return text.ToString();
    }

    private void CopyHealthReport_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_healthReportText)) return;
        try
        {
            Clipboard.SetText(_healthReportText);
            ShowToast(T("HealthReportCopied"), kind: ToastKind.Success);
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.ExternalException)
        {
            ShowToast(T("HealthReportCopyFailed"), kind: ToastKind.Warning);
        }
    }

    private async void ClearHealthData_OnClick(object sender, RoutedEventArgs e)
    {
        var confirmation = ShowThemedMessage(
            T("HealthClearData"),
            T("HealthClearDataConfirm"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            affirmativeText: T("DialogClear"),
            negativeText: T("Cancel"),
            destructiveAffirmative: true);
        if (confirmation != MessageBoxResult.Yes) return;
        if ((await _engineClient!.ClearHealthDataAsync()).StateResult is not { Code: StateResultCode.Success }) return;
        _state.Status = T("HealthDataCleared");
        RefreshHealthReport();
        RefreshHealthBadge();
    }
}
