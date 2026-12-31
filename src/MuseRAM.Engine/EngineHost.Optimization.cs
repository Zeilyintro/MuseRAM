using System.Diagnostics;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private readonly WorkingSetTrimmer _trimmer = new();
    private readonly Dictionary<OptimizationTriggerKind, (DateTimeOffset RecordedAt, string Signature)>
        _lastCandidateCalibrations = new();
    private DateTimeOffset? _lastLargeMemoryOpportunityAt;
    private OptimizationResultDisplay? _lastOptimizationResult;
    private string _lastResultFallbackKey = "RuntimeNotRun";
    private string? _activeOptimizationRunId;
    private IReadOnlyList<ApplicationOptimizationRuleTargetDecision> _pendingApplicationRuleDecisions =
        Array.Empty<ApplicationOptimizationRuleTargetDecision>();
    internal Dictionary<OptimizationTriggerKind, (DateTimeOffset RecordedAt, string Signature)> LastCandidateCalibrations => _lastCandidateCalibrations;
    internal DateTimeOffset? LastLargeMemoryOpportunityAt { get => _lastLargeMemoryOpportunityAt; set => _lastLargeMemoryOpportunityAt = value; }
    internal WorkingSetTrimmer Trimmer => _trimmer;
    internal OptimizationResultDisplay? LastOptimizationResult { get => _lastOptimizationResult; set => _lastOptimizationResult = value; }
    internal string LastResultFallbackKey { get => _lastResultFallbackKey; set => _lastResultFallbackKey = value; }
    internal string? ActiveOptimizationRunId { get => _activeOptimizationRunId; set => _activeOptimizationRunId = value; }
    public sealed record OptimizationResultDisplay(long WorkingSetReductionBytes, long NetAvailableBytes);

    internal async Task RunOptimizationAsync(
        bool manual,
        bool scheduled,
        bool snapshotAlreadyRefreshed,
        bool hasExplicitTarget,
        bool longIdle,
        ProtectedOptimizationTarget? protectedTarget,
        ApplicationOptimizationRule? applicationRule,
        IEngineRunHooks hooks)
    {
        if (hooks.IsBusy) { hooks.SetRunResult(Protocol.EngineRunResultCode.Busy); return; }
        var longIdleEpisodeId = longIdle ? hooks.LongIdleEpisodeId : 0;
        var runId = Guid.NewGuid().ToString("N");
        hooks.BeginRun(runId);
        var runStartedAt = DateTimeOffset.UtcNow;
        var runContext = CreateOptimizationRunContext(
            _settings,
            manual,
            scheduled,
            longIdle,
            applicationRule is not null,
            runId);
        var unattended = !manual || scheduled;
        var busyStateEntered = false;
        OptimizationResourceSampler? resourceSampler = null;
        OptimizationResourceSample? resourceSample = null;
        var snapshotMilliseconds = 0d;
        var planningMilliseconds = 0d;
        var executionMilliseconds = 0d;
        var completionMilliseconds = 0d;
        var maximumUiDispatchDelayMilliseconds = 0d;
        var candidateCount = 0;
        var targetProcessCount = 0;
        var succeeded = 0;
        var skipped = 0;
        var skipReasons = new List<string>();
        var failed = 0;
        MemorySnapshot? telemetryBefore = null;
        MemorySnapshot? telemetryAfter = null;
        long? executionStarted = null;
        long? completionStarted = null;
        var startAutomaticSafetyWindow = false;
        var recordOptimizationRun = false;
        try
        {
            if (!unattended)
            {
                hooks.SetBusy(true);
                busyStateEntered = true;
                hooks.ReportStatus("OptimizationPreparing");
                await YieldForRender();
            }
            var snapshotStarted = Stopwatch.GetTimestamp();
            if (!snapshotAlreadyRefreshed &&
                !await hooks.RefreshSnapshotAsync())
            {
                hooks.SetRunResult(Protocol.EngineRunResultCode.SnapshotUnavailable);
                return;
            }
            snapshotMilliseconds = Stopwatch.GetElapsedTime(snapshotStarted).TotalMilliseconds;
            // Before the trim's "before" is taken, so its figures stay its own. One program's
            // optimization and scheduled runs leave the system alone.
            var clean = manual && !scheduled && !hasExplicitTarget
                ? await RunSystemCleanAsync(SystemCleanTrigger.ManualOptimization, hooks)
                : default;
            var before = _currentMemory;
            telemetryBefore = before;
            var runSettings = _settings;
            var settings = runSettings.ResolveOptimizationSettings(manual);
            settings = settings with
            {
                EnhancedSafety = runSettings.EnhancedSafety,
                IntelligentCandidateSelection = runSettings.IntelligentCandidateSelection,
                QuickCandidateSelection = !longIdle && (!manual || scheduled) && runSettings.QuickCandidateSelection,
                IgnoreMemoryPressureThreshold = longIdle || settings.IgnoreMemoryPressureThreshold
            };
            var planningStarted = Stopwatch.GetTimestamp();
            var targetFamilies = hooks.ResolveTargetFamilies();
            var targetDisplayName = hooks.TargetDisplayName;
            if (hasExplicitTarget && targetFamilies.Length == 0)
            {
                hooks.SetRunResult(Protocol.EngineRunResultCode.TargetGone);
                hooks.ReportStatus("SelectedApplicationNoLongerRunning");
                return;
            }
            if (targetFamilies.Any(family => family.HasForegroundProcess))
            {
                if (runSettings.EnhancedSafety)
                {
                    hooks.SetRunResult(Protocol.EngineRunResultCode.ForegroundBlocked);
                    hooks.ReportStatus("ForegroundOptimizationEnhancedSafetyBlocked");
                    return;
                }
                if (!hooks.ConfirmForegroundOptimization(targetDisplayName))
                {
                    return;
                }
                settings = settings with { AllowForegroundProcessTrim = true };
            }
            if (targetFamilies.Length > 0)
                settings = SelectedApplicationOptimizationPolicy.Apply(settings);
            // Plan with the final settings: the foreground confirmation and the selected-application
            // relaxations above must reach the planner, not only the execution step.
            var planningSettings = longIdle
                ? settings with { MaxApplications = 0 }
                : settings;
            var reboundSettings = runSettings.ResolveReboundSettings();
            var planNow = DateTimeOffset.Now;
            var lowPressurePlan = applicationRule is null && !manual &&
                                  !planningSettings.IgnoreMemoryPressureThreshold &&
                                  !OptimizationPlanner.HasMemoryPressure(before, planningSettings);
            var learningFilters = lowPressurePlan ? default : CurrentLearningFilters(planNow);
            runContext = CreateOptimizationRunContext(
                runSettings,
                manual,
                scheduled,
                longIdle,
                applicationRule is not null,
                runId);
            var followAutomaticRuleOverrides = !lowPressurePlan && applicationRule is null &&
                                               !manual &&
                                               !scheduled &&
                                               !longIdle
                ? ApplicationOptimizationRulePolicy.CreateAutomaticThresholdOverrides(
                    ApplicationOptimizationRuleSettings.Resolve(_settings),
                    _families,
                    _settings.AutoOptimization)
                : Array.Empty<AutomaticOptimizationThresholdOverride>();
            var followAutomaticRuleProcessIds = followAutomaticRuleOverrides
                .GroupBy(item => item.FamilyKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.SelectMany(item => item.ProcessIds).ToHashSet(),
                    StringComparer.OrdinalIgnoreCase);
            var plan = applicationRule is not null
                ? CreateApplicationRulePlan(applicationRule, planningSettings, planNow)
                : _planner.CreatePlan(
                    before,
                    _families,
                    planningSettings,
                    protectedTarget is null
                        ? CurrentProtectionRules()
                        : new ProtectionRules(Array.Empty<ApplicationProtectionRule>()),
                    _lastTrimTimes,
                    planNow,
                    manual,
                    _activity,
                    automaticBackoffFamilies: null,
                    outcomeMultipliers: _applicationBackoffTracker.OutcomeMultipliers,
                    learningConfidences: _applicationBackoffTracker.LearningConfidences,
                    candidateIdleReadiness: _candidateIdleReadiness,
                    enforceUnattendedSafety: scheduled || longIdle,
                    pendingReboundObservationFamilies: null,
                    lastTrimProcessStartTimes: _lastTrimProcessStartTimes,
                    automaticBackoffComponents: learningFilters.BlockedComponents,
                    pendingReboundObservationComponents: learningFilters.PendingComponents,
                    stableSuppressedComponents: learningFilters.StableComponents,
            cappedComponents: _memoryCaps.CappedComponentKeys,
            releasePacingFamilies: _releasePacingPolicy.BlockedFamilyKeys(planNow, _sustainedReleaseTracker),
            enforceWindowlessQuietPeriod: true,
            workingTaskProcessIds: lowPressurePlan ? null : _taskActivityTracker.WorkingTaskProcessIds(_families, planNow),
            frozenComponents: _freezes.FrozenComponentKeys,
                    automaticThresholdOverrides: followAutomaticRuleOverrides);
            if (longIdle)
            {
                var minimumIdle = TimeSpan.FromMinutes(
                    LongIdleOptimizationPolicy.NormalizeMinutes(runSettings.LongIdleOptimizationMinutes));
                plan = CandidatePlanCalibrationPolicy.ApplyLongIdleFilter(
                    plan,
                    _activity,
                    minimumIdle,
                    settings.MaxApplications);
            }
            if (targetFamilies.Length > 0)
            {
                var targetFamilyKeys = targetFamilies
                    .Select(family => family.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var targetExecutablePaths = protectedTarget?.ExecutablePaths
                    .Select(NormalizeExecutablePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var targetCandidates = plan.Candidates
                    .Where(candidate => targetFamilyKeys.Contains(candidate.Family.Key))
                    .Select(candidate =>
                    {
                        if (targetExecutablePaths is null) return candidate;
                        var targetProcesses = candidate.TargetProcesses
                            .Where(process => !string.IsNullOrWhiteSpace(process.ExecutablePath) &&
                                targetExecutablePaths.Contains(
                                    NormalizeExecutablePath(process.ExecutablePath)))
                            .ToArray();
                        return targetProcesses.Length == 0
                            ? null
                            : candidate with
                            {
                                TargetProcesses = targetProcesses,
                                PotentialReleaseBytes = targetProcesses.Sum(process =>
                                    Math.Max(0, process.WorkingSetBytes))
                            };
                    })
                    .Where(candidate => candidate is not null)
                    .Select(candidate => candidate!)
                    .ToArray();
                plan = plan with
                {
                    ShouldRun = targetCandidates.Length > 0,
                    Candidates = targetCandidates,
                    Outcome = targetCandidates.Length == 0
                        ? OptimizationPlanOutcome.NoCandidates
                        : OptimizationPlanOutcome.CandidatesFound,
                    CandidateEvaluations = plan.CandidateEvaluations.Where(evaluation =>
                        targetFamilyKeys.Contains(evaluation.FamilyKey)).ToArray()
                };
            }
            planningMilliseconds = Stopwatch.GetElapsedTime(planningStarted).TotalMilliseconds;
            candidateCount = plan.Candidates.Count;
            targetProcessCount = plan.Candidates.Sum(candidate => candidate.TargetProcesses.Count);
            RecordCandidateCalibration(hooks, plan, settings, runContext, before);
            RecordLargeMemoryOpportunityIfDue(hooks, plan, settings, runContext, before, planNow);
            if (!plan.ShouldRun)
            {
                if (applicationRule is not null)
                    RecordApplicationRuleSkip(applicationRule, FormatApplicationRuleSkipReason(plan));
                hooks.ReportPlan(plan);
                _lastOptimizationResult = null;
                _lastResultFallbackKey = "NoAction";
                hooks.ReportResultFallback("NoAction");
                if (clean.Ran) ReportSystemClean(hooks, clean);
                if (manual && !scheduled)
                {
                    hooks.AddHistory(
                        plan.Outcome switch
                        {
                            OptimizationPlanOutcome.LowMemoryPressure => "PlanLowPressure",
                            OptimizationPlanOutcome.NoCandidates => "PlanNoCandidates",
                            _ => "PlanCandidatesFormat"
                        },
                        plan.Candidates.Count);
                    if (plan.Outcome == OptimizationPlanOutcome.NoCandidates)
                        hooks.ShowNoCandidatesDialog(plan, targetFamilies, targetDisplayName);
                }
                return;
            }
            if (!busyStateEntered)
            {
                if (hooks.IsBusy) { hooks.SetRunResult(Protocol.EngineRunResultCode.Busy); return; }
                hooks.SetBusy(true);
                busyStateEntered = true;
            }
            recordOptimizationRun = runSettings.DiagnosticDataCollectionEnabled;
            if (recordOptimizationRun)
            {
                _activeOptimizationRunId = runId;
                try
                {
                    resourceSampler = OptimizationResourceSampler.Start();
                }
                catch (Exception exception)
                {
                    _diagnosticLog.Warning("Unable to start optimization resource sampling.", exception);
                }
            }
            startAutomaticSafetyWindow = applicationRule is null &&
                                         AutomaticOptimizationSafetyWindow.ShouldStart(manual, scheduled);

            long workingSetReduction = 0;
            var reboundStartedAt = DateTimeOffset.Now;
            var historyFormatKey = applicationRule is not null
                ? "HistoryApplicationRuleOptimizationFormat"
                : scheduled
                ? "HistoryScheduledOptimizationFormat"
                : longIdle
                    ? "HistoryLongIdleOptimizationFormat"
                : manual
                    ? "HistoryManualOptimizationFormat"
                    : "HistoryAutomaticOptimizationFormat";
            var reboundRunKind = applicationRule is not null
                ? OptimizationRunKind.ApplicationRule
                : longIdle
                ? OptimizationRunKind.LongIdle
                : scheduled
                    ? OptimizationRunKind.Scheduled
                    : manual
                        ? OptimizationRunKind.Manual
                        : OptimizationRunKind.Automatic;
            var sampledProcesses = _families.SelectMany(family => family.Processes).ToArray();
            var processIndex = 0;
            var successfulApplicationRuleProcesses = new List<ProcessSnapshot>();
            var applicationRuleReleasedBytesByProcess = new Dictionary<string, long>(
                StringComparer.OrdinalIgnoreCase);
            executionStarted = Stopwatch.GetTimestamp();
            hooks.ReportStatus("OptimizationProgressFormat", processIndex, targetProcessCount);
            await YieldForRender();
            foreach (var candidate in plan.Candidates)
            {
                long familyBefore = 0;
                long familyAfter = 0;
                var familyHasReliableMeasurement = false;
                var succeededProcessIds = new List<int>();
                var componentResults = new Dictionary<string, ComponentTrimAccumulator>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var process in candidate.TargetProcesses)
                {
                    processIndex++;
                    var safetyScope = ProcessRelationshipPolicy.BuildSafetyScope(
                        process.ProcessId,
                        sampledProcesses);
                    var result = await TrimProcessAsync(
                        process,
                        safetyScope,
                        enhancedSafety: settings.EnhancedSafety,
                        allowForegroundProcessTrim: settings.AllowForegroundProcessTrim);
                    var activityAssessment = _activity.GetValueOrDefault(candidate.Family.Key);
                    hooks.ReportStatus("OptimizationProgressFormat", processIndex, targetProcessCount);
                    var uiDispatchStarted = Stopwatch.GetTimestamp();
                    await YieldForRender();
                    var uiDispatchDelayMilliseconds = Stopwatch.GetElapsedTime(uiDispatchStarted).TotalMilliseconds;
                    maximumUiDispatchDelayMilliseconds = Math.Max(
                        maximumUiDispatchDelayMilliseconds,
                        uiDispatchDelayMilliseconds);
                    var processMetric = new OptimizationProcessCalibrationMetric(
                        runContext,
                        runId,
                        hooks.CurrentBuildId,
                        DateTimeOffset.UtcNow,
                        string.Empty,
                        processIndex,
                        targetProcessCount,
                        result.Success,
                        result.Skipped,
                        result.SetProcessWorkingSetSucceeded,
                        result.SetProcessWorkingSetErrorCode,
                        result.EmptyWorkingSetSucceeded,
                        result.EmptyWorkingSetErrorCode,
                        candidate.Family.IdleConfidenceScore,
                        activityAssessment?.State.ToString() ?? BackgroundActivityState.Observing.ToString(),
                        Math.Max(0, activityAssessment?.IdleFor.TotalSeconds ?? 0),
                        process.IsForeground,
                        process.HasVisibleWindow,
                        safetyScope.Count,
                        result.WorkingSetBeforeBytes,
                        result.WorkingSetAfterBytes,
                        result.PageFaultCountDelta,
                        result.TotalMilliseconds,
                        result.OpenProcessMilliseconds,
                        result.IdentityCheckMilliseconds,
                        result.RelationshipCheckMilliseconds,
                        result.SetProcessWorkingSetMilliseconds,
                        result.EmptyWorkingSetMilliseconds,
                        result.MeasurementMilliseconds,
                        uiDispatchDelayMilliseconds);
                    var familyKey = candidate.Family.Key;
                    QueueCalibrationWrite(() =>
                        _calibrationMetricsStore.AppendOptimizationProcess(familyKey, processMetric));
                    if (result.Skipped)
                    {
                        skipped++;
                        if (!string.IsNullOrWhiteSpace(result.Error)) skipReasons.Add(result.Error);
                        _diagnosticLog.Info($"Working-set trim skipped for PID {process.ProcessId}: {result.Error}");
                        continue;
                    }

                    if (!result.Success)
                    {
                        failed++;
                        _diagnosticLog.Warning($"Working-set trim failed for PID {process.ProcessId}: {result.Error}");
                        continue;
                    }
                    if (succeeded == 0) BeginApplicationReboundRun(reboundStartedAt, reboundRunKind);
                    succeeded++;
                    if (longIdle)
                    {
                        hooks.RecordLongIdleOptimization(longIdleEpisodeId, succeeded);
                    }
                    if (applicationRule is not null)
                        successfulApplicationRuleProcesses.Add(process);
                    if (process.StartTimeFileTimeUtc is { } startTimeFileTimeUtc)
                    {
                        _lastTrimTimes[process.ProcessId] = DateTimeOffset.Now;
                        _lastTrimProcessStartTimes[process.ProcessId] = startTimeFileTimeUtc;
                    }
                    if (!string.IsNullOrWhiteSpace(result.Warning))
                    {
                        _diagnosticLog.Warning($"Working-set trim warning for PID {process.ProcessId}: {result.Warning}");
                    }
                    if (!result.HasReliableWorkingSetMeasurement)
                    {
                        _diagnosticLog.Warning($"Working-set trim for PID {process.ProcessId} had no reliable before/after measurement.");
                        continue;
                    }
                    familyHasReliableMeasurement = true;
                    if (applicationRule is not null)
                    {
                        applicationRuleReleasedBytesByProcess[
                            ApplicationOptimizationRuleRuntime.ProcessIdentity(process)] =
                            Math.Max(0, result.WorkingSetReductionBytes);
                    }
                    succeededProcessIds.Add(process.ProcessId);
                    familyBefore += Math.Max(0, result.WorkingSetBeforeBytes);
                    familyAfter += Math.Max(0, result.WorkingSetAfterBytes);
                    var componentKey = ApplicationComponentIdentity.ForProcess(
                        candidate.Family.Key,
                        process);
                    if (!componentResults.TryGetValue(componentKey, out var component))
                    {
                        component = new ComponentTrimAccumulator(
                            componentKey,
                            ExecutablePathIdentity.TryNormalize(process.ExecutablePath, out var componentPath)
                                ? componentPath
                                : null);
                        componentResults.Add(componentKey, component);
                    }
                    component.WorkingSetBeforeBytes += Math.Max(0, result.WorkingSetBeforeBytes);
                    component.WorkingSetAfterBytes += Math.Max(0, result.WorkingSetAfterBytes);
                    component.ProcessIds.Add(process.ProcessId);
                    if (process.StartTimeFileTimeUtc is { } componentStartTime)
                        component.ProcessStartTimes.Add(componentStartTime);
                    workingSetReduction += result.WorkingSetReductionBytes;
                }
                if (familyHasReliableMeasurement)
                {
                    var releasedBytes = Math.Max(0, familyBefore - familyAfter);
                    _sustainedReleaseTracker.Begin(
                        candidate.Family, succeededProcessIds, familyAfter, releasedBytes,
                        runContext, DateTimeOffset.Now, workingSetBeforeTrimBytesForPrevious: null);
                    DrainSustainedReleaseOutcomes();
                    _applicationReboundDetailTracker.Track(
                        candidate.Family.Key,
                        candidate.Family.DisplayName,
                        familyAfter,
                        releasedBytes,
                        succeededProcessIds,
                        candidate.Family.Processes.Select(process => process.ProcessId).ToArray(),
                        componentResults.Values
                            .Select(component => component.ExecutablePath)
                            .Where(path => !string.IsNullOrWhiteSpace(path))
                            .Cast<string>()
                            .ToArray());
                    SynchronizeReboundRunHistory(DateTimeOffset.Now);
                    foreach (var component in componentResults.Values)
                    {
                        var isApplicationRuleScoped = applicationRule is not null ||
                                                      followAutomaticRuleProcessIds.TryGetValue(
                                                          candidate.Family.Key,
                                                          out var ruleProcessIds) &&
                                                      component.ProcessIds.Any(ruleProcessIds.Contains);
                        _applicationBackoffTracker.BeginComponent(
                            candidate.Family.Key,
                            component.ComponentKey,
                            component.ExecutablePath,
                            component.WorkingSetBeforeBytes,
                            component.WorkingSetAfterBytes,
                            reboundSettings,
                            DateTimeOffset.Now,
                            learnOutcome: !isApplicationRuleScoped &&
                                          (!manual || scheduled) &&
                                          settings.IntelligentCandidateSelection,
                            wasForegroundBeforeTrim: candidate.TargetProcesses.Any(process =>
                                component.ProcessIds.Contains(process.ProcessId) && process.IsForeground),
                            targetProcessIds: component.ProcessIds,
                            runContext: runContext,
                            baselineFamilyProcessIds: candidate.Family.Processes
                                .Select(process => process.ProcessId)
                                .ToArray(),
                            launchSignature: component.ProcessStartTimes.Count == 0
                                ? null
                                : string.Join(',', component.ProcessStartTimes.OrderBy(value => value)),
                            isApplicationRuleScoped: isApplicationRuleScoped);
                    }
                }
            }
            SaveReboundHistoryIfDue(DateTimeOffset.Now, force: true);
            executionMilliseconds = Stopwatch.GetElapsedTime(executionStarted.Value).TotalMilliseconds;
            executionStarted = null;
            if (applicationRule is not null)
                RecordApplicationRuleExecution(
                    applicationRule,
                    plan,
                    successfulApplicationRuleProcesses,
                    workingSetReduction,
                    reboundStartedAt,
                    applicationRuleReleasedBytesByProcess);
            if (succeeded > 0) _lastSuccessfulOptimizationAt = DateTimeOffset.UtcNow;
            completionStarted = Stopwatch.GetTimestamp();

            if (!OptimizationResultAttributionPolicy.CanAttributeSystemMemoryChange(succeeded))
            {
                _lastOptimizationResult = null;
                _lastResultFallbackKey = "OptimizationNoSuccessfulRequests";
                hooks.ReportResultFallback(_lastResultFallbackKey);
                hooks.ReportMetric("RecentTrim", null);
                hooks.ReportMetric("BoostNetGain", null);
                _recentTrimBytes = null;
                _recentNetGainBytes = null;
                hooks.ReportStatus("OptimizationRunStatusFormat", plan.Candidates.Count, succeeded, skipped, failed);
                if (clean.Ran) ReportSystemClean(hooks, clean);
                _diagnosticLog.Warning(
                    $"Optimization completed without a successful trim request; skipped {skipped}, failed {failed}.");
                // Say why in the history entry, not only in the diagnostic log.
                var skipSummary = hooks.SummarizeSkipReasons(skipReasons);
                if (skipped > 0 && skipSummary is not null)
                    hooks.AddHistoryNested(historyFormatKey, "OptimizationNoSuccessfulRequestsWithReason",
                        new object?[] { skipped, skipSummary });
                else
                    hooks.AddHistoryNested(historyFormatKey, _lastResultFallbackKey, Array.Empty<object?>());
                return;
            }

            var postTrimDelay = PostTrimSamplingDelay(settings.EnhancedSafety);
            if (postTrimDelay > TimeSpan.Zero) await Task.Delay(postTrimDelay);
            if (!_memoryStatus.TryGetSnapshot(out var after))
            {
                hooks.SetRunResult(Protocol.EngineRunResultCode.SnapshotUnavailable);
                hooks.ReportStatus("OptimizationAfterUnavailable");
                _diagnosticLog.Warning("Optimization completed without an after-memory snapshot.");
                return;
            }
            RecordProtocolMemory(after);
            telemetryAfter = after;
            var netAvailable = checked((long)after.AvailablePhysicalBytes - (long)before.AvailablePhysicalBytes);
            _cumulativeTrimBytes = checked(_cumulativeTrimBytes + workingSetReduction);
            _cumulativeNetGainBytes = checked(_cumulativeNetGainBytes + netAvailable);
            hooks.ReportMetric("RecentTrim", workingSetReduction);
            _recentTrimBytes = workingSetReduction;
            hooks.ReportMetric("CumulativeTrim", _cumulativeTrimBytes);
            hooks.ReportMetric("BoostNetGain", netAvailable);
            _recentNetGainBytes = netAvailable;
            hooks.ReportMetric("CumulativeNetGain", _cumulativeNetGainBytes);
            _reboundTracker.Begin(before, after, reboundStartedAt);
            hooks.UpdateApplicationReboundSummary();
            _lastOptimizationResult = new OptimizationResultDisplay(workingSetReduction, netAvailable);
            hooks.ReportResult(_lastOptimizationResult);
            if (clean.Ran)
                hooks.ReportStatus("OptimizationWithSystemCleanFormat", succeeded, DisplayFormat.SignedBytes(netAvailable),
                    DisplayFormat.SignedBytes(clean.AvailableBytes));
            else hooks.ReportStatus("OptimizationRunStatusFormat", plan.Candidates.Count, succeeded, skipped, failed);
            hooks.AddOptimizationResultHistory(historyFormatKey, workingSetReduction, netAvailable);
            if (runSettings.ScheduledOptimizationEnabled) _scheduledOptimizationAnchor = DateTimeOffset.UtcNow;
            hooks.UpdateMetrics(after);
            NotifyCoreSnapshot(Protocol.EngineSnapshotReason.Optimization);
            completionMilliseconds = Stopwatch.GetElapsedTime(completionStarted.Value).TotalMilliseconds;
            completionStarted = null;
        }
        catch
        {
            hooks.SetRunResult(Protocol.EngineRunResultCode.Failed);
            throw;
        }
        finally
        {
            if (executionStarted.HasValue)
                executionMilliseconds = Stopwatch.GetElapsedTime(executionStarted.Value).TotalMilliseconds;
            if (completionStarted.HasValue)
                completionMilliseconds = Stopwatch.GetElapsedTime(completionStarted.Value).TotalMilliseconds;
            try
            {
                if (resourceSampler is not null)
                    resourceSample = await resourceSampler.StopAsync();
            }
            catch (Exception exception)
            {
                _diagnosticLog.Warning("Unable to complete optimization resource sampling.", exception);
            }
            if (recordOptimizationRun)
            {
                var completedAt = DateTimeOffset.UtcNow;
                var beforeMetric = telemetryBefore ?? _currentMemory;
                var runMetric = new OptimizationRunCalibrationMetric(
                    runContext,
                    runId,
                    hooks.CurrentBuildId,
                    runStartedAt,
                    completedAt,
                    snapshotAlreadyRefreshed,
                    candidateCount,
                    targetProcessCount,
                    succeeded,
                    skipped,
                    failed,
                    beforeMetric.LoadPercent,
                    beforeMetric.AvailablePhysicalBytes,
                    telemetryAfter?.LoadPercent,
                    telemetryAfter?.AvailablePhysicalBytes,
                    snapshotMilliseconds,
                    planningMilliseconds,
                    executionMilliseconds,
                    completionMilliseconds,
                    maximumUiDispatchDelayMilliseconds,
                    resourceSample?.AppAverageCpuPercent,
                    resourceSample?.AppPeakCpuPercent,
                    resourceSample?.SystemPageFaultCountDelta,
                    resourceSample?.SystemPageReadCountDelta,
                    resourceSample?.SystemPageReadIoCountDelta);
                QueueCalibrationWrite(() => _calibrationMetricsStore.AppendOptimizationRun(runMetric));
            }
            if (string.Equals(_activeOptimizationRunId, runId, StringComparison.Ordinal))
                _activeOptimizationRunId = null;
            if (startAutomaticSafetyWindow)
                _automaticOptimizationSafetyAnchor = DateTimeOffset.Now;
            if (busyStateEntered) hooks.SetBusy(false);
            hooks.UpdateMonitoringInterval();
            NotifyCoreSnapshot(Protocol.EngineSnapshotReason.OptimizationCompleted);
            hooks.EndRun();
        }
    }

    // Test override is per host; production still calls the same trimmer with the same arguments.
    internal Func<ProcessSnapshot, IReadOnlyCollection<int>, bool, bool, Task<TrimResult>>? TrimProcessOverride { get; set; }

    private Task<TrimResult> TrimProcessAsync(
        ProcessSnapshot process,
        IReadOnlyCollection<int> safetyScope,
        bool enhancedSafety,
        bool allowForegroundProcessTrim) => TrimProcessOverride is { } trim
            ? trim(process, safetyScope, enhancedSafety, allowForegroundProcessTrim)
            : _trimmer.TrimAsync(
                process, safetyScope,
                enhancedSafety: enhancedSafety,
                allowForegroundProcessTrim: allowForegroundProcessTrim);

    private static TimeSpan PostTrimSamplingDelay(bool enabled) =>
        enabled ? TimeSpan.FromMilliseconds(150) : TimeSpan.Zero;

    private void BeginApplicationReboundRun(DateTimeOffset startedAt, OptimizationRunKind kind)
    {
        SynchronizeReboundRunHistory(startedAt);
        if (_activeReboundRunSequence is { } activeSequence)
        {
            var activeIndex = _reboundRunHistory.FindIndex(run => run.Sequence == activeSequence);
            if (activeIndex >= 0)
            {
                var activeRun = _reboundRunHistory[activeIndex];
                if (activeRun.State == ReboundObservationState.Observing)
                {
                    _reboundRunHistory[activeIndex] = activeRun with
                    {
                        FinishedAt = startedAt,
                        State = ReboundObservationState.Replaced
                    };
                }
            }
        }

        _activeReboundRunSequence = null;
        _pendingReboundRunKind = kind;
        _applicationReboundDetailTracker.BeginRun(startedAt);
    }

    private OptimizationPlan CreateApplicationRulePlan(
        ApplicationOptimizationRule rule,
        OptimizationSettings settings,
        DateTimeOffset now)
    {
        var matches = ApplicationOptimizationRulePolicy.ResolveMatches(rule, _families);
        _pendingApplicationRuleDecisions = _applicationRuleRuntime
            .GetTargetDecisions(rule, _families, ApplicationRuleStartedAt(), now);
        var delayDueTargets = _pendingApplicationRuleDecisions
            .Where(decision => decision.DelayDue)
            .Select(decision => decision.TargetIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var workingSetDueTargets = _pendingApplicationRuleDecisions
            .Where(decision => decision.WorkingSetDueProcesses.Count > 0)
            .Select(decision => decision.TargetIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var delayDue = delayDueTargets.Count > 0;
        var learningFilters = CurrentLearningFilters(now);
        var coolingComponents = learningFilters.BlockedComponents
            .Concat(learningFilters.PendingComponents)
            .Concat(learningFilters.StableComponents)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = ApplicationOptimizationRulePolicy.CreateCandidates(
                rule,
                _families,
                settings,
                CurrentProtectionRules(),
                _applicationRuleRuntime,
                now,
                delayDue,
                coolingComponentKeys: coolingComponents,
                delayDueTargetIdentities: delayDueTargets,
                workingSetDueTargetIdentities: workingSetDueTargets)
            .OrderByDescending(candidate => candidate.PotentialReleaseBytes)
            .ThenBy(candidate => candidate.Family.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var selected = candidates;
        var evaluations = matches
            .GroupBy(match => match.Family.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var candidate = selected.FirstOrDefault(item =>
                    string.Equals(item.Family.Key, group.Key, StringComparison.OrdinalIgnoreCase));
                var targetCount = candidate?.TargetProcesses.Count ?? 0;
                var exclusionExplanation = targetCount > 0
                    ? null
                    : ExplainApplicationRuleExclusionReasons(
                        rule,
                        group.ToArray(),
                        _pendingApplicationRuleDecisions,
                        settings,
                        CurrentProtectionRules(),
                        _applicationRuleRuntime,
                        now);
                return new CandidateEvaluation(
                    group.Key,
                    group.First().Family.DisplayName,
                    targetCount > 0,
                    group.First().Family.Processes.Count,
                    targetCount,
                    targetCount > 0
                        ? Array.Empty<CandidateExclusionReason>()
                        : exclusionExplanation!.Reasons)
                {
                    LegacyIdleScore = group.First().Family.IdleScore,
                    IdleConfidenceScore = group.First().Family.IdleConfidenceScore,
                    TargetWorkingSetBytes = candidate?.PotentialReleaseBytes ?? 0,
                    TotalWorkingSetBytes = group.First().Family.WorkingSetBytes,
                    TargetProcessIds = candidate?.TargetProcesses.Select(process => process.ProcessId).ToArray() ??
                                       Array.Empty<int>(),
                    ProcessExclusionReasons = exclusionExplanation?.ProcessReasons ??
                        new Dictionary<string, IReadOnlyList<CandidateExclusionReason>>(
                            StringComparer.OrdinalIgnoreCase)
                };
            })
            .ToArray();
        return new OptimizationPlan(
            selected.Length > 0,
            selected.Length > 0 ? "ApplicationRulePlanCandidatesFormat" : "ApplicationRulePlanNoCandidates",
            selected,
            selected.Length > 0
                ? OptimizationPlanOutcome.CandidatesFound
                : OptimizationPlanOutcome.NoCandidates)
        {
            CandidateEvaluations = evaluations
        };
    }

    private void RecordApplicationRuleExecution(
        ApplicationOptimizationRule rule,
        OptimizationPlan plan,
        IReadOnlyCollection<ProcessSnapshot> successfulProcesses,
        long workingSetReduction,
        DateTimeOffset runStartedAt,
        IReadOnlyDictionary<string, long> releasedBytesByProcessIdentity)
    {
        if (successfulProcesses.Count == 0)
        {
            RecordApplicationRuleSkip(rule, "ApplicationRuleSkipNoSuccessfulTrim");
            return;
        }
        var completedAt = DateTimeOffset.UtcNow;
        _applicationRuleRuntime.RecordSuccessfulExecution(
            rule,
            _pendingApplicationRuleDecisions,
            successfulProcesses,
            runStartedAt,
            completedAt,
            workingSetReduction,
            releasedBytesByProcessIdentity: releasedBytesByProcessIdentity);
        var successfulIdentities = successfulProcesses
            .Select(ApplicationOptimizationRuleRuntime.ProcessIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var staleKey in _applicationRuleOutcomeAttributions.Keys
                     .Where(key => runStartedAt - key.StartedAt > TimeSpan.FromMinutes(10))
                     .ToArray())
            _applicationRuleOutcomeAttributions.Remove(staleKey);
        foreach (var decision in _pendingApplicationRuleDecisions)
        {
            foreach (var match in decision.Matches)
            {
                foreach (var process in match.Processes.Where(process =>
                             successfulIdentities.Contains(ApplicationOptimizationRuleRuntime.ProcessIdentity(process))))
                {
                    var key = new ApplicationRuleOutcomeAttributionKey(
                        runStartedAt,
                        ApplicationComponentIdentity.ForProcess(match.Family.Key, process));
                    if (!_applicationRuleOutcomeAttributions.TryGetValue(key, out var targets))
                    {
                        targets = new HashSet<ApplicationRuleTargetReference>();
                        _applicationRuleOutcomeAttributions[key] = targets;
                    }
                    targets.Add(new ApplicationRuleTargetReference(rule.Id, decision.TargetIdentity));
                }
            }
        }
        var state = _applicationRuleStates.GetValueOrDefault(rule.Id) ??
                    new ApplicationOptimizationRuleExecutionState();
        state.ExecutionsCompleted += _pendingApplicationRuleDecisions.Count(decision =>
            decision.IsDue && decision.Matches.SelectMany(match => match.Processes)
                .Any(process => successfulIdentities.Contains(
                    $"{process.ProcessId}|{process.StartTimeFileTimeUtc}")) &&
            decision.DelayDue);
        state.LastExecutionAt = completedAt;
        state.LastExecutionStartedAt = runStartedAt;
        state.LastReleasedBytes = Math.Max(0, workingSetReduction);
        state.LastRetainedBytes = null;
        state.LastSkippedReason = null;
        state.LastSkippedReasonCode = null;
        state.LastSkippedReasonArguments = null;
        _applicationRuleStates[rule.Id] = state;
    }

    private void RecordApplicationRuleSkip(
        ApplicationOptimizationRule rule,
        string reason)
    {
        var state = _applicationRuleStates.GetValueOrDefault(rule.Id) ??
                    new ApplicationOptimizationRuleExecutionState();
        state.LastSkippedReason = null;
        state.LastSkippedReasonCode = string.IsNullOrWhiteSpace(reason)
            ? "ApplicationRuleSkipNoCandidates"
            : reason;
        state.LastSkippedReasonArguments = Array.Empty<string>();
        foreach (var decision in _pendingApplicationRuleDecisions)
        {
            var targetState = _applicationRuleRuntime.GetTargetState(rule, decision.Target);
            targetState.LastSkippedReasonCode = state.LastSkippedReasonCode;
            targetState.LastSkippedReasonArguments = state.LastSkippedReasonArguments;
        }
        _applicationRuleStates[rule.Id] = state;
    }

    private string FormatApplicationRuleSkipReason(OptimizationPlan plan)
    {
        var reasons = plan.CandidateEvaluations
            .SelectMany(evaluation => evaluation.ExclusionReasons)
            .ToHashSet();
        if (reasons.Contains(CandidateExclusionReason.ApplicationRuleInvalidProcessIdentity))
            return "ApplicationRuleSkipInvalidIdentity";
        if (reasons.Contains(CandidateExclusionReason.ApplicationRuleSystemProcess) ||
            reasons.Contains(CandidateExclusionReason.MuseRamProcess))
            return "ApplicationRuleSkipSystem";
        if (reasons.Contains(CandidateExclusionReason.Protected))
            return "ApplicationRuleSkipProtected";
        if (reasons.Contains(CandidateExclusionReason.UnreliableActivitySample) ||
            reasons.Contains(CandidateExclusionReason.IdleConfirmationPending))
            return "ApplicationRuleSkipSampling";
        if (reasons.Contains(CandidateExclusionReason.CurrentCpuActivity) ||
            reasons.Contains(CandidateExclusionReason.CurrentIoActivity) ||
            reasons.Contains(CandidateExclusionReason.ActiveProcessRelationship))
            return "ApplicationRuleSkipActivity";
        if (reasons.Contains(CandidateExclusionReason.ApplicationRuleForegroundBlocked))
            return "ApplicationRuleSkipForeground";
        if (reasons.Contains(CandidateExclusionReason.ApplicationRuleWorkingSetCooldown))
            return "ApplicationRuleSkipCooldown";
        if (reasons.Contains(CandidateExclusionReason.ApplicationRuleWorkingSetObservationPending))
            return "ApplicationRuleSkipWorkingSet";
        if (reasons.Contains(CandidateExclusionReason.ApplicationRuleDelayNotDue))
            return "ApplicationRuleSkipDelay";
        if (reasons.Contains(CandidateExclusionReason.ApplicationRuleZeroWorkingSet))
            return "ApplicationRuleSkipZeroWorkingSet";
        if (reasons.Contains(CandidateExclusionReason.BelowProcessWorkingSet))
            return "ApplicationRuleSkipProcessWorkingSet";
        if (reasons.Contains(CandidateExclusionReason.BelowFamilyWorkingSet))
            return "ApplicationRuleSkipNoCandidates";
        return "ApplicationRuleSkipSafety";
    }

    private static ApplicationRuleExclusionExplanation ExplainApplicationRuleExclusionReasons(
        ApplicationOptimizationRule rule,
        IReadOnlyList<ApplicationOptimizationRuleTargetMatch> matches,
        IReadOnlyList<ApplicationOptimizationRuleTargetDecision> decisions,
        OptimizationSettings settings,
        ProtectionRules protection,
        ApplicationOptimizationRuleRuntime runtime,
        DateTimeOffset now)
    {
        var reasons = new HashSet<CandidateExclusionReason>();
        var processes = matches.SelectMany(match => match.Processes).ToArray();
        if (processes.Length == 0)
        {
            return new ApplicationRuleExclusionExplanation(
                new[] { CandidateExclusionReason.ApplicationRuleInvalidProcessIdentity },
                new Dictionary<string, IReadOnlyList<CandidateExclusionReason>>(StringComparer.OrdinalIgnoreCase));
        }
        var allProcesses = matches
            .SelectMany(match => match.Family.Processes)
            .Concat(processes)
            .GroupBy(process => $"{process.ProcessId}|{process.StartTimeFileTimeUtc}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var context = protection.CreateContext(allProcesses);
        var activeProcessIds = allProcesses
            .Where(process => process.IsForeground ||
                              process.CpuPercent >= settings.ActiveCpuThresholdPercent ||
                              process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond)
            .Select(process => process.ProcessId)
            .ToHashSet();
        var processReasonsByIdentity = new Dictionary<string, IReadOnlyList<CandidateExclusionReason>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var match in matches)
        {
            var targetIdentity = ApplicationOptimizationRulePolicy.TargetIdentity(match.Target);
            var decision = decisions.FirstOrDefault(candidate =>
                string.Equals(candidate.TargetIdentity, targetIdentity, StringComparison.OrdinalIgnoreCase));
            var unprotected = match.Target.BypassProtectionConfirmed == true
                ? match.Processes
                : protection.FilterUnprotectedProcesses(
                    new ProcessFamilySnapshot(
                        match.Family.Key,
                        match.Family.DisplayName,
                        match.Family.ExecutableDirectory,
                        match.Processes),
                    context)?.Processes ?? Array.Empty<ProcessSnapshot>();
            var unprotectedIdentities = unprotected
                .Select(process => $"{process.ProcessId}|{process.StartTimeFileTimeUtc}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var processableBytes = 0L;
            foreach (var process in match.Processes)
            {
                var processIdentity = $"{process.ProcessId}|{process.StartTimeFileTimeUtc}";
                var processReasons = new HashSet<CandidateExclusionReason>();
                void AddReason(CandidateExclusionReason reason)
                {
                    reasons.Add(reason);
                    processReasons.Add(reason);
                }
                var blocked = false;
                if (process.StartTimeFileTimeUtc is not > 0)
                {
                    AddReason(CandidateExclusionReason.ApplicationRuleInvalidProcessIdentity);
                    blocked = true;
                }
                if (process.WorkingSetBytes <= 0)
                {
                    AddReason(CandidateExclusionReason.ApplicationRuleZeroWorkingSet);
                    blocked = true;
                }
                if (process.ProcessId == Environment.ProcessId)
                {
                    AddReason(CandidateExclusionReason.MuseRamProcess);
                    blocked = true;
                }
                if (SystemProcessPolicy.IsAlwaysExcluded(process.Name, process.ExecutablePath))
                {
                    AddReason(CandidateExclusionReason.ApplicationRuleSystemProcess);
                    blocked = true;
                }
                if (!process.HasReliableActivitySample)
                {
                    AddReason(CandidateExclusionReason.UnreliableActivitySample);
                    blocked = true;
                }
                if (process.CpuPercent >= settings.ActiveCpuThresholdPercent)
                {
                    AddReason(CandidateExclusionReason.CurrentCpuActivity);
                    blocked = true;
                }
                if (process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond)
                {
                    AddReason(CandidateExclusionReason.CurrentIoActivity);
                    blocked = true;
                }
                if (settings.EnhancedSafety && process.IsForeground)
                {
                    AddReason(CandidateExclusionReason.ApplicationRuleForegroundBlocked);
                    blocked = true;
                }
                var relatedActive = process.ParentProcessId is int parentId &&
                                    activeProcessIds.Contains(parentId) &&
                                    parentId != process.ProcessId;
                relatedActive |= allProcesses.Any(other =>
                    other.ParentProcessId == process.ProcessId &&
                    other.ProcessId != process.ProcessId &&
                    activeProcessIds.Contains(other.ProcessId));
                if (relatedActive)
                {
                    AddReason(CandidateExclusionReason.ActiveProcessRelationship);
                    blocked = true;
                }
                if (!unprotectedIdentities.Contains(processIdentity))
                {
                    AddReason(CandidateExclusionReason.Protected);
                    blocked = true;
                }

                var delayDue = decision?.DelayDue == true;
                if (!delayDue)
                {
                    if (rule.WorkingSetTriggerEnabled)
                    {
                        if (runtime.IsWorkingSetCooling(rule, match.Target, process, now, rule.CooldownMinutes))
                        {
                            AddReason(CandidateExclusionReason.ApplicationRuleWorkingSetCooldown);
                            blocked = true;
                        }
                        else if (!runtime.IsWorkingSetReady(rule, match.Target, process))
                        {
                            AddReason(CandidateExclusionReason.ApplicationRuleWorkingSetObservationPending);
                            blocked = true;
                        }
                    }
                    else
                    {
                        AddReason(CandidateExclusionReason.ApplicationRuleDelayNotDue);
                        blocked = true;
                    }
                }

                if (!blocked) processableBytes += Math.Max(0, process.WorkingSetBytes);
                if (processReasons.Count > 0)
                    processReasonsByIdentity[processIdentity] = processReasons.OrderBy(reason => reason).ToArray();
            }

        }
        var aggregateReasons = reasons.Count == 0
            ? new[] { CandidateExclusionReason.ApplicationRuleDelayNotDue }
            : reasons.OrderBy(reason => reason).ToArray();
        return new ApplicationRuleExclusionExplanation(aggregateReasons, processReasonsByIdentity);
    }

    internal ProcessFamilySnapshot[] ResolveProtectedTargetFamilies(ProtectedOptimizationTarget target)
    {
        var executablePaths = target.ExecutablePaths
            .Select(NormalizeExecutablePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _families.Where(family =>
            string.Equals(family.Key, target.FamilyKey, StringComparison.OrdinalIgnoreCase) ||
            family.Processes.Any(process =>
                !string.IsNullOrWhiteSpace(process.ExecutablePath) &&
                executablePaths.Contains(NormalizeExecutablePath(process.ExecutablePath))))
            .ToArray();
    }

    private void RecordCandidateCalibration(
        IEngineRunHooks hooks,
        OptimizationPlan plan,
        OptimizationSettings settings,
        OptimizationRunContext runContext,
        MemorySnapshot memory)
    {
        if (!_settings.DiagnosticDataCollectionEnabled) return;
        var recordedAt = DateTimeOffset.UtcNow;
        var reasonCounts = plan.CandidateEvaluations
            .SelectMany(evaluation => evaluation.ExclusionReasons.Distinct())
            .GroupBy(reason => reason)
            .OrderBy(group => group.Key)
            .Select(group => $"{group.Key}:{group.Count()}");
        var signature = string.Join(
            '|',
            runContext.ProfileKey,
            plan.Outcome,
            CandidatePlanCalibrationPolicy.EffectiveTriggerAvailableBytes(memory, settings),
            settings.MaxApplications,
            settings.MinimumFamilyWorkingSetBytes,
            settings.MinimumProcessWorkingSetBytes,
            settings.MinimumIdleScore,
            settings.ActiveCpuThresholdPercent,
            settings.ActiveIoThresholdBytesPerSecond,
            plan.CandidateEvaluations.Count,
            plan.CandidateEvaluations.Count(evaluation => evaluation.IsEligible),
            string.Join(',', reasonCounts));
        var minimumInterval = plan.Outcome == OptimizationPlanOutcome.LowMemoryPressure
            ? TimeSpan.FromMinutes(5)
            : TimeSpan.FromSeconds(30);
        var throttleRepeatedPlan = runContext.Trigger is
            OptimizationTriggerKind.Automatic or OptimizationTriggerKind.LongIdle;
        // Shadow planning and metric construction are read-only. The persisted signature and
        // timestamp stay unchanged on precisely the same repeated-plan throttle as before.
        if (throttleRepeatedPlan &&
            _lastCandidateCalibrations.TryGetValue(runContext.Trigger, out var previous) &&
            string.Equals(signature, previous.Signature, StringComparison.Ordinal) &&
            recordedAt - previous.RecordedAt < minimumInterval)
        {
            return;
        }

        var protection = CurrentProtectionRules();
        var learningFilters = CurrentLearningFilters(recordedAt);
        OptimizationPlan CreateReadOnlyPlan(OptimizationSettings shadowSettings)
        {
            var planningSettings = runContext.Trigger == OptimizationTriggerKind.LongIdle
                ? shadowSettings with { MaxApplications = 0 }
                : shadowSettings;
            var readOnlyPlan = _planner.CreatePlan(
                memory,
                _families,
                planningSettings,
                protection,
                _lastTrimTimes,
                recordedAt,
                manual: runContext.Trigger == OptimizationTriggerKind.Manual,
                _activity,
                automaticBackoffFamilies: null,
                outcomeMultipliers: _applicationBackoffTracker.OutcomeMultipliers,
                intelligentPreview: true,
                learningConfidences: _applicationBackoffTracker.LearningConfidences,
                candidateIdleReadiness: _candidateIdleReadiness,
                enforceUnattendedSafety: runContext.Trigger is
                    OptimizationTriggerKind.Scheduled or OptimizationTriggerKind.LongIdle,
                pendingReboundObservationFamilies: null,
                lastTrimProcessStartTimes: _lastTrimProcessStartTimes,
                automaticBackoffComponents: learningFilters.BlockedComponents,
                pendingReboundObservationComponents: learningFilters.PendingComponents,
                stableSuppressedComponents: learningFilters.StableComponents,
            cappedComponents: _memoryCaps.CappedComponentKeys,
            releasePacingFamilies: _releasePacingPolicy.BlockedFamilyKeys(recordedAt, _sustainedReleaseTracker),
            enforceWindowlessQuietPeriod: true,
            workingTaskProcessIds: _taskActivityTracker.WorkingTaskProcessIds(_families, recordedAt),
            frozenComponents: _freezes.FrozenComponentKeys);
            if (runContext.Trigger != OptimizationTriggerKind.LongIdle) return readOnlyPlan;
            var minimumIdle = TimeSpan.FromMinutes(
                LongIdleOptimizationPolicy.NormalizeMinutes(_settings.LongIdleOptimizationMinutes));
            return CandidatePlanCalibrationPolicy.ApplyLongIdleFilter(
                readOnlyPlan,
                _activity,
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
            _families,
            _families.Count,
            _activity,
            profileParameterShadows: profileParameterOptions);
        _lastCandidateCalibrations[runContext.Trigger] = (recordedAt, signature);
        metric = CandidatePlanCalibrationPolicy.AttachActivityThresholdShadows(
            metric,
            runContext.Trigger == OptimizationTriggerKind.ApplicationRule
                ? Array.Empty<ActivityThresholdShadowMetric>()
                : CreateActivityThresholdShadowMetrics(plan, settings, CreateReadOnlyPlan));
        QueueCalibrationWrite(() => _calibrationMetricsStore.AppendCandidatePlan(metric));
    }

    private IReadOnlyList<ActivityThresholdShadowMetric> CreateActivityThresholdShadowMetrics(
        OptimizationPlan formalPlan,
        OptimizationSettings settings,
        Func<OptimizationSettings, OptimizationPlan> createReadOnlyPlan)
    {
        if (!_settings.DiagnosticDataCollectionEnabled || _activityThresholdShadowStates.Count == 0)
            return Array.Empty<ActivityThresholdShadowMetric>();

        var baselineState = _activityThresholdShadowStates.Single(state => state.Experiment.IsBaseline);
        var recomputedBaselinePlan = createReadOnlyPlan(settings with
        {
            ActiveCpuThresholdPercent = baselineState.Experiment.CpuThresholdPercent,
            ActiveIoThresholdBytesPerSecond = baselineState.Experiment.IoThresholdBytesPerSecond
        });
        var familyByKey = _families.ToDictionary(family => family.Key, StringComparer.OrdinalIgnoreCase);

        return _activityThresholdShadowStates.Select(state =>
        {
            var shadowSettings = settings with
            {
                ActiveCpuThresholdPercent = state.Experiment.CpuThresholdPercent,
                ActiveIoThresholdBytesPerSecond = state.Experiment.IoThresholdBytesPerSecond
            };
            var comparisonPlan = state.Experiment.IsBaseline ? formalPlan : recomputedBaselinePlan;
            var comparisonKeys = comparisonPlan.Candidates
                .Select(candidate => candidate.Family.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var comparisonEvaluations = comparisonPlan.CandidateEvaluations
                .ToDictionary(evaluation => evaluation.FamilyKey, StringComparer.OrdinalIgnoreCase);
            var shadowPlan = state.Experiment.IsBaseline
                ? recomputedBaselinePlan
                : createReadOnlyPlan(shadowSettings);
            var shadowKeys = shadowPlan.Candidates
                .Select(candidate => candidate.Family.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var addedKeys = shadowKeys.Except(comparisonKeys, StringComparer.OrdinalIgnoreCase).ToArray();
            var removedKeys = comparisonKeys.Except(shadowKeys, StringComparer.OrdinalIgnoreCase).ToArray();
            var shadowEvaluations = shadowPlan.CandidateEvaluations
                .ToDictionary(evaluation => evaluation.FamilyKey, StringComparer.OrdinalIgnoreCase);
            var differences = addedKeys
                .Concat(removedKeys)
                .Select(key => CreateActivityThresholdDifference(
                    key,
                    familyByKey,
                    comparisonEvaluations,
                    shadowEvaluations))
                .Where(difference => difference is not null)
                .Select(difference => difference!)
                .ToArray();
            return new ActivityThresholdShadowMetric(
                state.Experiment.Key,
                state.Experiment.CpuThresholdPercent,
                state.Experiment.IoThresholdBytesPerSecond,
                shadowPlan.CandidateEvaluations.Count(evaluation => evaluation.IsEligible),
                shadowPlan.Candidates.Count,
                shadowPlan.Candidates.Sum(candidate => candidate.TargetProcesses.Count),
                shadowPlan.Candidates.Sum(candidate => candidate.PotentialReleaseBytes),
                addedKeys.Length,
                removedKeys.Length,
                shadowPlan.CandidateEvaluations.Count(evaluation =>
                    evaluation.ExclusionReasons.Contains(CandidateExclusionReason.CurrentCpuActivity)),
                shadowPlan.CandidateEvaluations.Count(evaluation =>
                    evaluation.ExclusionReasons.Contains(CandidateExclusionReason.CurrentIoActivity)))
            {
                ComparisonKind = state.Experiment.IsBaseline ? "formal-plan-drift" : "recomputed-baseline",
                ParameterName = state.Experiment.ParameterName,
                BaselineValue = state.Experiment.BaselineValue,
                ShadowValue = state.Experiment.ShadowValue,
                IsBaseline = state.Experiment.IsBaseline,
                AddedFamilyIds = addedKeys
                    .Select(CalibrationFamilyIdentity.Create)
                    .OrderBy(value => value, StringComparer.Ordinal)
                    .ToArray(),
                RemovedFamilyIds = removedKeys
                    .Select(CalibrationFamilyIdentity.Create)
                    .OrderBy(value => value, StringComparer.Ordinal)
                    .ToArray(),
                Differences = differences
            };
        }).ToArray();
    }

    private static ActivityThresholdCandidateDifferenceMetric? CreateActivityThresholdDifference(
        string familyKey,
        IReadOnlyDictionary<string, ProcessFamilySnapshot> familyByKey,
        IReadOnlyDictionary<string, CandidateEvaluation> baselineEvaluations,
        IReadOnlyDictionary<string, CandidateEvaluation> shadowEvaluations)
    {
        if (!familyByKey.TryGetValue(familyKey, out var family)) return null;
        var baseline = baselineEvaluations.GetValueOrDefault(familyKey);
        var shadow = shadowEvaluations.GetValueOrDefault(familyKey);
        var targetProcessIds = shadow?.TargetProcessIds.ToHashSet() ?? new HashSet<int>();
        var reliableTargetCount = family.Processes.Count(process =>
            targetProcessIds.Contains(process.ProcessId) && process.HasReliableActivitySample);
        return new ActivityThresholdCandidateDifferenceMetric(
            CalibrationFamilyIdentity.Create(familyKey),
            shadow?.IsEligible == true,
            baseline?.LegacyIdleScore ?? family.IdleScore,
            shadow?.LegacyIdleScore ?? family.IdleScore,
            shadow?.TargetWorkingSetBytes ?? 0,
            shadow?.TotalWorkingSetBytes ?? family.WorkingSetBytes,
            reliableTargetCount,
            (shadow?.ExclusionReasons ?? Array.Empty<CandidateExclusionReason>())
                .Distinct()
                .OrderBy(reason => reason)
                .Select(reason => reason.ToString())
                .ToArray());
    }

    private void RecordLargeMemoryOpportunityIfDue(
        IEngineRunHooks hooks,
        OptimizationPlan plan,
        OptimizationSettings settings,
        OptimizationRunContext runContext,
        MemorySnapshot memory,
        DateTimeOffset now)
    {
        if (!_settings.DiagnosticDataCollectionEnabled) return;
        if (!LargeMemoryOpportunityPolicy.ShouldObserve(
                memory,
                plan.Outcome,
                _lastLargeMemoryOpportunityAt,
                now))
        {
            return;
        }

        var shadowSettings = settings with
        {
            IgnoreMemoryPressureThreshold = true,
            MaxApplications = 0
        };
        var learningFilters = CurrentLearningFilters(now);
        var shadowPlan = _planner.CreatePlan(
            memory,
            _families,
            shadowSettings,
            CurrentProtectionRules(),
            _lastTrimTimes,
            now,
            manual: false,
            _activity,
            automaticBackoffFamilies: null,
            outcomeMultipliers: _applicationBackoffTracker.OutcomeMultipliers,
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
            frozenComponents: _freezes.FrozenComponentKeys);
        var metric = LargeMemoryOpportunityPolicy.CreateMetric(
            runContext,
            DateTimeOffset.UtcNow,
            memory,
            shadowPlan);
        _lastLargeMemoryOpportunityAt = now;
        QueueCalibrationWrite(() => _calibrationMetricsStore.AppendLargeMemoryOpportunity(metric));
    }

    private sealed record ApplicationRuleExclusionExplanation(
        IReadOnlyList<CandidateExclusionReason> Reasons,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateExclusionReason>> ProcessReasons);

    internal static string NormalizeExecutablePath(string path)
    {
        try { return System.IO.Path.GetFullPath(path.Trim()).TrimEnd(System.IO.Path.DirectorySeparatorChar); }
        catch { return path.Trim(); }
    }

    internal sealed class ComponentTrimAccumulator
    {
        public ComponentTrimAccumulator(string componentKey, string? executablePath)
        {
            ComponentKey = componentKey;
            ExecutablePath = executablePath;
        }

        public string ComponentKey { get; }
        public string? ExecutablePath { get; }
        public long WorkingSetBeforeBytes { get; set; }
        public long WorkingSetAfterBytes { get; set; }
        public List<int> ProcessIds { get; } = new();
        public List<long> ProcessStartTimes { get; } = new();
    }
}
