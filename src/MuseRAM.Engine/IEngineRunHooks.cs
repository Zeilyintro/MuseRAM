using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed record ProtectedOptimizationTarget(
    string FamilyKey,
    string DisplayName,
    IReadOnlyList<string> ExecutablePaths);

// Engine-owned execution context. Production implementations never call a window.
public interface IEngineRunHooks
{
    void BeginRun(string runId) { }
    void EndRun() { }
    void SetRunResult(Protocol.EngineRunResultCode code) { }
    bool IsBusy { get; }
    long LongIdleEpisodeId { get; }
    string CurrentBuildId { get; }
    string? TargetDisplayName { get; }
    void SetBusy(bool busy);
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
    string Text(string key, params object?[] args) => throw new NotSupportedException("Legacy test fixture hook.");
    string? SummarizeSkipReasons(IReadOnlyList<string> reasons);
    void RecordLongIdleOptimization(long episodeId, int succeeded);
    void AddHistory(string key, params object?[] args);
    void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args);
    void AddOptimizationResultHistory(string key, long workingSetReduction, long netAvailable);
    void UpdateApplicationReboundSummary();
    void UpdateMetrics(MemorySnapshot memory);
    void UpdateMonitoringInterval();
}
