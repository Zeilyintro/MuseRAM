using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed record ProtectedOptimizationTarget(
    string FamilyKey,
    string DisplayName,
    IReadOnlyList<string> ExecutablePaths);

// Each call gets its own UI context; callbacks stay on the original synchronization context.
public interface IEngineRunHooks
{
    bool IsBusy { get; }
    long LongIdleEpisodeId { get; }
    string CurrentBuildId { get; }
    string? TargetDisplayName { get; }
    IReadOnlySet<string> CappedComponentKeys { get; }
    IReadOnlySet<string> FrozenComponentKeys { get; }
    void SetBusy(bool busy);
    UiYield YieldForRender();
    Task<bool> RefreshSnapshotAsync();
    ProcessFamilySnapshot[] ResolveTargetFamilies();
    bool ConfirmForegroundOptimization(string? targetDisplayName);
    void ReportStatus(string key, params object?[] args);
    void ReportPlan(OptimizationPlan plan);
    void ReportResultFallback(string key);
    void ReportMetric(string metric, long? bytes);
    void ReportResult(EngineHost.OptimizationResultDisplay result);
    void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targetFamilies, string? targetDisplayName);
    void ShowGlobalReclaimNoTargets();
    string? SummarizeSkipReasons(IReadOnlyList<string> reasons);
    string Text(string key, params object?[] args);
    string FormatApplicationRulePlanReason(int candidateCount);
    DateTimeOffset ApplicationRuleMuseRamStartedAt();
    void RecordLongIdleOptimization(long episodeId, int succeeded);
    void AddHistory(string key, params object?[] args);
    void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args);
    void AddOptimizationResultHistory(string key, long workingSetReduction, long netAvailable);
    void UpdateApplicationReboundSummary();
    void UpdateMetrics(MemorySnapshot memory);
    void UpdateMonitoringInterval();
}
