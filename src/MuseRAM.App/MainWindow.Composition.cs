using System.Windows;
using System.Windows.Controls.Primitives;
using MuseRAM.Core;
using Brush = System.Windows.Media.Brush;

namespace MuseRAM.App;

public sealed record HealthCompositionLegendItem(string Name, Brush Brush, string Share, string Help);

/// <summary>A short characteristic tag under the report headline. Kind: Good, Warning or Neutral.</summary>
public sealed record HealthTag(string Text, string Kind, string Help);

// Memory composition on the health page: where physical memory is, live while the page is
// visible (read on every process capture, a couple of cheap system calls) or averaged over the
// selected range from the hourly records. Also the characteristic tags under the headline.
public partial class MainWindow
{
    private readonly MemoryCompositionReader _compositionReader = new();
    // Product names read from the executables, by family key (null when there is none).
    private readonly Dictionary<string, string?> _productNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The program's own product name (e.g. "Claude Code"), read once while it runs; null when unknown.</summary>
    private string? HealthProductName(string key)
    {
        if (_productNames.TryGetValue(key, out var cached)) return cached;
        var path = _families
            .FirstOrDefault(family => string.Equals(family.Key, key, StringComparison.OrdinalIgnoreCase))?
            .Processes.Select(process => process.ExecutablePath)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (path is null) return null; // not running now; try again when it is
        string? name = null;
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            name = string.IsNullOrWhiteSpace(info.ProductName) ? info.FileDescription : info.ProductName;
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        _productNames[key] = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        return _productNames[key];
    }

    /// <summary>
    /// Display names for every program the report page can show (report, trend, heat cells, and
    /// what is running now), resolved together so a program reads the same everywhere.
    /// </summary>
    private IReadOnlyDictionary<string, string> HealthPageNames(HealthReport? report, IEnumerable<(string Key, string Name)>? extra = null)
    {
        var entries = new List<(string Key, string Name)>();
        if (report is not null)
        {
            entries.AddRange(report.TopApps.Select(app => (app.Key, app.Name)));
            entries.AddRange(report.Trend.Series.Where(series => !series.IsOther).Select(series => (series.Key, series.Name)));
            entries.AddRange(report.Anomalies.Select(anomaly => (anomaly.Key, anomaly.Name)));
            entries.AddRange(report.Heat.SelectMany(day => day.Cells)
                .Where(cell => cell is { TopAppKey: not null, TopAppName: not null })
                .Select(cell => (cell!.TopAppKey!, cell.TopAppName!)));
        }
        if (extra is not null) entries.AddRange(extra);
        return HealthNames.Resolve(entries, HealthProductName, T("HealthNameSuffixFormat"));
    }
    private MemoryComposition? _currentComposition;
    private bool _compositionAverage;

    /// <summary>Reads the composition for this capture; it is also folded into the hourly record.</summary>
    private MemoryComposition? ReadComposition()
    {
        try
        {
            _currentComposition = _compositionReader.Read(_currentMemory, _processSampler.LastCaptureTotals);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Memory composition could not be read.", exception);
            _currentComposition = null;
        }
        if (!_compositionAverage && HealthPage.IsVisible) RenderComposition();
        return _currentComposition;
    }

