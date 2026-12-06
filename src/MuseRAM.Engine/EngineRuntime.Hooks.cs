using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineRuntime
{
    // A lazy factory avoids constructing event DTOs when no protocol client is attached.
    internal event Action<Func<EngineEvent>>? RunEvent;
    internal void PublishRunEvent(Func<EngineEvent> create) => RunEvent?.Invoke(create);

    private sealed class RuntimeRunHooks(EngineRuntime runtime,
        OptimizeCommand? command = null) : IEngineRunHooks
    {
        private EngineHost Engine => runtime._engine;
        private UiLanguage Language => UiLanguageCatalog.FromCode(Engine.Settings.LanguageCode);
        public EngineRunResult Result { get; private set; } = new(EngineRunResultCode.Completed);
        public bool IsBusy => runtime.IsBusy;
        public long LongIdleEpisodeId => Engine.AwayEpisode.EpisodeId;
        public string CurrentBuildId => runtime._currentBuildId;
        public string? TargetDisplayName => command?.Target?.DisplayName;
        public void SetBusy(bool busy) => runtime.SetBusy(busy);
        public Task<bool> RefreshSnapshotAsync() => runtime.RefreshSnapshotAsync(waitForCurrentRefresh: true);
        public ProcessFamilySnapshot[] ResolveTargetFamilies() => Engine.ResolveOptimizationTarget(command?.Target);
        public bool ConfirmForegroundOptimization(string? name)
        {
            if (command?.ForegroundConfirmed == true) return true;
            SetRunResult(EngineRunResultCode.NeedsForegroundConfirmation);
            return false;
        }
        private string? _runId;
        public void BeginRun(string runId)
        {
            _runId = runId;
            runtime.PublishRunEvent(() => new(EngineEventKind.RunStarted, RunId: runId));
        }
        public void EndRun() => runtime.PublishRunEvent(() => new(EngineEventKind.RunCompleted, RunId: _runId, RunResult: Result.Code));
        public void SetRunResult(EngineRunResultCode code) => Result = new(code, command?.Target, TargetDisplayName);
        public void ReportStatus(string key, params object?[] args) => runtime.PublishRunEvent(() =>
            new(EngineEventKind.Status, key, args.Select(EngineTextArgument.From).ToArray()));
        public void ReportPlan(OptimizationPlan plan) => runtime.PublishRunEvent(() =>
            new(EngineEventKind.Plan, Plan: EnginePlanSummary.From(plan)));
        public void ReportResultFallback(string key) => runtime.PublishRunEvent(() => new(EngineEventKind.ResultFallback, key));
        public void ReportMetric(string metric, long? bytes) => runtime.PublishRunEvent(() => new(EngineEventKind.Metric, metric, Bytes: bytes));
        public void ReportResult(EngineHost.OptimizationResultDisplay result) => runtime.PublishRunEvent(() =>
            new(EngineEventKind.Result, Result: new(result.WorkingSetReductionBytes, result.NetAvailableBytes)));
        public void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targets, string? name) =>
            Result = new(EngineRunResultCode.NoCandidates, command?.Target,
                targets.Length == 0 ? null : name ?? targets[0].DisplayName, EnginePlanSummary.From(plan));
        public void ShowGlobalReclaimNoTargets() => SetRunResult(EngineRunResultCode.NoTargets);
        public string? SummarizeSkipReasons(IReadOnlyList<string> reasons) => reasons.Count == 0 ? null
            : reasons.GroupBy(RunHistoryText.Classify).OrderByDescending(group => group.Count()).First().Key;
        public void RecordLongIdleOptimization(long episodeId, int succeeded)
        {
            Engine.ObserveLongIdlePresence();
            Engine.AwayEpisode.RecordOptimization(episodeId, succeeded);
        }
        public void AddHistory(string key, params object?[] args) => AddHistory(ActivityHistoryEntry.Create(key, args));
        public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args)
        {
            // History's existing schema stores localized summary arguments. Resolve only at this storage boundary.
            if (nestedKey == "OptimizationNoSuccessfulRequestsWithReason" && args.Count == 2 && args[1] is string code)
                args = new object?[] { args[0], RunHistoryText.ResolveSkipCode(code, Language) };
            AddHistory(ActivityHistoryEntry.Create(key, new object?[] { string.Empty }, nestedKey, args));
        }
        public void AddOptimizationResultHistory(string key, long reduction, long net) =>
            AddHistoryNested(key, "OptimizationResultFormat", new object?[] { DisplayFormat.Bytes(reduction), DisplayFormat.SignedBytes(net) });
        private void AddHistory(ActivityHistoryEntry entry)
        {
            Engine.InsertActivityHistory(entry);
            Engine.SaveActivityHistory();
            Engine.DiagnosticLog.Info(RunHistoryText.Format(entry, Language));
            runtime.PublishRunEvent(() => new(EngineEventKind.HistoryAdded));
        }
        public void UpdateApplicationReboundSummary() => runtime.PublishRunEvent(() => new(EngineEventKind.ApplicationReboundSummary));
        public void UpdateMetrics(MemorySnapshot memory)
        {
            if (Engine.ReboundTracker.HasResult) Engine.ReboundTracker.Observe(memory, DateTimeOffset.Now);
            Engine.ObserveLongIdlePresence();
        }
        public void UpdateMonitoringInterval() => runtime.UpdateMonitoringInterval();
    }
}
