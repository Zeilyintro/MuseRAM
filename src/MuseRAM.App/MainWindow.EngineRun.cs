using System.Windows.Threading;
using MuseRAM.Core;

namespace MuseRAM.App;

public partial class MainWindow
{
    private sealed class EngineRunHooks(
        MainWindow window,
        ProcessRow? target,
        ProtectedOptimizationTarget? protectedTarget) : IEngineRunHooks
    {
        public bool IsBusy => window._state.IsBusy;
        public long LongIdleEpisodeId => window._awayEpisode.EpisodeId;
        public string CurrentBuildId => MainWindow.CurrentBuildId;
        public string? TargetDisplayName => target?.Name ?? protectedTarget?.DisplayName;
        public IReadOnlySet<string> CappedComponentKeys => window._memoryCaps.CappedComponentKeys;
        public IReadOnlySet<string> FrozenComponentKeys => window._freezes.FrozenComponentKeys;
        public void SetBusy(bool busy) => window.SetBusyState(busy);
        public UiYield YieldForRender() =>
            new(continuation => Dispatcher.Yield(DispatcherPriority.Render).GetAwaiter().OnCompleted(continuation));
        public Task<bool> RefreshSnapshotAsync() => window.RefreshSnapshotAsync(waitForCurrentRefresh: true);
        public ProcessFamilySnapshot[] ResolveTargetFamilies() => target is not null
            ? window.ResolveCurrentTargetFamily(target) is { } selectedFamily
                ? new[] { selectedFamily }
                : Array.Empty<ProcessFamilySnapshot>()
            : protectedTarget is not null
                ? window.ResolveProtectedTargetFamilies(protectedTarget)
                : Array.Empty<ProcessFamilySnapshot>();
        public bool ConfirmForegroundOptimization(string? targetDisplayName) => window.ShowRiskConfirmation(
            window.T("ForegroundOptimizationConfirmTitle"),
            window.TF("ForegroundOptimizationConfirmFormat", targetDisplayName),
            window.T("OptimizeThisApplication"));
        public void ReportStatus(string key, params object?[] args) =>
            window._state.Status = args.Length == 0 ? window.T(key) : window.TF(key, args);
        public void ReportPlan(OptimizationPlan plan) => window._state.Status = window.FormatPlan(plan);
        public void ReportResultFallback(string key) => window._state.LastResult = window.T(key);
        public void ReportMetric(string metric, long? bytes)
        {
            var text = bytes is { } value ? FormatMetricBytes(value) : "--";
            switch (metric)
            {
                case "RecentTrim": window._state.RecentTrim = text; break;
                case "BoostNetGain": window._state.BoostNetGain = text; break;
                case "CumulativeTrim": window._state.CumulativeTrim = text; break;
                case "CumulativeNetGain": window._state.CumulativeNetGain = text; break;
            }
        }
        public void ReportResult(EngineHost.OptimizationResultDisplay result) =>
            window._state.LastResult = window.FormatOptimizationResult(result);
        public void ShowNoCandidatesDialog(
            OptimizationPlan plan, ProcessFamilySnapshot[] targetFamilies, string? targetDisplayName) =>
            window.ShowNoCandidatesDialog(targetFamilies.Length == 0
                ? null
                : window.FormatSelectedApplicationExclusion(
                    plan, targetDisplayName ?? targetFamilies[0].DisplayName));
        public void ShowGlobalReclaimNoTargets() =>
            window.ShowThemedMessage(window.T("GlobalReclaim"), window.T("GlobalReclaimNoTargets"));
        public string? SummarizeSkipReasons(IReadOnlyList<string> reasons) => window.SummarizeSkipReasons(reasons);
        public string Text(string key, params object?[] args) => args.Length == 0 ? window.T(key) : window.TF(key, args);
        public string FormatApplicationRulePlanReason(int candidateCount) => candidateCount > 0
            ? $"应用优化规则找到 {candidateCount} 个目标。"
            : "应用优化规则当前没有可处理目标。";
        public DateTimeOffset ApplicationRuleMuseRamStartedAt() => window.ApplicationRuleMuseRamStartedAt();
        public void RecordLongIdleOptimization(long episodeId, int succeeded)
        {
            window.ObserveLongIdlePresence();
            window._awayEpisode.RecordOptimization(episodeId, succeeded);
        }
        public void AddHistory(string key, params object?[] args) => window.AddHistory(key, args);
        public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args) =>
            window.AddHistoryNested(key, nestedKey, args);
        public void AddOptimizationResultHistory(string key, long workingSetReduction, long netAvailable) =>
            window.AddHistoryNested(key, "OptimizationResultFormat",
                new object?[] { DisplayFormat.Bytes(workingSetReduction), SignedBytes(netAvailable) });
        public void UpdateApplicationReboundSummary() => window.UpdateApplicationReboundSummary();
        public void UpdateMetrics(MemorySnapshot memory) => window.UpdateMetrics(memory);
        public void UpdateMonitoringInterval() => window.UpdateMonitoringInterval();
    }
}
