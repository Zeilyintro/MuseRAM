using MuseRAM.Core;
namespace MuseRAM.Core.Tests;
public sealed class OriginalOptimizationPlanner
{
    private const int MaximumAdaptiveApplications = 12;
    private static readonly string[] AuxiliaryProcessTokens =
    {
        "agent", "browsersubprocess", "crashpad", "helper", "renderer", "updater",
        "webview", "worker"
    };

    public OptimizationPlan CreatePlan(
        MemorySnapshot memory,
        IReadOnlyList<ProcessFamilySnapshot> families,
        OptimizationSettings settings,
        ProtectionRules protection,
        IReadOnlyDictionary<int, DateTimeOffset> lastTrimTimes,
        DateTimeOffset now,
        bool manual,
        IReadOnlyDictionary<string, BackgroundActivity>? activity = null,
        IReadOnlySet<string>? automaticBackoffFamilies = null,
        IReadOnlyDictionary<string, double>? outcomeMultipliers = null,
        bool intelligentPreview = false,
        IReadOnlyDictionary<string, double>? learningConfidences = null,
        IReadOnlyDictionary<int, CandidateIdleReadiness>? candidateIdleReadiness = null,
        bool enforceUnattendedSafety = false,
        IReadOnlySet<string>? pendingReboundObservationFamilies = null,
        IReadOnlyDictionary<int, long>? lastTrimProcessStartTimes = null,
        IReadOnlySet<string>? automaticBackoffComponents = null,
        IReadOnlySet<string>? pendingReboundObservationComponents = null,
        IReadOnlySet<string>? stableSuppressedComponents = null,
        IReadOnlyList<AutomaticOptimizationThresholdOverride>? automaticThresholdOverrides = null,
        IReadOnlySet<string>? cappedComponents = null,
        IReadOnlySet<string>? frozenComponents = null,
        IReadOnlySet<string>? releasePacingFamilies = null,
        bool enforceWindowlessQuietPeriod = false,
        IReadOnlySet<int>? workingTaskProcessIds = null)
    {
        var unattendedSafety = !manual || enforceUnattendedSafety;
        if (!manual && !settings.IgnoreMemoryPressureThreshold && !HasMemoryPressure(memory, settings))
        {
            return new OptimizationPlan(
                false,
                "内存压力较低，暂不需要优化。",
                Array.Empty<OptimizationCandidate>(),
                OptimizationPlanOutcome.LowMemoryPressure);
        }

        var intelligentSelection = settings.IntelligentCandidateSelection &&
            (unattendedSafety || intelligentPreview);
        var allProcesses = new List<ProcessSnapshot>();
        var parentById = new Dictionary<int, int?>();
        var activeProcessIds = new HashSet<int>();
        var foregroundProcessIds = new HashSet<int>();
        foreach (var family in families)
            foreach (var process in family.Processes)
            {
                allProcesses.Add(process);
                // GroupBy(...).First() used the first occurrence of duplicate PIDs.
                parentById.TryAdd(process.ProcessId, process.ParentProcessId);
                if (IsForegroundOrActive(process, settings)) activeProcessIds.Add(process.ProcessId);
                if (process.IsForeground) foregroundProcessIds.Add(process.ProcessId);
            }
        var protectionContext = protection.CreateContext(allProcesses);
        var evaluations = new List<CandidateEvaluation>(families.Count);
        var candidatesByPolicy = new List<OptimizationCandidate>(families.Count);
        foreach (var originalFamily in families)
        {
            List<AutomaticOptimizationThresholdOverride>? familyOverrides = null;
            HashSet<int>? bypassProcessIds = null;
            if (automaticThresholdOverrides is not null)
                foreach (var item in automaticThresholdOverrides)
                {
                    if (!string.Equals(item.FamilyKey, originalFamily.Key, StringComparison.OrdinalIgnoreCase)) continue;
                    (familyOverrides ??= new()).Add(item);
                    if (item.BypassProtection) (bypassProcessIds ??= new()).UnionWith(item.ProcessIds);
                }
            var unprotected = protection.FilterUnprotectedProcesses(originalFamily, protectionContext);
            var unprotectedProcessIds = new HashSet<int>();
            if (unprotected is not null)
                foreach (var process in unprotected.Processes) unprotectedProcessIds.Add(process.ProcessId);
            var allowedProcesses = new List<ProcessSnapshot>(originalFamily.Processes.Count);
            foreach (var process in originalFamily.Processes)
                if (unprotectedProcessIds.Contains(process.ProcessId) ||
                    bypassProcessIds?.Contains(process.ProcessId) == true) allowedProcesses.Add(process);
            var family = allowedProcesses.Count == 0
                ? null
                : originalFamily with { Processes = allowedProcesses.ToArray() };
            if (family is null)
            {
                evaluations.Add(new CandidateEvaluation(
                    originalFamily.Key,
                    originalFamily.DisplayName,
                    false,
                    originalFamily.Processes.Count,
                    0,
                    new[] { CandidateExclusionReason.Protected })
                {
                    LegacyIdleScore = 0,
                    IdleConfidenceScore = 0,
                    TotalWorkingSetBytes = 0
                });
                continue;
            }

            var initialReasons = family.Processes.Count < originalFamily.Processes.Count
                ? new[] { CandidateExclusionReason.Protected }
                : Array.Empty<CandidateExclusionReason>();
            if (unattendedSafety && releasePacingFamilies?.Contains(family.Key) == true)
            {
                evaluations.Add(new CandidateEvaluation(
                    family.Key, family.DisplayName, false, originalFamily.Processes.Count, 0,
                    initialReasons.Append(CandidateExclusionReason.ReleasePacing).ToArray())
                {
                    TotalWorkingSetBytes = family.WorkingSetBytes
                });
                continue;
            }
            var hasBlockedComponent = false;
            var hasPendingComponent = false;
            if (automaticBackoffComponents is not null || pendingReboundObservationComponents is not null)
            {
                var seenComponentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var process in family.Processes)
                {
                    var key = ApplicationComponentIdentity.ForProcess(family.Key, process);
                    // GroupProcesses exposed the first key spelling for each component.
                    if (!seenComponentKeys.Add(key)) continue;
                    if (automaticBackoffComponents?.Contains(key) == true) hasBlockedComponent = true;
                    if (pendingReboundObservationComponents?.Contains(key) == true) hasPendingComponent = true;
                }
            }
            if (unattendedSafety &&
                (automaticBackoffFamilies?.Contains(family.Key) == true || hasBlockedComponent))
            {
                evaluations.Add(new CandidateEvaluation(
                    family.Key,
                    family.DisplayName,
                    false,
                    originalFamily.Processes.Count,
                    0,
                    initialReasons.Append(CandidateExclusionReason.AutomaticBackoff).ToArray())
                {
                    LegacyIdleScore = 0,
                    IdleConfidenceScore = 0,
                    TotalWorkingSetBytes = family.WorkingSetBytes
                });
                continue;
            }
            if (unattendedSafety &&
                (pendingReboundObservationFamilies?.Contains(family.Key) == true || hasPendingComponent))
            {
                evaluations.Add(new CandidateEvaluation(
                    family.Key,
                    family.DisplayName,
                    false,
                    originalFamily.Processes.Count,
                    0,
                    initialReasons.Append(CandidateExclusionReason.ReboundObservationPending).ToArray())
                {
                    LegacyIdleScore = 0,
                    IdleConfidenceScore = 0,
                    TotalWorkingSetBytes = family.WorkingSetBytes
                });
                continue;
            }

            var assessment = CreateCandidate(
                family,
                originalFamily.Processes.Count,
                settings,
                lastTrimTimes,
                now,
                activeProcessIds,
                parentById,
                activity?.GetValueOrDefault(family.Key),
                initialReasons,
                unattendedSafety,
                candidateIdleReadiness,
                lastTrimProcessStartTimes,
                automaticBackoffComponents,
                pendingReboundObservationComponents,
                stableSuppressedComponents,
                familyOverrides,
                cappedComponents,
                foregroundProcessIds,
                frozenComponents,
                enforceWindowlessQuietPeriod,
                workingTaskProcessIds);
            evaluations.Add(assessment.Evaluation);
            if (assessment.Candidate is not null) candidatesByPolicy.Add(assessment.Candidate);
        }
        var orderedCandidates = intelligentSelection
            ? OriginalRound2BenefitAwareRanking.OrderCandidates(candidatesByPolicy, outcomeMultipliers)
            : candidatesByPolicy
                .OrderByDescending(candidate => candidate.PotentialReleaseBytes)
                .ThenBy(candidate => candidate.Family.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        var limit = CalculateCandidateLimit(memory, settings, orderedCandidates.Length);
        var candidates = limit <= 0
            ? orderedCandidates
            : orderedCandidates.Take(limit).ToArray();

        var plan = candidates.Length == 0
            ? new OptimizationPlan(
                false,
                "没有找到符合当前策略的可优化应用。",
                candidates,
                OptimizationPlanOutcome.NoCandidates)
            : new OptimizationPlan(
                true,
                $"已找到 {candidates.Length} 个可优化候选应用。",
                candidates,
                OptimizationPlanOutcome.CandidatesFound);
        return plan with { CandidateEvaluations = evaluations };
    }

