using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineRuntime
{
    private sealed class RuntimeRunHooks(EngineRuntime runtime, IEngineRunHooks display) : IEngineRunHooks
    {
        public bool IsBusy => runtime.IsBusy;
        public long LongIdleEpisodeId => display.LongIdleEpisodeId;
        public string CurrentBuildId => display.CurrentBuildId;
        public string? TargetDisplayName => display.TargetDisplayName;
        public void SetBusy(bool busy) => runtime.SetBusy(busy);
        public UiYield YieldForRender() => display.YieldForRender();
        public Task<bool> RefreshSnapshotAsync() => runtime.RefreshSnapshotAsync(waitForCurrentRefresh: true);
        public ProcessFamilySnapshot[] ResolveTargetFamilies() => display.ResolveTargetFamilies();
        public bool ConfirmForegroundOptimization(string? targetDisplayName) => display.ConfirmForegroundOptimization(targetDisplayName);
        public void ReportStatus(string key, params object?[] args) => display.ReportStatus(key, args);
        public void ReportPlan(OptimizationPlan plan) => display.ReportPlan(plan);
        public void ReportResultFallback(string key) => display.ReportResultFallback(key);
        public void ReportMetric(string metric, long? bytes) => display.ReportMetric(metric, bytes);
        public void ReportResult(EngineHost.OptimizationResultDisplay result) => display.ReportResult(result);
        public void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targetFamilies, string? targetDisplayName) => display.ShowNoCandidatesDialog(plan, targetFamilies, targetDisplayName);
        public void ShowGlobalReclaimNoTargets() => display.ShowGlobalReclaimNoTargets();
        public string? SummarizeSkipReasons(IReadOnlyList<string> reasons) => display.SummarizeSkipReasons(reasons);
        public string Text(string key, params object?[] args) => display.Text(key, args);
        public string FormatApplicationRulePlanReason(int candidateCount) => display.FormatApplicationRulePlanReason(candidateCount);
        public DateTimeOffset ApplicationRuleMuseRamStartedAt() => runtime.ApplicationRuleMuseRamStartedAt();
        public void RecordLongIdleOptimization(long episodeId, int succeeded) => display.RecordLongIdleOptimization(episodeId, succeeded);
        public void AddHistory(string key, params object?[] args) => display.AddHistory(key, args);
        public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args) => display.AddHistoryNested(key, nestedKey, args);
        public void AddOptimizationResultHistory(string key, long workingSetReduction, long netAvailable) => display.AddOptimizationResultHistory(key, workingSetReduction, netAvailable);
        public void UpdateApplicationReboundSummary() => display.UpdateApplicationReboundSummary();
        public void UpdateMetrics(MemorySnapshot memory) => display.UpdateMetrics(memory);
        public void UpdateMonitoringInterval() => runtime.UpdateMonitoringInterval();
    }
}