    private void HealthCompositionMode_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag }) return;
        _compositionAverage = tag == "Average";
        SyncCompositionModeButtons(animate: true);
        RenderComposition();
    }

    private void SyncCompositionModeButtons(bool animate)
    {
        HealthCompositionLiveButton.IsChecked = !_compositionAverage;
        HealthCompositionAverageButton.IsChecked = _compositionAverage;
        SegmentIndicator.MoveTo(HealthCompositionModeIndicator,
            _compositionAverage ? HealthCompositionAverageButton : HealthCompositionLiveButton, animate);
    }

    private void RenderComposition()
    {
        SyncCompositionModeButtons(animate: true);
        HealthCompositionDescription.Text = T(_compositionAverage ? "HealthCompositionAverageDescription" : "HealthCompositionLiveDescription");

        long processes, kernel, compression, shared, modified, standby, free;
        bool hasLists;
        var topApps = _healthReport?.TopApps ?? Array.Empty<HealthTopApp>();
        // Named processes: on average, the report's top consumers; now, whatever uses the most
        // private memory at this moment (a top consumer that is not running would otherwise be
        // missing and the current heavy apps hidden in "other processes").
        var top = new List<(string Key, string Name, long Bytes, IReadOnlyList<(string Label, string Value)> Details)>();
        IReadOnlyList<(string Label, string Value)> otherDetails = Array.Empty<(string, string)>();
        if (_compositionAverage)
        {
            if (_healthReport?.AverageComposition is not { } average)
            {
                ShowCompositionEmpty(T("HealthCompositionAverageEmpty"));
                return;
            }
            (processes, kernel, compression, shared, modified, standby, free, hasLists) =
                (average.Processes, average.Kernel, average.Compression, average.SharedOther, average.Modified, average.Standby, average.Free, average.HasLists);
            var averageNames = HealthPageNames(_healthReport);
            top.AddRange(topApps.Select(app => (app.Key, averageNames.GetValueOrDefault(app.Key, app.Name), app.AveragePrivateWorkingSetBytes,
                (IReadOnlyList<(string, string)>)new[]
                {
                    (T("HealthCompositionPrivateWorkingSet"), DisplayFormat.Bytes(app.AveragePrivateWorkingSetBytes)),
                    (T("HealthCompositionWorkingSet"), DisplayFormat.Bytes(app.AverageWorkingSetBytes))
                })));
        }
        else
        {
            if (_currentComposition is not { } now)
            {
                ShowCompositionEmpty(T("HealthCompositionLiveEmpty"));
                return;
            }
            (processes, kernel, compression, shared, modified, standby, free, hasLists) =
                (now.Processes, now.Kernel, now.Compression, now.SharedOther, now.Modified, now.Standby, now.Free, now.HasLists);
            var ranked = _families
                .Select(family => (family.Key, family.DisplayName,
                    Private: family.Processes.Sum(process => Math.Max(0, process.PrivateWorkingSetBytes)),
                    WorkingSet: family.WorkingSetBytes))
                .Where(entry => entry.Private > 0)
                .OrderByDescending(entry => entry.Private)
                .ToArray();
            var shown = ranked.Take(11).ToArray();
            var names = HealthPageNames(_healthReport, shown.Select(entry => (entry.Key, entry.DisplayName)));
            ranked = ranked.Select(entry => entry with { DisplayName = names.GetValueOrDefault(entry.Key, entry.DisplayName) }).ToArray();
            top.AddRange(ranked.Take(5).Select(entry => (entry.Key, entry.DisplayName, entry.Private,
                (IReadOnlyList<(string, string)>)new[]
                {
                    (T("HealthCompositionPrivateWorkingSet"), DisplayFormat.Bytes(entry.Private)),
                    (T("HealthCompositionWorkingSet"), DisplayFormat.Bytes(entry.WorkingSet))
                })));
            // What "other processes" holds, largest first, so the merged part is not a black box.
            var listed = ranked.Skip(5).Take(6)
                .Select(entry => (entry.DisplayName, DisplayFormat.Bytes(entry.Private)))
                .ToList();
            // System processes (svchost, explorer, ...) are not in the app list; show what they and
            // the smaller apps add up to, so the rows account for the whole part.
            var rest = now.Processes - ranked.Take(5).Sum(entry => entry.Private) - ranked.Skip(5).Take(6).Sum(entry => entry.Private);
            if (rest > 0) listed.Add((T("HealthCompositionSystemProcesses"), DisplayFormat.Bytes(rest)));
            otherDetails = listed;
        }

        // Never let the named processes exceed the measured process total.
        var topSum = 0L;
        for (var index = 0; index < top.Count; index++)
        {
            var bytes = Math.Max(0, Math.Min(top[index].Bytes, processes - topSum));
            top[index] = top[index] with { Bytes = bytes };
            topSum += bytes;
        }
        // Colour follows the process: a report top consumer keeps its trend-chart colour; others
        // take the colours left over, in order.
        string[] seriesKeys = { "ChartSeries1Brush", "ChartSeries2Brush", "ChartSeries3Brush", "ChartSeries4Brush", "ChartSeries5Brush" };
        var colourOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < topApps.Count && index < seriesKeys.Length; index++) colourOf.TryAdd(topApps[index].Key, index);
        var used = new HashSet<int>(top.Where(entry => colourOf.ContainsKey(entry.Key)).Select(entry => colourOf[entry.Key]));
        var parts = new List<HealthCompositionPart>();
        foreach (var entry in top)
        {
            if (entry.Bytes <= 0) continue;
            if (!colourOf.TryGetValue(entry.Key, out var colour))
            {
                colour = Enumerable.Range(0, seriesKeys.Length).FirstOrDefault(index => !used.Contains(index));
                used.Add(colour);
            }
            parts.Add(new HealthCompositionPart("app:" + entry.Key, entry.Name, entry.Bytes, HealthBrush(seriesKeys[colour]), T("HealthCompositionAppHelp")) { Details = entry.Details });
        }
        void Add(string key, long bytes, string brush, string help)
        {
            if (bytes > 0) parts.Add(new HealthCompositionPart(key, T(key), bytes, HealthBrush(brush), T(help)));
        }
        Add("HealthCompositionOtherProcesses", processes - topSum, "ChartOtherBrush", "HealthCompositionOtherProcessesHelp");
        if (otherDetails.Count > 0 && parts.LastOrDefault() is { Key: "HealthCompositionOtherProcesses" } other)
            parts[^1] = other with { Details = otherDetails };
        Add("HealthCompositionKernel", kernel, "CompositionKernelBrush", "HealthCompositionKernelHelp");
        Add("HealthCompositionCompression", compression, "CompositionCompressionBrush", "HealthCompositionCompressionHelp");
        Add("HealthCompositionShared", shared, "CompositionSharedBrush", "HealthCompositionSharedHelp");
        Add("HealthCompositionModified", modified, "CompositionModifiedBrush", "HealthCompositionModifiedHelp");
        Add("HealthCompositionStandby", standby, "CompositionStandbyBrush", "HealthCompositionStandbyHelp");
        Add(hasLists ? "HealthCompositionFreePart" : "HealthCompositionAvailablePart", free, "CompositionFreeBrush",
            hasLists ? "HealthCompositionFreeHelp" : "HealthCompositionAvailableHelp");

        var total = Math.Max(1d, parts.Sum(part => (double)part.Bytes));
        HealthComposition.Parts = parts;
        HealthCompositionLegend.ItemsSource = parts
            .Select(part => new HealthCompositionLegendItem(part.Name, part.Brush, $"{part.Bytes / total * 100:0}%", part.Description))
            .ToArray();
        HealthCompositionInUse.Text = DisplayFormat.Bytes(processes + kernel + compression + shared);
        HealthCompositionCache.Text = hasLists ? DisplayFormat.Bytes(standby) : "--";
        HealthCompositionFree.Text = DisplayFormat.Bytes(free);
        HealthComposition.Visibility = HealthCompositionLegend.Visibility = Visibility.Visible;
        // Older hourly records have no per-process private working set, so the named processes
        // only appear in the average once new records exist; say so instead of showing grey only.
        var note = !hasLists
            ? T("HealthCompositionNoLists")
            : _compositionAverage && topApps.Count > 0 && topSum == 0 ? T("HealthCompositionTopPending") : string.Empty;
        HealthCompositionEmpty.Text = note;
        HealthCompositionEmpty.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowCompositionEmpty(string text)
    {
        HealthComposition.Visibility = HealthCompositionLegend.Visibility = Visibility.Collapsed;
        HealthCompositionInUse.Text = HealthCompositionCache.Text = HealthCompositionFree.Text = "--";
        HealthCompositionEmpty.Text = text;
        HealthCompositionEmpty.Visibility = Visibility.Visible;
    }

    /// <summary>Characteristic tags for the headline; at most five, warnings first.</summary>
    private IReadOnlyList<HealthTag> CreateHealthTags(HealthReport report, HealthReport weekly)
    {
        var tags = new List<HealthTag>();
        if (!report.HasData) return tags;
        // Only a near-full commit is a warning: it can make programs fail whatever the usage.
        // High load and per-program observations depend on how the machine is used, so they are neutral.
        if (report.MinutesAbove85PerDay >= 60) tags.Add(new HealthTag(T("HealthTagFrequentHighLoad"), "Neutral", T("HealthTagFrequentHighLoadHelp")));
        if (report.PeakCommitPercent >= 85) tags.Add(new HealthTag(T("HealthTagCommitTight"), "Warning", T("HealthTagCommitTightHelp")));
        var acknowledged = _settings.HealthAcknowledgedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var open = weekly.Anomalies.Where(anomaly => !acknowledged.Contains(AnomalyId(anomaly))).ToArray();
        if (open.Any(anomaly => anomaly.Kind is HealthAnomalyKind.GrowingMemory or HealthAnomalyKind.GrowingHandles))
            tags.Add(new HealthTag(T("HealthTagLeak"), "Neutral", T("HealthTagLeakHelp")));
        if (open.Any(anomaly => anomaly.Kind == HealthAnomalyKind.BusyInBackground))
            tags.Add(new HealthTag(T("HealthTagBackgroundBusy"), "Neutral", T("HealthTagBackgroundBusyHelp")));
        if (report.AverageLoadPercent < 60 && report.MinutesAbove85PerDay < 10)
            tags.Add(new HealthTag(T("HealthTagPlenty"), "Good", T("HealthTagPlentyHelp")));
        if (_currentComposition is { HasLists: true } composition && composition.Total > 0)
        {
            if (composition.Standby >= composition.Total * 0.2)
                tags.Add(new HealthTag(T("HealthTagCacheAmple"), "Good", T("HealthTagCacheAmpleHelp")));
            if (composition.Compression >= composition.Total * 0.08)
                tags.Add(new HealthTag(T("HealthTagCompression"), "Neutral", T("HealthTagCompressionHelp")));
        }
        if (weekly.Anomalies.Count == 0 && weekly.CoveredHours >= 24)
            tags.Add(new HealthTag(T("HealthTagStable"), "Good", T("HealthTagStableHelp")));
        if (weekly.DaysWithData < 3)
            tags.Add(new HealthTag(T("HealthTagCollecting"), "Neutral", T("HealthTagCollectingHelp")));
        return tags.Take(5).ToArray();
    }
}