    private static CandidateAssessment CreateCandidate(
        ProcessFamilySnapshot family,
        int originalProcessCount,
        OptimizationSettings settings,
        IReadOnlyDictionary<int, DateTimeOffset> lastTrimTimes,
        DateTimeOffset now,
        IReadOnlySet<int> activeProcessIds,
        IReadOnlyDictionary<int, int?> parentById,
        BackgroundActivity? activity,
        IEnumerable<CandidateExclusionReason> initialReasons,
        bool requireIdleConfirmation,
        IReadOnlyDictionary<int, CandidateIdleReadiness>? candidateIdleReadiness,
        IReadOnlyDictionary<int, long>? lastTrimProcessStartTimes,
        IReadOnlySet<string>? automaticBackoffComponents,
        IReadOnlySet<string>? pendingReboundObservationComponents,
        IReadOnlySet<string>? stableSuppressedComponents,
        IReadOnlyList<AutomaticOptimizationThresholdOverride>? thresholdOverrides,
        IReadOnlySet<string>? cappedComponents = null,
        IReadOnlySet<int>? foregroundProcessIds = null,
        IReadOnlySet<string>? frozenComponents = null,
        bool enforceWindowlessQuietPeriod = false,
        IReadOnlySet<int>? workingTaskProcessIds = null)
    {
        var reasons = new HashSet<CandidateExclusionReason>(initialReasons);
        var familyHasActiveProcess = false;
        foreach (var process in family.Processes)
            if (activeProcessIds.Contains(process.ProcessId)) { familyHasActiveProcess = true; break; }
        var familyBackgroundWaitSatisfied = activity is not null &&
            activity.IdleFor >= settings.VisibleWindowIdleDelay;
        var isVisibleWindowWaiting = !ForegroundTrimPolicy.IsAllowed(settings) &&
            family.HasVisibleWindow &&
            !family.HasForegroundProcess &&
            !settings.QuickCandidateSelection &&
            settings.VisibleWindowIdleDelay > TimeSpan.Zero &&
            !familyBackgroundWaitSatisfied &&
            (!family.LastForegroundAt.HasValue ||
             now - family.LastForegroundAt.Value < settings.VisibleWindowIdleDelay);
        if (isVisibleWindowWaiting)
        {
            reasons.Add(CandidateExclusionReason.VisibleWindowWait);
        }

        var overrides = thresholdOverrides ?? Array.Empty<AutomaticOptimizationThresholdOverride>();
        var overriddenProcessIds = new HashSet<int>();
        var satisfiedOverrideProcessIds = new HashSet<int>();
        foreach (var item in overrides)
        {
            overriddenProcessIds.UnionWith(item.ProcessIds);
            long workingSetBytes = 0;
            foreach (var process in family.Processes)
                if (item.ProcessIds.Contains(process.ProcessId) && process.HasReliableActivitySample)
                    workingSetBytes = checked(workingSetBytes + Math.Max(0, process.WorkingSetBytes));
            if (workingSetBytes >= item.ThresholdBytes) satisfiedOverrideProcessIds.UnionWith(item.ProcessIds);
        }
        if (!overriddenProcessIds.IsSubsetOf(satisfiedOverrideProcessIds))
            reasons.Add(CandidateExclusionReason.BelowFamilyWorkingSet);

        var normalTargets = new List<ProcessSnapshot>(family.Processes.Count);
        var overrideTargets = new List<ProcessSnapshot>(family.Processes.Count);
        foreach (var process in family.Processes)
        {
            var overridden = overriddenProcessIds.Contains(process.ProcessId);
            var overrideSatisfied = satisfiedOverrideProcessIds.Contains(process.ProcessId);
            if (overridden && !overrideSatisfied) continue;
            var included = ProcessExclusionReasons(
                process,
                settings,
                lastTrimTimes,
                now,
                activeProcessIds,
                parentById,
                familyHasActiveProcess,
                requireIdleConfirmation,
                candidateIdleReadiness,
                lastTrimProcessStartTimes,
                family.Key,
                automaticBackoffComponents,
                pendingReboundObservationComponents,
                stableSuppressedComponents,
                ignoreWorkingSetMinimum: overrideSatisfied,
                cappedComponents: cappedComponents,
                foregroundProcessIds: foregroundProcessIds,
                frozenComponents: frozenComponents,
                enforceWindowlessQuietPeriod: enforceWindowlessQuietPeriod,
                workingTaskProcessIds: workingTaskProcessIds,
                reasons: reasons);
            if (included)
            {
                if (overrideSatisfied)
                {
                    overrideTargets.Add(process);
                }
                else
                {
                    normalTargets.Add(process);
                }
            }
        }
        long normalWorkingSetBytes = 0;
        foreach (var process in normalTargets)
            normalWorkingSetBytes = checked(normalWorkingSetBytes + Math.Max(0, process.WorkingSetBytes));
        if (normalWorkingSetBytes < settings.MinimumFamilyWorkingSetBytes)
        {
            if (normalTargets.Count > 0) reasons.Add(CandidateExclusionReason.BelowFamilyWorkingSet);
            normalTargets.Clear();
        }
        var targets = new ProcessSnapshot[normalTargets.Count + overrideTargets.Count];
        normalTargets.CopyTo(targets);
        overrideTargets.CopyTo(targets, normalTargets.Count);
        if (targets.Length == 0)
            return Assessment(family, originalProcessCount, targets, null, reasons);

        var targetFamily = new ProcessFamilySnapshot(
            family.Key,
            family.DisplayName,
            family.ExecutableDirectory,
            targets);
        if (isVisibleWindowWaiting)
            return Assessment(family, originalProcessCount, targets, null, reasons);
        long potentialReleaseBytes = 0;
        foreach (var process in targets)
            potentialReleaseBytes = checked(potentialReleaseBytes + Math.Max(0, process.WorkingSetBytes));
        var candidate = new OptimizationCandidate(
            family,
            targets,
            targetFamily.IdleConfidenceScore,
            potentialReleaseBytes,
            BuildReason(targetFamily));
        return Assessment(family, originalProcessCount, targets, candidate, reasons);
    }

