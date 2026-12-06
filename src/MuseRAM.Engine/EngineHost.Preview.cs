using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private HashSet<string>? _lastPreviewCandidateFamilyKeys;
    internal long PreviewPlansBuilt { get; private set; }
    internal long CandidateTransitionsRecorded { get; private set; }
    internal void ResetPreviewTransitions() => _lastPreviewCandidateFamilyKeys = null;

    internal OptimizationSettings ResolvePreviewSettings()
    {
        var settings = _settings.ResolveOptimizationSettings(manual: false);
        return settings with
        {
            EnhancedSafety = _settings.EnhancedSafety,
            IgnoreMemoryPressureThreshold = true,
            IntelligentCandidateSelection = _settings.IntelligentCandidateSelection,
            MaxApplications = int.MaxValue
        };
    }

    internal OptimizationPlan CreatePreviewPlan(
        DateTimeOffset now,
        ProtectionRules protection,
        OptimizationSettings settings)
    {
        PreviewPlansBuilt++;
        var learningFilters = CurrentLearningFilters(now);
        return _planner.CreatePlan(
            _currentMemory,
            _families,
            settings,
            protection,
            _lastTrimTimes,
            now,
            manual: false,
            _activity,
            automaticBackoffFamilies: null,
            _applicationBackoffTracker.OutcomeMultipliers,
            intelligentPreview: true,
            learningConfidences: _applicationBackoffTracker.LearningConfidences,
            candidateIdleReadiness: _candidateIdleReadiness,
            pendingReboundObservationFamilies: null,
            lastTrimProcessStartTimes: _lastTrimProcessStartTimes,
            automaticBackoffComponents: learningFilters.BlockedComponents,
            pendingReboundObservationComponents: learningFilters.PendingComponents,
            stableSuppressedComponents: learningFilters.StableComponents,
            cappedComponents: _memoryCaps.CappedComponentKeys,
            releasePacingFamilies: _releasePacingPolicy.BlockedFamilyKeys(now, _sustainedReleaseTracker),
            enforceWindowlessQuietPeriod: true,
            workingTaskProcessIds: _taskActivityTracker.WorkingTaskProcessIds(_families, now),
            frozenComponents: _freezes.FrozenComponentKeys,
            automaticThresholdOverrides: ApplicationOptimizationRulePolicy.CreateAutomaticThresholdOverrides(
                ApplicationOptimizationRuleSettings.Resolve(_settings),
                _families,
                _settings.AutoOptimization));
    }

    internal void RecordCandidateTransitions(
        OptimizationPlan plan,
        OptimizationSettings settings,
        DateTimeOffset now)
    {
        if (!_settings.DiagnosticDataCollectionEnabled) return;
        var currentKeys = plan.Candidates
            .Select(candidate => candidate.Family.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_lastPreviewCandidateFamilyKeys is null)
        {
            _lastPreviewCandidateFamilyKeys = currentKeys;
            return;
        }

        var changedKeys = currentKeys
            .Except(_lastPreviewCandidateFamilyKeys, StringComparer.OrdinalIgnoreCase)
            .Concat(_lastPreviewCandidateFamilyKeys.Except(
                currentKeys,
                StringComparer.OrdinalIgnoreCase))
            .ToArray();
        _lastPreviewCandidateFamilyKeys = currentKeys;
        if (changedKeys.Length == 0) return;

        var evaluations = plan.CandidateEvaluations.ToDictionary(
            evaluation => evaluation.FamilyKey,
            StringComparer.OrdinalIgnoreCase);
        var families = _families.ToDictionary(family => family.Key, StringComparer.OrdinalIgnoreCase);
        var runContext = CreateOptimizationRunContext(_settings, manual: false, scheduled: false, longIdle: false);
        foreach (var familyKey in changedKeys)
        {
            if (!families.TryGetValue(familyKey, out var family)) continue;
            var reliable = family.Processes.Where(process => process.HasReliableActivitySample).ToArray();
            var reasons = evaluations.TryGetValue(familyKey, out var evaluation)
                ? evaluation.ExclusionReasons.Select(reason => reason.ToString()).Distinct().ToArray()
                : Array.Empty<string>();
            var maximumIoProcess = reliable
                .OrderByDescending(process => Math.Max(0, process.IoBytesPerSecond))
                .FirstOrDefault();
            var metric = new CandidateTransitionCalibrationMetric(
                runContext,
                now,
                string.Empty,
                currentKeys.Contains(familyKey),
                family.Processes.Count,
                reliable.Length,
                reliable.Sum(process => Math.Max(0, process.CpuPercent)),
                reliable.Select(process => Math.Max(0, process.CpuPercent)).DefaultIfEmpty().Max(),
                reliable.Sum(process => Math.Max(0, process.IoBytesPerSecond)),
                reliable.Select(process => Math.Max(0, process.IoBytesPerSecond)).DefaultIfEmpty().Max(),
                maximumIoProcess?.ProcessId,
                Math.Max(0, maximumIoProcess?.IoReadBytesPerSecond ?? 0),
                Math.Max(0, maximumIoProcess?.IoWriteBytesPerSecond ?? 0),
                Math.Max(0, maximumIoProcess?.IoSampleIntervalSeconds ?? 0),
                family.HasForegroundProcess,
                family.HasVisibleWindow,
                settings.ActiveCpuThresholdPercent,
                settings.ActiveIoThresholdBytesPerSecond,
                reasons);
            CandidateTransitionsRecorded++;
            QueueCalibrationWrite(() =>
                _calibrationMetricsStore.AppendCandidateTransition(familyKey, metric));
        }
    }

    private static bool HasActiveLongTermStableReference(
        ProcessFamilySnapshot? unprotectedFamily,
        ApplicationStableLearningRecord? record,
        StableStateSuppressionSettings? settings,
        DateTimeOffset now)
    {
        if (unprotectedFamily is null || record is null || settings is null ||
            record.ComponentKeys.Count == 0 ||
            StableStateSuppressionPolicy.TryGetSuppressionLimit(record, settings, now) is not { } limit)
            return false;

        var components = ApplicationComponentIdentity.GroupProcesses(unprotectedFamily);
        if (!record.ComponentKeys.All(components.ContainsKey)) return false;
        var workingSet = record.ComponentKeys.Aggregate(0L, (total, key) =>
        {
            var componentBytes = components[key].Aggregate(0L, (componentTotal, process) =>
            {
                var bytes = Math.Max(0, process.WorkingSetBytes);
                return bytes > long.MaxValue - componentTotal ? long.MaxValue : componentTotal + bytes;
            });
            return componentBytes > long.MaxValue - total ? long.MaxValue : total + componentBytes;
        });
        return workingSet <= limit;
    }
}
