using MuseRAM.Core;

namespace MuseRAM.App;

internal sealed partial class EnginePocHost
{
    public bool IsBusy => _busy;
    public void SetBusy(bool busy) => _busy = busy;
    public long LongIdleEpisodeId => _engine.AwayEpisode.EpisodeId;
    public string CurrentBuildId => typeof(EnginePocHost).Assembly.ManifestModule.ModuleVersionId.ToString("N");
    public string? TargetDisplayName => null;
    public IEngineObservationHooks ObservationHooks => this;
    public IEngineRunHooks CreateRunHooks() => this;

    public UiYield YieldForRender()
    {
        var context = SynchronizationContext.Current ?? throw new InvalidOperationException("Engine PoC requires its STA synchronization context.");
        return new UiYield(continuation => context.Post(_ => continuation(), null));
    }

    Task<bool> IEngineRunHooks.RefreshSnapshotAsync() =>
        // RunDueWork owns the gate already. Busy is set before a global reclaim asks for
        // its fresh sample; running that sample under the existing gate avoids self-waiting.
        _busy && _refreshGate.CurrentCount == 0
            ? ObserveAndRunAsync()
            : RefreshSnapshotAsync(waitForCurrentRefresh: true);

    public ProcessFamilySnapshot[] ResolveTargetFamilies() => Array.Empty<ProcessFamilySnapshot>();
    public bool ConfirmForegroundOptimization(string? targetDisplayName)
    {
        Log.Warning("Engine PoC refused an unexpected foreground optimization confirmation.");
        return false;
    }

    public void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targetFamilies, string? targetDisplayName) =>
        Log.Info("Engine PoC: no optimization candidates.");
    public void ShowGlobalReclaimNoTargets() => Log.Info("Engine PoC: no global reclaim targets.");

    public string Text(string key, params object?[] args)
    {
        var texts = UiTextCatalog.For(UiLanguageCatalog.FromCode(_engine.Settings.LanguageCode));
        var text = texts.GetValueOrDefault(key, key);
        return args.Length == 0 ? text : string.Format(text, args);
    }

    public string? SummarizeSkipReasons(IReadOnlyList<string> reasons)
    {
        if (reasons.Count == 0) return null;
        var top = reasons.GroupBy(Classify).OrderByDescending(group => group.Count()).First();
        return top.Key == "foreground" ? Text("SkipReasonForeground")
            : top.Key == "window" ? Text("SkipReasonVisibleWindow")
            : top.Key == "identity" ? Text("SkipReasonIdentity") : top.First();

        static string Classify(string reason) =>
            reason.StartsWith("应用已切换到前台", StringComparison.Ordinal) ? "foreground"
            : reason.StartsWith("应用已有可见或最小化窗口", StringComparison.Ordinal) ? "window"
            : reason.Contains("PID 已属于另一个进程", StringComparison.Ordinal) ? "identity" : reason;
    }

    public string FormatApplicationRulePlanReason(int candidateCount) => candidateCount > 0
        ? $"应用优化规则找到 {candidateCount} 个目标。"
        : "应用优化规则当前没有可处理目标。";

    public TimeSpan CurrentSessionUptime()
    {
        var currentProcessUptime = StopwatchElapsed();
        return _restoredSessionUptime > TimeSpan.MaxValue - currentProcessUptime
            ? TimeSpan.MaxValue : _restoredSessionUptime + currentProcessUptime;
    }

    private TimeSpan StopwatchElapsed() => System.Diagnostics.Stopwatch.GetElapsedTime(_sessionStartedTimestamp);
    public DateTimeOffset ApplicationRuleMuseRamStartedAt() => _museRamStartedAt - _restoredSessionUptime;
    public void RecordLongIdleOptimization(long episodeId, int succeeded)
    {
        _engine.ObserveLongIdlePresence();
        _engine.AwayEpisode.RecordOptimization(episodeId, succeeded);
    }

    public bool TryUpdateSettings(Action<LocalSettings> mutate)
    {
        var result = _engine.TryUpdateSettings(mutate);
        if (result.Succeeded) return true;
        Log.Error("Unable to save settings.", result.Error!);
        return false;
    }

    public void AddHistory(string key, params object?[] args) => AddHistory(ActivityHistoryEntry.Create(key, args));
    public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args) =>
        AddHistory(ActivityHistoryEntry.Create(key, new object?[] { string.Empty }, nestedKey, args));
    public void AddOptimizationResultHistory(string key, long workingSetReduction, long netAvailable) =>
        AddHistoryNested(key, "OptimizationResultFormat", new object?[]
        {
            DisplayFormat.Bytes(workingSetReduction),
            netAvailable >= 0 ? $"+{DisplayFormat.Bytes(netAvailable)}" : $"-{DisplayFormat.Bytes(Math.Abs(netAvailable))}"
        });

    private void AddHistory(ActivityHistoryEntry entry)
    {
        _engine.InsertActivityHistory(entry);
        _engine.SaveActivityHistory();
        Log.Info(entry.Format(UiLanguageCatalog.FromCode(_engine.Settings.LanguageCode)));
    }

    private readonly MemoryCompositionReader _compositionReader = new();
    public MemoryComposition? ReadComposition()
    {
        try { return _compositionReader.Read(_engine.CurrentMemory, _engine.ProcessSampler.LastCaptureTotals); }
        catch (Exception exception)
        {
            Log.Warning("Memory composition could not be read.", exception);
            return null;
        }
    }

    public bool IsHealthWindowVisible => false;
    public void AfterThaw(IReadOnlyList<ThawResult> results, bool announce) { }
    public void KeepHealthSelfReading() { }
    public void AfterHealthStored() { }
    public void AfterRuleStatesObserved() { }
    public void AfterReboundHistoryObserved() { }
    public void AfterBenefitLearningObserved() { }
    public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory) => UpdateMetricsIfDue(memory);
    public void ReportStatus(string key, params object?[] args) { }
    public void ReportPlan(OptimizationPlan plan) { }
    public void ReportResultFallback(string key) { }
    public void ReportMetric(string metric, long? bytes) { }
    public void ReportResult(EngineHost.OptimizationResultDisplay result) { }
    public void UpdateApplicationReboundSummary() { }
    // These two observations were embedded in the window's metric rendering. They mutate
    // tracker state, so the headless version must keep them even though it renders no text.
    public void UpdateMetrics(MemorySnapshot memory)
    {
        if (_engine.ReboundTracker.HasResult) _engine.ReboundTracker.Observe(memory, DateTimeOffset.Now);
        _engine.ObserveLongIdlePresence();
    }

    private DateTimeOffset? _lastMemoryMetricsAt;
    private void UpdateMetricsIfDue(MemorySnapshot memory)
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastMemoryMetricsAt.HasValue && now - _lastMemoryMetricsAt.Value < TimeSpan.FromSeconds(2.5)) return;
        _lastMemoryMetricsAt = now;
        UpdateMetrics(memory);
    }
}