    private static bool ProcessExclusionReasons(
        ProcessSnapshot process,
        OptimizationSettings settings,
        IReadOnlyDictionary<int, DateTimeOffset> lastTrimTimes,
        DateTimeOffset now,
        IReadOnlySet<int> activeProcessIds,
        IReadOnlyDictionary<int, int?> parentById,
        bool familyHasActiveProcess,
        bool requireIdleConfirmation,
        IReadOnlyDictionary<int, CandidateIdleReadiness>? candidateIdleReadiness,
        IReadOnlyDictionary<int, long>? lastTrimProcessStartTimes,
        string familyKey,
        IReadOnlySet<string>? automaticBackoffComponents,
        IReadOnlySet<string>? pendingReboundObservationComponents,
        IReadOnlySet<string>? stableSuppressedComponents,
        bool ignoreWorkingSetMinimum,
        HashSet<CandidateExclusionReason> reasons,
        IReadOnlySet<string>? cappedComponents = null,
        IReadOnlySet<int>? foregroundProcessIds = null,
        IReadOnlySet<string>? frozenComponents = null,
        bool enforceWindowlessQuietPeriod = false,
        IReadOnlySet<int>? workingTaskProcessIds = null)
    {
        var included = true;
        var componentKey = ApplicationComponentIdentity.ForProcess(familyKey, process);
        if (requireIdleConfirmation && workingTaskProcessIds?.Contains(process.ProcessId) == true)
            Exclude(CandidateExclusionReason.TaskProcessWorking);
        if (frozenComponents?.Contains(componentKey) == true)
            Exclude(CandidateExclusionReason.Frozen);
        if (cappedComponents?.Contains(componentKey) == true)
            Exclude(CandidateExclusionReason.MemoryCapped);
        if (requireIdleConfirmation && automaticBackoffComponents?.Contains(componentKey) == true)
            Exclude(CandidateExclusionReason.AutomaticBackoff);
        if (requireIdleConfirmation && pendingReboundObservationComponents?.Contains(componentKey) == true)
            Exclude(CandidateExclusionReason.ReboundObservationPending);
        if (requireIdleConfirmation && stableSuppressedComponents?.Contains(componentKey) == true)
            Exclude(CandidateExclusionReason.StableStateSuppression);
        if (process.ProcessId == Environment.ProcessId) Exclude(CandidateExclusionReason.MuseRamProcess);
        if (!ignoreWorkingSetMinimum && process.WorkingSetBytes < settings.MinimumProcessWorkingSetBytes)
            Exclude(CandidateExclusionReason.BelowProcessWorkingSet);
        if (!process.HasReliableActivitySample) Exclude(CandidateExclusionReason.UnreliableActivitySample);
        if (!ForegroundTrimPolicy.IsAllowed(settings) && process.IsForeground)
            Exclude(CandidateExclusionReason.Foreground);
        if (process.CpuPercent >= settings.ActiveCpuThresholdPercent)
            Exclude(CandidateExclusionReason.CurrentCpuActivity);
        if (process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond)
            Exclude(CandidateExclusionReason.CurrentIoActivity);
        var requiredLowActivitySamples = settings.QuickCandidateSelection
            ? 1
            : CandidateIdleTracker.MinimumReliableLowActivitySamples;
        var idleConfirmationPending = requireIdleConfirmation && candidateIdleReadiness is not null &&
            (!candidateIdleReadiness.TryGetValue(process.ProcessId, out var readiness) ||
             readiness.ConsecutiveReliableLowActivitySamples < requiredLowActivitySamples);
        if (idleConfirmationPending)
            Exclude(CandidateExclusionReason.IdleConfirmationPending);
        if (requireIdleConfirmation && enforceWindowlessQuietPeriod &&
            !process.HasVisibleWindow && !process.HasMinimizedWindow &&
            (candidateIdleReadiness?.GetValueOrDefault(process.ProcessId)?.LowActivitySince is not { } lowSince ||
             now - lowSince < CandidateIdleTracker.WindowlessQuietPeriod) &&
            !idleConfirmationPending)
            Exclude(CandidateExclusionReason.IdleConfirmationPending);
        if (!CanTrimInFamilyContext(
                process,
                activeProcessIds,
                parentById,
                familyHasActiveProcess,
                settings,
                foregroundProcessIds))
            Exclude(CandidateExclusionReason.ActiveProcessRelationship);
        if (ProcessTrimHistoryPolicy.IsCoolingDown(
                process,
                lastTrimTimes,
                lastTrimProcessStartTimes,
                now,
                settings.ProcessCooldown))
            Exclude(CandidateExclusionReason.ProcessCooldown);
        return included;

        void Exclude(CandidateExclusionReason reason)
        {
            reasons.Add(reason);
            included = false;
        }
    }

