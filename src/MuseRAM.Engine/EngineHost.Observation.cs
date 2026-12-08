using System.Diagnostics;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private IReadOnlyList<NaturalStableStateSnapshot> _previousNaturalSnapshots = Array.Empty<NaturalStableStateSnapshot>();
    internal event Action<string>? ObservationAdvanced;
    private readonly AppOverheadSampler _overheadSampler = new();
    internal AppOverheadSnapshot? ProtocolOverhead { get; private set; }
    internal int? InterfaceProcessId { get; set; }

    public async Task<EngineObservationOutcome> ObserveAsync(IEngineObservationHooks hooks)
    {
        using var allocation = MeasureAllocation(observe: true);
        PruneLastTrimHistory(Array.Empty<ProcessSnapshot>(), DateTimeOffset.UtcNow);
        var lastTrimTimes = _lastTrimTimes.ToDictionary(pair => pair.Key, pair => pair.Value);
        var lastTrimProcessStartTimes = _lastTrimProcessStartTimes.ToDictionary(
            pair => pair.Key,
            pair => pair.Value);
        var capture = await Task.Run(() =>
        {
            var overhead = _overheadSampler.Capture();
            var started = Stopwatch.GetTimestamp();
            var snapshots = _captureProcesses is null ? _processSampler.Capture(
                lastTrimTimes,
                lastTrimProcessStartTimes) : _captureProcesses();
            return (
                Snapshots: snapshots,
                Overhead: overhead,
                Elapsed: Stopwatch.GetElapsedTime(started),
                Diagnostics: _processSampler.LastCaptureDiagnostics);
        });
        allocation.Complete("capture");
        ProtocolOverhead = capture.Overhead;
        // The native sampler already excludes the current PID. Keep synthetic capture fixtures
        // able to exercise the lower-level self-protection refusal with that PID.
        var enginePath = Environment.ProcessPath;
        var processes = capture.Snapshots.Where(process => process.ProcessId != InterfaceProcessId && !MuseRamProcessIdentity.IsInterfaceProcess(
            process.ProcessId, process.ExecutablePath, Environment.ProcessId, enginePath)).ToArray();
        _lastProcessCaptureDuration = capture.Elapsed;
        _lastProcessCaptureDiagnostics = capture.Diagnostics;
        PruneLastTrimHistory(processes, DateTimeOffset.UtcNow);
        allocation.Complete("filter and trim history");
        _families = ApplicationFamilyGrouper.Group(processes);
        allocation.Complete("grouping");
        ObserveHealth();
        allocation.Complete("health");
        UpdateMemoryCaps(processes);
        ReconcileFreezes();
        allocation.Complete("caps and freezes");
        var applicationRules = ApplicationOptimizationRuleSettings.Resolve(_settings);
        SynchronizeApplicationRuleStates(applicationRules);
        if (_pendingApplicationRuleProgress.Count > 0)
        {
            _applicationRuleRuntime.RestoreProgress(
                _pendingApplicationRuleProgress,
                applicationRules,
                _families,
                DateTimeOffset.UtcNow);
            _pendingApplicationRuleProgress = Array.Empty<ApplicationOptimizationRuleTargetProgress>();
            RestoreApplicationRuleDisplayStates(applicationRules);
        }
        var ruleProfileThreshold = _settings.ResolveOptimizationSettings(manual: false)
            .MinimumFamilyWorkingSetBytes;
        foreach (var rule in applicationRules.Where(rule =>
                     rule.TriggerMode == ApplicationOptimizationRuleTriggerMode.Delayed))
            _applicationRuleRuntime.ObserveWorkingSet(rule, _families, ruleProfileThreshold);
        allocation.Complete("rule synchronization");
        var candidateIdleSettings = _settings.ResolveOptimizationSettings(manual: false) with
        {
            EnhancedSafety = _settings.EnhancedSafety,
            IntelligentCandidateSelection = _settings.IntelligentCandidateSelection
        };
        var candidateObservedAt = DateTimeOffset.Now;
        _candidateIdleReadiness = _candidateIdleTracker.Observe(_families, candidateIdleSettings, candidateObservedAt);
        allocation.Complete("candidate idle");
        _taskActivityTracker.Observe(_families, candidateObservedAt);
        allocation.Complete("task activity");
        NotifyStateEvent(Protocol.EngineEventKind.RuleStatesChanged);
        ObservationAdvanced?.Invoke("rules");
        var learningRevision = _applicationBackoffTracker.LearningRevision;
        _applicationBackoffTracker.Observe(
            _families,
            DateTimeOffset.Now,
            _settings.IntelligentCandidateSelection);
        _sustainedReleaseTracker.Observe(_families, candidateObservedAt);
        DrainSustainedReleaseOutcomes();
        foreach (var outcome in _applicationBackoffTracker.DrainCompletedOutcomes())
        {
            var completedOutcome = outcome;
            ApplyCompletedApplicationRuleOutcome(completedOutcome);
            QueueCalibrationWrite(() => _calibrationMetricsStore.AppendApplicationOutcome(completedOutcome));
        }
        var reboundObservedAt = DateTimeOffset.Now;
        _applicationReboundDetailTracker.Observe(_families, reboundObservedAt);
        _globalReclaimDetailTracker.Observe(_families, reboundObservedAt);
        SynchronizeReboundRunHistory(reboundObservedAt);
        SynchronizeGlobalReclaimRunHistory(reboundObservedAt);
        SaveReboundHistoryIfDue(reboundObservedAt);
        NotifyStateEvent(Protocol.EngineEventKind.ReboundHistoryChanged);
        ObservationAdvanced?.Invoke("rebound");
        allocation.Complete("backoff and rebound");
        var activityProtection = CurrentProtectionRules();
        var activityProtectionContext = activityProtection.CreateContext(
            _families.SelectMany(family => family.Processes));
        var observableFamilies = _families
            .Select(family => activityProtection.FilterUnprotectedProcesses(
                family,
                activityProtectionContext))
            .Where(family => family is not null)
            .Select(family => family!)
            .ToArray();
        var activityObservedAt = DateTimeOffset.UtcNow;
        RestorePendingRuntimeProgress(candidateIdleSettings, activityObservedAt);
        _activity = _activityTracker.Observe(
            observableFamilies,
            activityObservedAt,
            candidateIdleSettings.ActiveCpuThresholdPercent,
            candidateIdleSettings.ActiveIoThresholdBytesPerSecond);
        _strictActivity = _strictActivityTracker.Observe(
            observableFamilies,
            activityObservedAt);
        allocation.Complete("background activity");
        if (_settings.DiagnosticDataCollectionEnabled)
        {
            _activityThresholdShadowStates = _activityThresholdShadowTracker.Observe(
                observableFamilies,
                activityObservedAt,
                candidateIdleSettings,
                _settings.ActiveCustomProfile?.BaseProfile ?? _settings.Profile);
            RecordProcessActivitySamples(hooks, activityObservedAt);
        }
        allocation.Complete("activity diagnostics");
        if (!_memoryStatus.TryGetSnapshot(out _currentMemory))
        {
            return new EngineObservationOutcome(false, applicationRules);
        }

        RecordProtocolMemory(_currentMemory);
        var longTermRetrySettings = _settings.ResolveOptimizationSettings(manual: false);
        var severeMemoryPressure = OptimizationPlanner.IsSevereMemoryPressureRegardlessOfOptimizationOverride(
            _currentMemory,
            longTermRetrySettings);
        var naturalStableSettings = _settings.ResolveStableStateSuppressionSettings();
        var stableObservationEnabled =
            _settings.IntelligentCandidateSelection && naturalStableSettings is not null;
        var longTermRetryGrowthSettings = naturalStableSettings ??
            StableStateSuppressionSettings.For(
                _settings.ActiveCustomProfile?.BaseProfile ?? _settings.Profile);
        allocation.Complete("memory and stable inputs");
        var naturalSnapshots = stableObservationEnabled
            ? StableStateSuppressionPolicy.NaturalStableStateSnapshots(
                _families, candidateIdleSettings, CurrentProtectionRules(), _candidateIdleReadiness,
                _applicationBackoffTracker.FamilyStableLearningRecords,
                _applicationBackoffTracker.NaturalStableScopeRequests(activityObservedAt), _previousNaturalSnapshots)
            : Array.Empty<NaturalStableStateSnapshot>();
        _previousNaturalSnapshots = naturalSnapshots;
        allocation.Complete("stable snapshot construction");
        var gatedSnapshots = stableObservationEnabled
            ? ExcludeMemoryCapped(hooks, ApplyFirstBootStableReviewGate(hooks, naturalSnapshots))
            : naturalSnapshots;
        allocation.Complete("stable gates");
        _applicationBackoffTracker.ObserveNaturalStableStates(
            gatedSnapshots,
            DateTimeOffset.Now,
            naturalStableSettings,
            severeMemoryPressure,
            stableObservationEnabled);
        foreach (var observation in _applicationBackoffTracker.DrainCompletedStableObservations())
        {
            if (observation.Decision == ApplicationStableObservationDecision.FirstBootAnchorExceeded)
                _firstBootAnchorExceededScopeKeys.Add(observation.ScopeKey);
            if (observation.Decision is ApplicationStableObservationDecision.FirstBootAnchorExceeded or
                ApplicationStableObservationDecision.Converged)
            {
                CompleteFirstBootAnchorReview(observation.ScopeKey);
            }
            var completedObservation = observation;
            QueueCalibrationWrite(() =>
                _calibrationMetricsStore.AppendStableStateObservation(completedObservation));
        }
        if (_applicationBackoffTracker.LearningRevision != learningRevision)
            SaveBenefitLearning();
        NotifyStateEvent(Protocol.EngineEventKind.BenefitLearningChanged);
        ObservationAdvanced?.Invoke("learning");
        allocation.Complete("natural stable learning");
        _applicationBackoffTracker.UpdateLongTermRetryPermissions(
            _families,
            severeMemoryPressure,
            longTermRetrySettings.MinimumFamilyWorkingSetBytes,
            longTermRetryGrowthSettings,
            DateTimeOffset.Now);
        allocation.Complete("retry permissions");
        ObservationRevision++;
        ProcessObservedAt = DateTimeOffset.Now;
        ObservationAdvanced?.Invoke("retry");
        return new EngineObservationOutcome(true, applicationRules);
    }

    internal void PruneLastTrimHistory(
        IReadOnlyList<ProcessSnapshot> currentProcesses,
        DateTimeOffset now)
    {
        if (_lastTrimTimes.Count == 0 && _lastTrimProcessStartTimes.Count == 0) return;
        var currentStartTimes = new Dictionary<int, long?> (currentProcesses.Count);
        foreach (var process in currentProcesses)
            currentStartTimes.TryAdd(process.ProcessId, process.StartTimeFileTimeUtc);
        foreach (var processId in _lastTrimTimes.Keys.ToArray())
        {
            var currentProcessObserved = currentStartTimes.TryGetValue(
                processId,
                out var currentStartTimeFileTimeUtc);
            if (!_lastTrimProcessStartTimes.TryGetValue(processId, out var recordedStartTimeFileTimeUtc) ||
                ProcessTrimHistoryPolicy.ShouldDiscard(
                    _lastTrimTimes[processId],
                    recordedStartTimeFileTimeUtc,
                    currentProcessObserved,
                    currentStartTimeFileTimeUtc,
                    now))
            {
                _lastTrimTimes.Remove(processId);
                _lastTrimProcessStartTimes.Remove(processId);
            }
        }

        foreach (var processId in _lastTrimProcessStartTimes.Keys
                     .Where(processId => !_lastTrimTimes.ContainsKey(processId))
                     .ToArray())
        {
            _lastTrimProcessStartTimes.Remove(processId);
        }
    }


    internal void SynchronizeApplicationRuleStates(
        IReadOnlyList<ApplicationOptimizationRule> rules)
    {
        var activeIds = rules.Select(rule => rule.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var ruleId in _applicationRuleStates.Keys
                     .Where(ruleId => !activeIds.Contains(ruleId))
                     .ToArray())
        {
            _applicationRuleStates.Remove(ruleId);
            _applicationRuleRuntime.ResetExecutionForRule(ruleId);
        }
    }

    internal void RestoreApplicationRuleDisplayStates(IReadOnlyList<ApplicationOptimizationRule> rules)
    {
        foreach (var rule in rules)
        {
            var targetStates = (rule.Targets ?? new List<ApplicationOptimizationRuleTarget>())
                .Select(target => _applicationRuleRuntime.GetTargetState(rule, target))
                .ToArray();
            var lastStartedAt = targetStates
                .Where(state => state.LastExecutionStartedAt.HasValue)
                .Select(state => state.LastExecutionStartedAt)
                .Max();
            var lastExecutionAt = targetStates
                .SelectMany(state => state.ProcessStates.Values
                    .Where(process => process.LastSuccessfulTrimAt.HasValue)
                    .Select(process => process.LastSuccessfulTrimAt)
                    .Append(state.LastDelayExecutionAt))
                .Where(value => value.HasValue)
                .Max();
            if (!lastStartedAt.HasValue && !lastExecutionAt.HasValue && targetStates.All(state =>
                    string.IsNullOrWhiteSpace(state.LastSkippedReason) && string.IsNullOrWhiteSpace(state.LastSkippedReasonCode))) continue;

            var latestStates = targetStates
                .Where(state => state.LastExecutionStartedAt == lastStartedAt)
                .ToArray();
            _applicationRuleStates[rule.Id] = new ApplicationOptimizationRuleExecutionState
            {
                ExecutionsCompleted = targetStates.Sum(state => Math.Max(0, state.DelayExecutionsCompleted)),
                LastExecutionAt = lastExecutionAt,
                LastExecutionStartedAt = lastStartedAt,
                LastReleasedBytes = latestStates.Sum(state => Math.Max(0, state.LastReleasedBytes)),
                LastRetainedBytes = latestStates.Any(state => state.LastRetainedBytes.HasValue)
                    ? latestStates.Sum(state => Math.Max(0, state.LastRetainedBytes ?? 0))
                    : null,
                LastSkippedReasonCode = latestStates.Select(state => state.LastSkippedReasonCode)
                    .FirstOrDefault(reason => !string.IsNullOrWhiteSpace(reason)),
                LastSkippedReasonArguments = latestStates.FirstOrDefault(state =>
                    !string.IsNullOrWhiteSpace(state.LastSkippedReasonCode))?.LastSkippedReasonArguments,
                LastSkippedReason = latestStates.Select(state => state.LastSkippedReason)
                    .FirstOrDefault(reason => !string.IsNullOrWhiteSpace(reason))
            };
        }
    }

    internal void DrainSustainedReleaseOutcomes()
    {
        foreach (var outcome in _sustainedReleaseTracker.DrainCompleted())
        {
            _releasePacingPolicy.RecordOutcome(outcome);
            if (_settings.DiagnosticDataCollectionEnabled)
                QueueCalibrationWrite(() => _calibrationMetricsStore.AppendSustainedRelease(outcome));
        }
    }

    internal void ApplyCompletedApplicationRuleOutcome(ApplicationReboundOutcome outcome)
    {
        if (outcome.RunContext?.Trigger != OptimizationTriggerKind.ApplicationRule)
            return;
        foreach (var state in _applicationRuleStates.Values)
        {
            if (state.LastExecutionStartedAt != outcome.StartedAt) continue;
            state.LastRetainedBytes = (state.LastRetainedBytes ?? 0) +
                                      Math.Max(0, outcome.RetainedBytes);
        }
        if (!string.IsNullOrWhiteSpace(outcome.ComponentKey) &&
            _applicationRuleOutcomeAttributions.TryGetValue(
                new ApplicationRuleOutcomeAttributionKey(outcome.StartedAt, outcome.ComponentKey),
                out var targets))
        {
            foreach (var target in targets)
                _applicationRuleRuntime.RecordRetainedOutcome(
                    target.RuleId,
                    target.TargetIdentity,
                    outcome.StartedAt,
                    outcome.RetainedBytes);
        }
    }

    internal void SynchronizeReboundRunHistory(DateTimeOffset now)
    {
        var details = _applicationReboundDetailTracker.Details;
        if (details.Count == 0) return;

        if (_activeReboundRunSequence is null)
        {
            var sequence = ++_nextReboundRunSequence;
            _activeReboundRunSequence = sequence;
            _reboundRunHistory.Insert(0, new ReboundHistoryRun(
                sequence,
                _pendingReboundRunKind,
                _applicationReboundDetailTracker.StartedAt ?? now,
                null,
                ReboundObservationState.Observing,
                Array.Empty<ReboundHistoryDetail>()));
        }

        var index = _reboundRunHistory.FindIndex(run => run.Sequence == _activeReboundRunSequence.Value);
        if (index < 0) return;
        var tracking = _applicationReboundDetailTracker.IsTracking(now);
        _reboundRunHistory[index] = _reboundRunHistory[index] with
        {
            FinishedAt = tracking
                ? null
                : _applicationReboundDetailTracker.CompletedAt ??
                  _applicationReboundDetailTracker.ExpectedCompletionAt ?? now,
            State = tracking ? ReboundObservationState.Observing : ReboundObservationState.Completed,
            Details = details.Select(detail => new ReboundHistoryDetail(
                detail.DisplayName,
                detail.ReleasedBytes,
                detail.RegainedBytes)).ToArray()
        };
    }

    internal void SynchronizeGlobalReclaimRunHistory(DateTimeOffset now)
    {
        var details = _globalReclaimDetailTracker.Details;
        if (details.Count == 0) return;

        if (_activeGlobalReclaimRunSequence is null)
        {
            var sequence = ++_nextReboundRunSequence;
            _activeGlobalReclaimRunSequence = sequence;
            _reboundRunHistory.Insert(0, new ReboundHistoryRun(
                sequence,
                OptimizationRunKind.GlobalReclaim,
                _globalReclaimDetailTracker.StartedAt ?? now,
                null,
                ReboundObservationState.Observing,
                Array.Empty<ReboundHistoryDetail>()));
        }

        var index = _reboundRunHistory.FindIndex(run => run.Sequence == _activeGlobalReclaimRunSequence.Value);
        if (index < 0) return;
        var tracking = _globalReclaimDetailTracker.IsTracking(now);
        _reboundRunHistory[index] = _reboundRunHistory[index] with
        {
            FinishedAt = tracking
                ? null
                : _globalReclaimDetailTracker.CompletedAt ??
                  _globalReclaimDetailTracker.ExpectedCompletionAt ?? now,
            State = tracking ? ReboundObservationState.Observing : ReboundObservationState.Completed,
            Details = details.Select(detail => new ReboundHistoryDetail(
                detail.DisplayName,
                detail.ReleasedBytes,
                detail.RegainedBytes)).ToArray()
        };
    }

    internal void SaveReboundHistoryIfDue(DateTimeOffset now, bool force = false)
    {
        if (_reboundRunHistory.Count == 0 ||
            !force && _lastReboundHistorySaveAt.HasValue &&
            now - _lastReboundHistorySaveAt.Value < RuntimeProgressPolicy.SaveInterval)
        {
            return;
        }

        try
        {
            _reboundHistoryStore.Save(_reboundRunHistory, DateTimeOffset.UtcNow);
            _lastReboundHistorySaveAt = now;
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to save rebound history.", exception);
        }
    }

    internal void LoadReboundHistory(ReboundHistoryDocument document)
    {
        _reboundRunHistory.Clear();
        _reboundRunHistory.AddRange(document.Runs.Select(run =>
            run.State == ReboundObservationState.Observing
                ? run with
                {
                    FinishedAt = run.FinishedAt ?? document.SavedAtUtc,
                    State = ReboundObservationState.Replaced
                }
                : run));
        _nextReboundRunSequence = _reboundRunHistory.Count == 0
            ? 0
            : _reboundRunHistory.Max(run => run.Sequence);
        _activeReboundRunSequence = null;
        _lastReboundHistorySaveAt = document.SavedAtUtc;
    }

    internal ProtectionRules CurrentProtectionRules() => _settings.CreateProtectionRules();

    internal (
        IReadOnlySet<string> BlockedComponents,
        IReadOnlySet<string> PendingComponents,
        IReadOnlySet<string> StableComponents) CurrentLearningFilters(DateTimeOffset now)
    {
        var optimizationSettings = _settings.ResolveOptimizationSettings(manual: false);
        var protection = CurrentProtectionRules();
        var stableSettings = _settings.IntelligentCandidateSelection
            ? _settings.ResolveStableStateSuppressionSettings()
            : null;
        var stableComponents = stableSettings is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : StableStateSuppressionPolicy.SuppressedComponentKeys(
                _families,
                _applicationBackoffTracker.FamilyStableLearningRecords,
                optimizationSettings,
                protection,
                stableSettings,
                now,
                _applicationBackoffTracker.StableCandidateStatuses,
                _settings.StableAnchorSettings);
        var pendingComponents = _applicationBackoffTracker.PendingObservationComponentKeys(now);
        if (stableSettings is not null)
        {
            pendingComponents = pendingComponents
                .Concat(_applicationBackoffTracker.NaturalStableObservationComponentKeys())
                .Concat(_applicationBackoffTracker.NaturalStableGrowthReviewComponentKeys())
                .Concat(_applicationBackoffTracker.NaturalStableProvisionalValidationComponentKeys())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        return (
            _applicationBackoffTracker.BlockedComponentKeys(now),
            pendingComponents,
            stableComponents);
    }

    internal void RestorePendingRuntimeProgress(
        OptimizationSettings settings,
        DateTimeOffset now)
    {
        foreach (var item in _pendingRuntimeTrimHistory.ToArray())
        {
            var process = _families.SelectMany(family => family.Processes).FirstOrDefault(candidate =>
                candidate.ProcessId == item.ProcessId &&
                candidate.StartTimeFileTimeUtc == item.ProcessStartTimeFileTimeUtc);
            _pendingRuntimeTrimHistory.Remove(item);
            if (process is null) continue;
            _lastTrimTimes[item.ProcessId] = RuntimeProgressPolicy.RestoreAnchor(item.ElapsedSeconds, now);
            _lastTrimProcessStartTimes[item.ProcessId] = item.ProcessStartTimeFileTimeUtc;
        }

        foreach (var item in _pendingRuntimeActivities.ToArray())
        {
            var family = _families.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, item.FamilyKey, StringComparison.OrdinalIgnoreCase));
            if (family is null)
            {
                _pendingRuntimeActivities.Remove(item);
                continue;
            }

            var anchor = family.Processes.FirstOrDefault(process =>
                process.ProcessId == item.AnchorProcessId &&
                process.StartTimeFileTimeUtc == item.AnchorProcessStartTimeFileTimeUtc);
            if (anchor is null || family.HasForegroundProcess)
            {
                _pendingRuntimeActivities.Remove(item);
                continue;
            }

            if (family.Processes.Any(process =>
                    !process.HasReliableActivitySample ||
                    !_candidateIdleReadiness.TryGetValue(process.ProcessId, out var readiness) ||
                    readiness.ConsecutiveReliableLowActivitySamples <
                        CandidateIdleTracker.MinimumReliableLowActivitySamples))
            {
                continue;
            }

            if (family.Processes.Any(process =>
                    process.CpuPercent >= settings.ActiveCpuThresholdPercent ||
                    process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond))
            {
                _pendingRuntimeActivities.Remove(item);
                continue;
            }

            _activityTracker.RestoreProgress(
                item.FamilyKey,
                TimeSpan.FromSeconds(item.ObservedSeconds),
                TimeSpan.FromSeconds(item.IdleSeconds),
                item.SampleCount,
                now);
            _pendingRuntimeActivities.Remove(item);
        }
    }

    internal void RecordProcessActivitySamples(IEngineObservationHooks hooks, DateTimeOffset now)
    {
        if (!_settings.DiagnosticDataCollectionEnabled) return;
        var settings = _settings.ResolveOptimizationSettings(manual: false) with
        {
            EnhancedSafety = _settings.EnhancedSafety,
            IgnoreMemoryPressureThreshold = true,
            IntelligentCandidateSelection = _settings.IntelligentCandidateSelection,
            MaxApplications = int.MaxValue
        };
        // Expire pacing history on every diagnostic sample, even when no metric needs a plan.
        var releasePacingFamilies = _releasePacingPolicy.BlockedFamilyKeys(now, _sustainedReleaseTracker);
        OptimizationPlan? plan = null;
        OptimizationPlan GetPlan()
        {
            if (plan is not null) return plan;
            var protection = CurrentProtectionRules();
            var learningFilters = CurrentLearningFilters(now);
            return plan = _planner.CreatePlan(
                _currentMemory,
                _families,
                settings,
                protection,
                _lastTrimTimes,
                now,
                manual: false,
                _activity,
                automaticBackoffFamilies: null,
                outcomeMultipliers: _applicationBackoffTracker.OutcomeMultipliers,
                intelligentPreview: true,
                learningConfidences: _applicationBackoffTracker.LearningConfidences,
                candidateIdleReadiness: _candidateIdleReadiness,
                pendingReboundObservationFamilies: null,
                lastTrimProcessStartTimes: _lastTrimProcessStartTimes,
                automaticBackoffComponents: learningFilters.BlockedComponents,
                pendingReboundObservationComponents: learningFilters.PendingComponents,
                stableSuppressedComponents: learningFilters.StableComponents,
                cappedComponents: _memoryCaps.CappedComponentKeys,
                releasePacingFamilies: releasePacingFamilies,
                enforceWindowlessQuietPeriod: true,
                workingTaskProcessIds: _taskActivityTracker.WorkingTaskProcessIds(_families, now),
                frozenComponents: _freezes.FrozenComponentKeys);
        }
        var runContext = CreateOptimizationRunContext(
            _settings,
            manual: false,
            scheduled: false,
            longIdle: false);
        var observations = _processIoCalibrationTracker.Observe(
            runContext,
            now,
            GetPlan,
            settings,
            _families);
        foreach (var observation in observations)
        {
            QueueCalibrationWrite(() => _calibrationMetricsStore.AppendProcessIoSample(
                observation.FamilyKey,
                observation.Metric));
        }
        var cpuObservations = _processCpuCalibrationTracker.Observe(
            runContext,
            now,
            GetPlan,
            settings,
            _families);
        foreach (var observation in cpuObservations)
        {
            QueueCalibrationWrite(() => _calibrationMetricsStore.AppendProcessCpuSample(
                observation.FamilyKey,
                observation.Metric));
        }
    }

    private readonly Dictionary<string, (string Launch, string Identity)> _stableReviewIdentities = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenStableReviewScopes = new(StringComparer.Ordinal);

    internal IReadOnlyList<NaturalStableStateSnapshot> ApplyFirstBootStableReviewGate(IEngineObservationHooks hooks,
        IReadOnlyList<NaturalStableStateSnapshot> snapshots)
    {
        var bootStartedAt = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        // TickCount and UtcNow are sampled separately.  Persist a minute bucket so a
        // MuseRAM restart during the same Windows boot cannot look like a new boot.
        var bootTicks = bootStartedAt.UtcTicks -
                        bootStartedAt.UtcTicks % TimeSpan.TicksPerMinute;
        if (_settings.FirstBootStableReviewBootUtcTicks != bootTicks)
        {
            if (!hooks.TryUpdateSettings(settings =>
                {
                    settings.FirstBootStableReviewBootUtcTicks = bootTicks;
                    settings.FirstBootStableReviewLaunches.Clear();
                }))
            {
                return snapshots;
            }
            _firstBootAnchorExceededScopeKeys.Clear();
        }

        var seen = _settings.FirstBootStableReviewLaunches.ToHashSet(StringComparer.Ordinal);
        _seenStableReviewScopes.Clear();
        var changed = false;
        var result = new List<NaturalStableStateSnapshot>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            _seenStableReviewScopes.Add(snapshot.ScopeKey);
            if (!_stableReviewIdentities.TryGetValue(snapshot.ScopeKey, out var cached) ||
                !string.Equals(cached.Launch, snapshot.LaunchSignature, StringComparison.Ordinal))
            {
                cached = (snapshot.LaunchSignature, $"{snapshot.ScopeKey}|{snapshot.LaunchSignature}");
                _stableReviewIdentities[snapshot.ScopeKey] = cached;
            }
            var identity = cached.Identity;
            var isFirstInstanceThisBoot = !seen.Contains(identity);
            if (isFirstInstanceThisBoot)
            {
                seen.Add(identity);
                changed = true;
                _firstBootAnchorExceededScopeKeys.Remove(snapshot.ScopeKey);
                _firstBootAnchorPendingLaunchesByScope[snapshot.ScopeKey] = snapshot.LaunchSignature;
            }
            var requiresAnchorGate = _firstBootAnchorPendingLaunchesByScope.TryGetValue(
                snapshot.ScopeKey, out var pendingLaunchSignature) &&
                string.Equals(pendingLaunchSignature, snapshot.LaunchSignature, StringComparison.Ordinal);
            result.Add(snapshot with { RequiresFirstBootAnchorGate = requiresAnchorGate });
        }
        foreach (var scope in _stableReviewIdentities.Keys.Where(scope => !_seenStableReviewScopes.Contains(scope)).ToArray())
            _stableReviewIdentities.Remove(scope);
        if (changed)
        {
            _ = hooks.TryUpdateSettings(settings =>
            {
                settings.FirstBootStableReviewLaunches = seen.Take(512).ToList();
            });
        }
        return result;
    }

    internal IReadOnlyList<NaturalStableStateSnapshot> ExcludeMemoryCapped(IEngineObservationHooks hooks,
        IReadOnlyList<NaturalStableStateSnapshot> snapshots)
    {
        var capped = _memoryCaps.CappedComponentKeys.Concat(_freezes.FrozenComponentKeys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (capped.Count == 0) return snapshots;
        return snapshots
            .Where(snapshot => !snapshot.ComponentKeys.Any(capped.Contains) &&
                               !snapshot.FamilyScopeComponentKeys.Any(capped.Contains))
            .ToArray();
    }

    internal void CompleteFirstBootAnchorReview(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey)) return;
        _firstBootAnchorPendingLaunchesByScope.Remove(scopeKey);
    }

    internal void SaveBenefitLearning()
    {
        try
        {
            _benefitLearningStore.Save(
                _applicationBackoffTracker.LearningRecords,
                _dismissedSuggestionIds,
                _applicationBackoffTracker.FamilyStableLearningRecords);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to save benefit-learning data.", exception);
        }
    }

    internal void SaveRuntimeProgressIfDue(IEngineObservationHooks hooks, bool force = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (!_settings.RuntimeProgressPersistenceEnabled ||
            !force && _lastRuntimeProgressSaveAt.HasValue &&
            now - _lastRuntimeProgressSaveAt.Value < RuntimeProgressPolicy.SaveInterval)
        {
            return;
        }

        try
        {
            _runtimeProgressStore.Save(CaptureRuntimeProgress(hooks, now));
            _lastRuntimeProgressSaveAt = now;
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to save runtime progress.", exception);
        }
    }

    internal RuntimeProgressDocument CaptureRuntimeProgress(IEngineObservationHooks hooks, DateTimeOffset now)
    {
        var activities = _pendingRuntimeActivities.ToList();
        var activityKeys = activities
            .Select(item => item.FamilyKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _activity)
        {
            if (activityKeys.Contains(pair.Key)) continue;
            ProcessFamilySnapshot? family = null;
            for (var i = 0; i < _families.Count; i++)
                if (string.Equals(_families[i].Key, pair.Key, StringComparison.OrdinalIgnoreCase))
                {
                    family = _families[i];
                    break;
                }
            ProcessSnapshot? anchor = null;
            if (family is not null)
                foreach (var process in family.Processes)
                {
                    if (process.StartTimeFileTimeUtc is not > 0) continue;
                    if (anchor is null || process.StartTimeFileTimeUtc < anchor.StartTimeFileTimeUtc ||
                        process.StartTimeFileTimeUtc == anchor.StartTimeFileTimeUtc && process.ProcessId < anchor.ProcessId)
                        anchor = process;
                }
            if (anchor?.StartTimeFileTimeUtc is not { } anchorStartTime) continue;
            activities.Add(new RuntimeActivityProgress(
                pair.Key,
                anchor.ProcessId,
                anchorStartTime,
                Math.Max(0, pair.Value.ObservedFor.TotalSeconds),
                Math.Max(0, pair.Value.IdleFor.TotalSeconds),
                Math.Max(0, pair.Value.SampleCount)));
            activityKeys.Add(pair.Key);
        }

        var trimHistory = _pendingRuntimeTrimHistory.ToList();
        var trimProcessIds = trimHistory.Select(item => item.ProcessId).ToHashSet();
        foreach (var pair in _lastTrimTimes)
        {
            if (trimProcessIds.Contains(pair.Key)) continue;
            if (!_lastTrimProcessStartTimes.TryGetValue(pair.Key, out var startTime) || startTime <= 0) continue;
            trimHistory.Add(new RuntimeTrimProgress(
                pair.Key,
                startTime,
                RuntimeProgressPolicy.ElapsedSeconds(pair.Value, now)));
            trimProcessIds.Add(pair.Key);
        }

        return new RuntimeProgressDocument(
            RuntimeProgressStore.CurrentSchemaVersion,
            now,
            RuntimeProgressPolicy.ElapsedSeconds(_scheduledOptimizationAnchor, now),
            RuntimeProgressPolicy.ElapsedSeconds(_lastSuccessfulOptimizationAt, now),
            _automaticOptimizationSafetyAnchor is { } safety
                ? RuntimeProgressPolicy.ElapsedSeconds(safety, now)
                : null,
            _cumulativeTrimBytes,
            _cumulativeNetGainBytes,
            _recentTrimBytes,
            _recentNetGainBytes,
            activities,
            trimHistory,
            _applicationBackoffTracker.CaptureProgress(now),
            hooks.CurrentSessionUptime().TotalSeconds,
            _applicationRuleRuntime.CaptureProgress(
                ApplicationOptimizationRuleSettings.Resolve(_settings),
                now),
            _applicationBackoffTracker.CaptureNaturalStableObservationProgress(),
            _applicationBackoffTracker.CaptureHistoricalReviewSessionProgress(),
            _releasePacingPolicy.Export(),
            _sustainedReleaseTracker.ExportPending());
    }

    internal void QueueCalibrationWrite(Action write)
    {
        if (!_settings.DiagnosticDataCollectionEnabled) return;
        if (Volatile.Read(ref _diagnosticClearInProgress) != 0) return;
        var generation = Volatile.Read(ref _calibrationWriteGeneration);
        lock (_calibrationWriteQueueGate)
        {
            _calibrationWriteQueue = _calibrationWriteQueue.ContinueWith(
                _ =>
                {
                    if (generation != Volatile.Read(ref _calibrationWriteGeneration)) return;
                    try { write(); }
                    catch (Exception exception)
                    {
                        _diagnosticLog.Warning("Unable to append queued calibration metrics.", exception);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    internal void FlushCalibrationWrites()
    {
        Task pending;
        lock (_calibrationWriteQueueGate) pending = _calibrationWriteQueue;
        try { _ = pending.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException)
        {
            // Individual writes already report their own failures.
        }
    }

    internal OptimizationRunContext CreateOptimizationRunContext(
        LocalSettings settings,
        bool manual,
        bool scheduled,
        bool longIdle = false,
        bool applicationRule = false,
        string? runId = null)
    {
        var customProfile = settings.ActiveCustomProfile;
        var baseProfile = customProfile?.BaseProfile ?? settings.Profile;
        var profileKey = customProfile is null
            ? $"builtin:{baseProfile}"
            : $"custom:{customProfile.Id}";
        var trigger = applicationRule
            ? OptimizationTriggerKind.ApplicationRule
            : longIdle
            ? OptimizationTriggerKind.LongIdle
            : scheduled
            ? OptimizationTriggerKind.Scheduled
            : manual
                ? OptimizationTriggerKind.Manual
                : OptimizationTriggerKind.Automatic;
        return new OptimizationRunContext(profileKey, baseProfile, trigger, _currentAppVersion)
        {
            RunId = runId
        };
    }
}
