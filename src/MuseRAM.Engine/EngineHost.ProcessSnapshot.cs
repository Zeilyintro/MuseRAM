using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal long ObservationRevision { get; private set; }
    internal DateTimeOffset ProcessObservedAt { get; private set; }

    internal EngineProcessSnapshot BuildProcessSnapshot(long revision, ProcessSubscription subscription, bool recordTransitions)
    {
        var now = DateTimeOffset.Now;
        var protection = CurrentProtectionRules();
        var settings = ResolvePreviewSettings();
        var plan = _currentMemory.TotalPhysicalBytes == 0 || subscription.DeferPreviewRecording || !subscription.Preview && !subscription.Evaluations
            ? null : CreatePreviewPlan(now, protection, settings);
        if (subscription.Preview && !subscription.DeferPreviewRecording && recordTransitions && plan is not null && _families.Count > 0)
            RecordCandidateTransitions(plan, settings, now);
        var preview = subscription.Preview && plan is not null ? EnginePreviewSnapshot.FromPlan(plan) with { CandidateEvaluations = Array.Empty<CandidateEvaluation>() } : null;
        var context = protection.CreateContext(_families.SelectMany(f => f.Processes));
        var display = new Dictionary<string, EngineFamilyDisplay>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in plan is null ? Array.Empty<ProcessFamilySnapshot>() : _families)
        {
            var unprotected = protection.FilterUnprotectedProcesses(family, context);
            var candidate = plan?.Candidates.FirstOrDefault(c => string.Equals(c.Family.Key, family.Key, StringComparison.OrdinalIgnoreCase));
            var targetFamily = candidate is null ? CandidatePreviewPolicy.CreateBaseEligibleFamily(unprotected, settings) ??
                CandidatePreviewPolicy.CreateLifecycleVisibleFamily(unprotected) ?? family : candidate.Family with { Processes = candidate.TargetProcesses };
            var pauseFamily = CandidatePreviewPolicy.CreateBaseEligibleFamily(unprotected, settings) ??
                CandidatePreviewPolicy.CreateLifecycleVisibleFamily(unprotected) ?? family;
            var row = BuildRowDisplay(family, unprotected ?? family, unprotected, settings, protection, now);
            var candidateDisplay = BuildRowDisplay(family, targetFamily, unprotected, null, protection, now);
            var pauseDisplay = BuildRowDisplay(family, pauseFamily, unprotected, _settings.ResolveOptimizationSettings(manual: false), protection, now, pause: true);
            display[family.Key] = new()
            {
                Row = row,
                Candidate = SameDisplay(row, candidateDisplay) ? null : candidateDisplay,
                Pause = SameDisplay(row, pauseDisplay) ? null : pauseDisplay
            };
        }
        var pending = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _applicationBackoffTracker.PendingObservationComponentKeys(now))
            if (_applicationBackoffTracker.PendingObservationRemaining(new[] { key }, now) is { } remaining)
                pending[key] = now + remaining;
        return new()
        {
            Revision = revision, ObservationRevision = ObservationRevision, ObservedAt = ProcessObservedAt,
            Settings = _settings, Memory = _currentMemory, Families = _families, Activity = _activity, StrictActivity = _strictActivity,
            CandidateIdleReadiness = _candidateIdleReadiness, PreviewSettings = settings,
            Evaluations = plan?.CandidateEvaluations ?? Array.Empty<CandidateEvaluation>(), Preview = preview,
            Display = display, OutcomeMultipliers = _applicationBackoffTracker.OutcomeMultipliers,
            ObservationStatuses = _applicationBackoffTracker.NaturalStableObservationStatuses().Select(EngineStableObservationDisplay.FromStatus).ToArray(),
            PendingObservationDeadlines = pending,
            Caps = _memoryCaps.CappedProcesses.GroupBy(c => c.ComponentKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().CapBytes, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static bool SameDisplay(EngineRowDisplay a, EngineRowDisplay b) =>
        a.ComponentKeys.SequenceEqual(b.ComponentKeys) && a.StableComponentKeys.SequenceEqual(b.StableComponentKeys) &&
        a with { ComponentKeys = b.ComponentKeys, StableComponentKeys = b.StableComponentKeys } == b;

    private EngineRowDisplay BuildRowDisplay(ProcessFamilySnapshot family, ProcessFamilySnapshot activityFamily,
        ProcessFamilySnapshot? unprotected, OptimizationSettings? settings, ProtectionRules protection, DateTimeOffset now, bool pause = false)
    {
        var componentKeys = ApplicationComponentIdentity.GroupProcesses(activityFamily).Keys.ToArray();
        var stableSettings = _settings.IntelligentCandidateSelection ? _settings.ResolveStableStateSuppressionSettings() : null;
        var activeRecord = settings is null || stableSettings is null ? null : StableStateSuppressionPolicy.ActiveStableRecord(
            family, _families, _applicationBackoffTracker.FamilyStableLearningRecords, settings, protection);
        var stableKeys = activeRecord is { ComponentKeys.Count: > 0 } ? activeRecord.ComponentKeys.ToArray() : componentKeys;
        var pending = _applicationBackoffTracker.PendingObservationComponentKeys(now);
        var rule = _applicationBackoffTracker.PendingApplicationRuleObservationComponentKeys(now);
        var benefit = componentKeys.Any(k => pending.Contains(k) && !rule.Contains(k));
        var backoff = _applicationBackoffTracker.GetBackoffStatus(activityFamily.Key, componentKeys, now);
        var frozen = _freezes.FindFrozen(activityFamily);
        return new()
        {
            ComponentKeys = componentKeys, StableComponentKeys = stableKeys,
            HasLongTermStableReference = HasActiveLongTermStableReference(unprotected, activeRecord, stableSettings, now),
            PendingBenefit = benefit, PendingApplicationRule = componentKeys.Any(rule.Contains),
            PendingGlobalReclaim = componentKeys.Any(_applicationBackoffTracker.PendingGlobalReclaimObservationComponentKeys(now).Contains),
            NaturalStableObservation = !benefit && stableKeys.Any(_applicationBackoffTracker.NaturalStableObservationComponentKeys().Contains),
            NaturalStableSampleReview = !benefit && stableKeys.Any(_applicationBackoffTracker.NaturalStableSampleReviewComponentKeys().Contains),
            NaturalStableReview = !benefit && stableKeys.Any(_applicationBackoffTracker.NaturalStableReviewComponentKeys().Contains),
            NaturalStableGrowthReview = !benefit && stableKeys.Any(_applicationBackoffTracker.NaturalStableGrowthReviewComponentKeys().Contains),
            NaturalStableProvisionalValidation = !benefit && stableKeys.Any(_applicationBackoffTracker.NaturalStableProvisionalValidationComponentKeys().Contains),
            FirstBootAnchorExceeded = _firstBootAnchorExceededScopeKeys.Contains(ApplicationStableScopeIdentity.For(family.Key, stableKeys)),
            ReviewSchedule = stableSettings is null ? null : EngineStableReviewDisplay.FromSchedule(_applicationBackoffTracker.GetNaturalStableReviewSchedule(
                activityFamily.Key, stableKeys, stableSettings,
                StableStateSuppressionPolicy.CurrentNaturalStableLaunchSignature(pause ? family : activityFamily, stableKeys))),
            Frozen = frozen is null ? null : new(frozen.FrozenAt, frozen.WorkingSetBeforeBytes),
            Backoff = backoff is null ? null : new(backoff.BlockedUntil, backoff.LongTermObservation, backoff.ObservationPending, backoff.LongTermSawForeground),
            LearningSampleCount = _applicationBackoffTracker.LearningRecords.FirstOrDefault(r =>
                string.Equals(r.FamilyKey, family.Key, StringComparison.OrdinalIgnoreCase))?.ValidSampleCount
        };
    }
}