    private static CandidateAssessment Assessment(
        ProcessFamilySnapshot family,
        int processCount,
        ProcessSnapshot[] targets,
        OptimizationCandidate? candidate,
        IEnumerable<CandidateExclusionReason> reasons)
    {
        var scoredFamily = new ProcessFamilySnapshot(
            family.Key,
            family.DisplayName,
            family.ExecutableDirectory,
            targets);
        var targetProcessIds = new int[targets.Length];
        for (var index = 0; index < targets.Length; index++) targetProcessIds[index] = targets[index].ProcessId;
        return new CandidateAssessment(
            candidate,
            new CandidateEvaluation(
                family.Key,
                family.DisplayName,
                candidate is not null,
                processCount,
                targets.Length,
                reasons.OrderBy(reason => reason).ToArray())
            {
                LegacyIdleScore = scoredFamily.IdleScore,
                IdleConfidenceScore = scoredFamily.IdleConfidenceScore,
                TargetWorkingSetBytes = scoredFamily.WorkingSetBytes,
                TotalWorkingSetBytes = family.WorkingSetBytes,
                TargetProcessIds = targetProcessIds
            });
    }

    private static bool CanTrimInFamilyContext(
        ProcessSnapshot process,
        IReadOnlySet<int> activeProcessIds,
        IReadOnlyDictionary<int, int?> parentById,
        bool familyHasActiveProcess,
        OptimizationSettings settings,
        IReadOnlySet<int>? foregroundProcessIds = null)
    {
        if (!settings.AllowIndependentBackgroundProcessTrim && familyHasActiveProcess) return false;
        // Same rule as the pre-trim check (ProcessInteractionSafetyPolicy): a foreground ancestor or
        // descendant always blocks, even for helpers. Otherwise helpers of a foreground parent (e.g.
        // steamwebhelper under the Steam window) were selected every round and then skipped at
        // execution, repeating every cooldown while the user stayed in that program.
        if (!ForegroundTrimPolicy.IsAllowed(settings) && foregroundProcessIds is not null)
            foreach (var foregroundId in foregroundProcessIds)
                if (foregroundId != process.ProcessId &&
                    (IsAncestor(foregroundId, process.ProcessId, parentById) ||
                     IsAncestor(process.ProcessId, foregroundId, parentById))) return false;
        var activeAncestors = false;
        var activeDescendants = false;
        foreach (var activeId in activeProcessIds)
        {
            if (!activeAncestors && IsAncestor(activeId, process.ProcessId, parentById)) activeAncestors = true;
            if (!activeDescendants && IsAncestor(process.ProcessId, activeId, parentById)) activeDescendants = true;
            if (activeAncestors && activeDescendants) break;
        }
        if (!activeAncestors && !activeDescendants) return true;
        if (settings.EnhancedSafety || activeDescendants) return false;

        return IsLikelyAuxiliary(process.Name) &&
            process.CpuPercent <= 0.5 &&
            process.IoBytesPerSecond <= 256d * 1024;
    }

