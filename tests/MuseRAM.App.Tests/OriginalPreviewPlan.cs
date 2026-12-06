using MuseRAM.Core;

namespace MuseRAM.App.Tests;

internal static class OriginalPreviewPlan
{
    internal static OptimizationPlan Create(
        DateTimeOffset now,
        ProtectionRules protection,
        OptimizationSettings settings, EngineHost host)
    {
        var learningFilters = host.CurrentLearningFilters(now);
        return host.Planner.CreatePlan(
            host.CurrentMemory,
            host.Families,
            settings,
            protection,
            host.LastTrimTimes,
            now,
            manual: false,
            host.Activity,
            automaticBackoffFamilies: null,
            host.ApplicationBackoffTracker.OutcomeMultipliers,
            intelligentPreview: true,
            learningConfidences: host.ApplicationBackoffTracker.LearningConfidences,
            candidateIdleReadiness: host.CandidateIdleReadiness,
            pendingReboundObservationFamilies: null,
            lastTrimProcessStartTimes: host.LastTrimProcessStartTimes,
            automaticBackoffComponents: learningFilters.BlockedComponents,
            pendingReboundObservationComponents: learningFilters.PendingComponents,
            stableSuppressedComponents: learningFilters.StableComponents,
            cappedComponents: host.MemoryCaps.CappedComponentKeys,
            releasePacingFamilies: host.ReleasePacingPolicy.BlockedFamilyKeys(now, host.SustainedReleaseTracker),
            enforceWindowlessQuietPeriod: true,
            workingTaskProcessIds: host.TaskActivityTracker.WorkingTaskProcessIds(host.Families, now),
            frozenComponents: host.Freezes.FrozenComponentKeys,
            automaticThresholdOverrides: ApplicationOptimizationRulePolicy.CreateAutomaticThresholdOverrides(
                ApplicationOptimizationRuleSettings.Resolve(host.Settings),
                host.Families,
                host.Settings.AutoOptimization));
    }
}
