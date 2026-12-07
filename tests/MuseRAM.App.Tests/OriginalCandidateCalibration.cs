using System.Reflection;
using MuseRAM.Core;
namespace MuseRAM.App.Tests;
internal static class OriginalCandidateCalibration
{
    private static T Field<T>(EngineHost host, string name) =>
        (T)typeof(EngineHost).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
    private static T Invoke<T>(EngineHost host, string name, params object[] args) =>
        (T)typeof(EngineHost).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host, args)!;
    internal static void RecordCandidateCalibration(EngineHost host,
        IEngineRunHooks hooks,
        OptimizationPlan plan,
        OptimizationSettings settings,
        OptimizationRunContext runContext,
        MemorySnapshot memory)
    {
        if (!Field<LocalSettings>(host, "_settings").DiagnosticDataCollectionEnabled) return;
        var recordedAt = DateTimeOffset.UtcNow;
        var protection = host.CurrentProtectionRules();
        var learningFilters = host.CurrentLearningFilters(recordedAt);
        OptimizationPlan CreateReadOnlyPlan(OptimizationSettings shadowSettings)
        {
            var planningSettings = runContext.Trigger == OptimizationTriggerKind.LongIdle
                ? shadowSettings with { MaxApplications = 0 }
                : shadowSettings;
            var readOnlyPlan = Field<OptimizationPlanner>(host, "_planner").CreatePlan(
                memory,
                Field<IReadOnlyList<ProcessFamilySnapshot>>(host, "_families"),
                planningSettings,
                protection,
                Field<IReadOnlyDictionary<int, DateTimeOffset>>(host, "_lastTrimTimes"),
                recordedAt,
                manual: runContext.Trigger == OptimizationTriggerKind.Manual,
                Field<IReadOnlyDictionary<string, BackgroundActivity>>(host, "_activity"),
                automaticBackoffFamilies: null,
                outcomeMultipliers: Field<ApplicationReboundBackoffTracker>(host, "_applicationBackoffTracker").OutcomeMultipliers,
                intelligentPreview: true,
                learningConfidences: Field<ApplicationReboundBackoffTracker>(host, "_applicationBackoffTracker").LearningConfidences,
                candidateIdleReadiness: Field<IReadOnlyDictionary<int, CandidateIdleReadiness>>(host, "_candidateIdleReadiness"),
                enforceUnattendedSafety: runContext.Trigger is
                    OptimizationTriggerKind.Scheduled or OptimizationTriggerKind.LongIdle,
                pendingReboundObservationFamilies: null,
                lastTrimProcessStartTimes: Field<IReadOnlyDictionary<int, long>>(host, "_lastTrimProcessStartTimes"),
                automaticBackoffComponents: learningFilters.BlockedComponents,
                pendingReboundObservationComponents: learningFilters.PendingComponents,
                stableSuppressedComponents: learningFilters.StableComponents,
            cappedComponents: Field<BackgroundMemoryCapController>(host, "_memoryCaps").CappedComponentKeys,
            releasePacingFamilies: Field<ReleasePacingPolicy>(host, "_releasePacingPolicy").BlockedFamilyKeys(recordedAt, Field<SustainedReleaseTracker>(host, "_sustainedReleaseTracker")),
            enforceWindowlessQuietPeriod: true,
            workingTaskProcessIds: Field<TaskActivityTracker>(host, "_taskActivityTracker").WorkingTaskProcessIds(Field<IReadOnlyList<ProcessFamilySnapshot>>(host, "_families"), recordedAt),
            frozenComponents: Field<ProcessFreezeController>(host, "_freezes").FrozenComponentKeys);
            if (runContext.Trigger != OptimizationTriggerKind.LongIdle) return readOnlyPlan;
            var minimumIdle = TimeSpan.FromMinutes(
                LongIdleOptimizationPolicy.NormalizeMinutes(Field<LocalSettings>(host, "_settings").LongIdleOptimizationMinutes));
            return CandidatePlanCalibrationPolicy.ApplyLongIdleFilter(
                readOnlyPlan,
                Field<IReadOnlyDictionary<string, BackgroundActivity>>(host, "_activity"),
                minimumIdle,
                shadowSettings.MaxApplications);
        }
        var profileParameterOptions = runContext.Trigger == OptimizationTriggerKind.ApplicationRule
            ? ProfileParameterShadowPlanningOptions.Disabled
            : new ProfileParameterShadowPlanningOptions(CreateReadOnlyPlan);
        var metric = CandidatePlanCalibrationPolicy.Create(
            runContext,
            recordedAt,
            plan,
            settings,
            memory,
            Field<IReadOnlyList<ProcessFamilySnapshot>>(host, "_families"),
            Field<IReadOnlyList<ProcessFamilySnapshot>>(host, "_families").Count,
            Field<IReadOnlyDictionary<string, BackgroundActivity>>(host, "_activity"),
            profileParameterShadows: profileParameterOptions);
        var signature = string.Join(
            '|',
            runContext.ProfileKey,
            plan.Outcome,
            metric.EffectiveTriggerAvailableBytes,
            metric.MaxApplications,
            metric.MinimumFamilyWorkingSetBytes,
            metric.MinimumProcessWorkingSetBytes,
            metric.LegacyIdleThreshold,
            metric.ActiveCpuThresholdPercent,
            metric.ActiveIoThresholdBytesPerSecond,
            metric.EvaluatedFamilyCount,
            metric.EligibleFamilyCount,
            string.Join(',', metric.ExclusionReasonCounts.Select(pair => $"{pair.Key}:{pair.Value}")));
        recordedAt = metric.RecordedAt;
        var minimumInterval = plan.Outcome == OptimizationPlanOutcome.LowMemoryPressure
            ? TimeSpan.FromMinutes(5)
            : TimeSpan.FromSeconds(30);
        var throttleRepeatedPlan = runContext.Trigger is
            OptimizationTriggerKind.Automatic or OptimizationTriggerKind.LongIdle;
        if (throttleRepeatedPlan &&
            Field<Dictionary<OptimizationTriggerKind, (DateTimeOffset RecordedAt, string Signature)>>(host, "_lastCandidateCalibrations").TryGetValue(runContext.Trigger, out var previous) &&
            string.Equals(signature, previous.Signature, StringComparison.Ordinal) &&
            recordedAt - previous.RecordedAt < minimumInterval)
        {
            return;
        }

        Field<Dictionary<OptimizationTriggerKind, (DateTimeOffset RecordedAt, string Signature)>>(host, "_lastCandidateCalibrations")[runContext.Trigger] = (recordedAt, signature);
        metric = CandidatePlanCalibrationPolicy.AttachActivityThresholdShadows(
            metric,
            runContext.Trigger == OptimizationTriggerKind.ApplicationRule
                ? Array.Empty<ActivityThresholdShadowMetric>()
                : Invoke<IReadOnlyList<ActivityThresholdShadowMetric>>(host, "CreateActivityThresholdShadowMetrics", plan, settings, (Func<OptimizationSettings, OptimizationPlan>)CreateReadOnlyPlan));
        Invoke<object>(host, "QueueCalibrationWrite", (Action)(() => Field<CalibrationMetricsStore>(host, "_calibrationMetricsStore").AppendCandidatePlan(metric)));
    }

}