    private static bool IsForegroundOrActive(ProcessSnapshot process, OptimizationSettings settings) =>
        process.IsForeground ||
        process.CpuPercent >= settings.ActiveCpuThresholdPercent ||
        process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond;

    private static bool IsLikelyAuxiliary(string processName)
    {
        var normalized = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;
        foreach (var token in AuxiliaryProcessTokens)
            if (normalized.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsAncestor(
        int possibleAncestorId,
        int processId,
        IReadOnlyDictionary<int, int?> parentById)
    {
        var current = parentById.GetValueOrDefault(processId);
        Span<int> visited = stackalloc int[16];
        for (var depth = 0; current.HasValue && depth < 16; depth++)
        {
            if (visited[..depth].Contains(current.Value)) break;
            visited[depth] = current.Value;
            if (current.Value == possibleAncestorId) return true;
            current = parentById.GetValueOrDefault(current.Value);
        }
        return false;
    }

    private static bool HasExcessiveActivity(ProcessSnapshot process, OptimizationSettings settings)
        => process.CpuPercent >= settings.ActiveCpuThresholdPercent ||
           process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond;

    public static bool HasMemoryPressure(MemorySnapshot memory, OptimizationSettings settings)
    {
        return memory.AvailablePhysicalBytes < CalculateEffectiveThreshold(memory, settings);
    }

    private static int CalculateCandidateLimit(MemorySnapshot memory, OptimizationSettings settings, int candidateCount)
    {
        if (settings.MaxApplications <= 0) return 0;

        var configuredLimit = settings.MaxApplications;
        if (!IsSevereMemoryPressure(memory, settings))
            return Math.Min(configuredLimit, candidateCount);

        return Math.Min(candidateCount, Math.Min(
            MaximumAdaptiveApplications,
            Math.Max(configuredLimit + 2, configuredLimit * 2)));
    }

    public static bool IsSevereMemoryPressure(
        MemorySnapshot memory,
        OptimizationSettings settings)
    {
        if (settings.IgnoreMemoryPressureThreshold) return false;
        return IsSevereMemoryPressureCore(memory, settings);
    }

    public static bool IsSevereMemoryPressureRegardlessOfOptimizationOverride(
        MemorySnapshot memory,
        OptimizationSettings settings) =>
        IsSevereMemoryPressureCore(memory, settings with { IgnoreMemoryPressureThreshold = false });

    private static bool IsSevereMemoryPressureCore(
        MemorySnapshot memory,
        OptimizationSettings settings)
    {
        var threshold = CalculateEffectiveThreshold(memory, settings);
        if (threshold == 0 && memory.TotalPhysicalBytes > 0)
            threshold = memory.TotalPhysicalBytes / 5;
        return memory.LoadPercent >= 90 &&
            threshold > 0 &&
            memory.AvailablePhysicalBytes <= threshold / 2;
    }

    private static ulong CalculateEffectiveThreshold(MemorySnapshot memory, OptimizationSettings settings)
    {
        if (settings.IgnoreMemoryPressureThreshold) return 0;
        if (settings.TriggerAvailablePercent <= 0) return settings.TriggerAvailableBytes;

        var percent = (ulong)Math.Clamp(settings.TriggerAvailablePercent, 1, 95);
        var percentThreshold = memory.TotalPhysicalBytes * percent / 100;
        return settings.TriggerAvailableBytes == 0
            ? percentThreshold
            : Math.Min(settings.TriggerAvailableBytes, percentThreshold);
    }

    private static string BuildReason(ProcessFamilySnapshot family) =>
        $"闲置可信度 {family.IdleConfidenceScore:0}，收益基础 {family.WorkingSetBytes / (1024d * 1024d):0} MB";

    private sealed record CandidateAssessment(
        OptimizationCandidate? Candidate,
        CandidateEvaluation Evaluation);
}

public static class OriginalRound2BenefitAwareRanking
{
    public static OptimizationCandidate[] OrderCandidates(
        IReadOnlyList<OptimizationCandidate> candidates,
        IReadOnlyDictionary<string, double>? outcomeMultipliers)
    {
        return candidates
            .OrderByDescending(candidate => ExpectedRetainedBytes(candidate, outcomeMultipliers))
            .ThenByDescending(candidate => candidate.PotentialReleaseBytes)
            .ThenBy(candidate => candidate.Family.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static double ExpectedRetainedBytes(
        OptimizationCandidate candidate,
        IReadOnlyDictionary<string, double>? outcomeMultipliers) =>
        candidate.PotentialReleaseBytes * Math.Clamp(
            outcomeMultipliers?.GetValueOrDefault(candidate.Family.Key) ?? 1d,
            0d,
            1d);

}

