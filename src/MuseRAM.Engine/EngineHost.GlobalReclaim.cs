using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal async Task RunGlobalReclaimAsync(bool automatic, IEngineRunHooks hooks)
    {
        if (hooks.IsBusy) { hooks.SetRunResult(Protocol.EngineRunResultCode.Busy); return; }
        hooks.BeginRun(Guid.NewGuid().ToString("N"));
        hooks.SetBusy(true);
        try
        {
            if (!await hooks.RefreshSnapshotAsync())
            {
                hooks.SetRunResult(Protocol.EngineRunResultCode.SnapshotUnavailable);
                return;
            }
            var memoryBefore = _currentMemory;
            var cleanTrigger = automatic ? SystemCleanTrigger.ScheduledGlobalReclaim : SystemCleanTrigger.ManualGlobalReclaim;

            var protection = CurrentProtectionRules();
            var protectionContext = protection.CreateContext(_families.SelectMany(family => family.Processes));
            var targetFamilies = _families
                .Select(family => protection.FilterUnprotectedProcesses(family, protectionContext))
                .Where(family => family is not null)
                .Select(family => family! with
                {
                    Processes = family!.Processes
                        .Where(process => process.ProcessId != Environment.ProcessId &&
                                          !SystemProcessPolicy.IsAlwaysExcluded(process.Name, process.ExecutablePath))
                        .ToArray()
                })
                .Where(family => family.Processes.Count > 0)
                .ToArray();
            var totalTargets = targetFamilies.Sum(family => family.Processes.Count);
            if (totalTargets == 0)
            {
                if ((await RunSystemCleanAsync(cleanTrigger, hooks)) is { Ran: true } cleanOnly)
                {
                    ReportSystemClean(hooks, cleanOnly, 0, 0, 0);
                    return;
                }
                hooks.SetRunResult(Protocol.EngineRunResultCode.NoTargets);
                if (automatic) _diagnosticLog.Info("Automatic global reclaim skipped: no targets.");
                else hooks.ShowGlobalReclaimNoTargets();
                return;
            }

            var sampledProcesses = _families.SelectMany(family => family.Processes).ToArray();
            var index = 0;
            var succeeded = 0;
            var skipped = 0;
            var failed = 0;
            long workingSetReduction = 0;
            var startedAt = DateTimeOffset.Now;
            var reboundSettings = _settings.ResolveReboundSettings();
            if (_activeGlobalReclaimRunSequence is { } previousSequence)
            {
                var previousIndex = _reboundRunHistory.FindIndex(run => run.Sequence == previousSequence);
                if (previousIndex >= 0 && _reboundRunHistory[previousIndex].State == ReboundObservationState.Observing)
                {
                    _reboundRunHistory[previousIndex] = _reboundRunHistory[previousIndex] with
                    {
                        FinishedAt = startedAt,
                        State = ReboundObservationState.Replaced
                    };
                }
            }
            _globalReclaimDetailTracker.BeginRun(startedAt);
            _activeGlobalReclaimRunSequence = null;

            foreach (var family in targetFamilies)
            {
                long before = 0;
                long after = 0;
                var trackedProcessIds = new List<int>();
                var componentResults = new Dictionary<string, ComponentTrimAccumulator>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var process in family.Processes)
                {
                    index++;
                    hooks.ReportStatus("GlobalReclaimProgressFormat", index, totalTargets);
                    var scope = ProcessRelationshipPolicy.BuildSafetyScope(process.ProcessId, sampledProcesses);
                    var result = await TrimProcessAsync(
                        process,
                        scope,
                        enhancedSafety: false,
                        allowForegroundProcessTrim: false);
                    await YieldForRender();
                    if (result.Skipped)
                    {
                        skipped++;
                        continue;
                    }
                    if (!result.Success)
                    {
                        failed++;
                        continue;
                    }

                    succeeded++;
                    if (!result.HasReliableWorkingSetMeasurement) continue;
                    trackedProcessIds.Add(process.ProcessId);
                    before += Math.Max(0, result.WorkingSetBeforeBytes);
                    after += Math.Max(0, result.WorkingSetAfterBytes);
                    workingSetReduction += Math.Max(0, result.WorkingSetReductionBytes);
                    var componentKey = ApplicationComponentIdentity.ForProcess(family.Key, process);
                    if (!componentResults.TryGetValue(componentKey, out var component))
                    {
                        component = new ComponentTrimAccumulator(
                            componentKey,
                            ExecutablePathIdentity.TryNormalize(process.ExecutablePath, out var executablePath)
                                ? executablePath
                                : null);
                        componentResults.Add(componentKey, component);
                    }
                    component.WorkingSetBeforeBytes += Math.Max(0, result.WorkingSetBeforeBytes);
                    component.WorkingSetAfterBytes += Math.Max(0, result.WorkingSetAfterBytes);
                    component.ProcessIds.Add(process.ProcessId);
                    if (process.StartTimeFileTimeUtc is { } startTime)
                        component.ProcessStartTimes.Add(startTime);
                }

                if (trackedProcessIds.Count == 0) continue;
                _sustainedReleaseTracker.Begin(
                    family, trackedProcessIds, after, before - after,
                    null, DateTimeOffset.Now, workingSetBeforeTrimBytesForPrevious: null);
                DrainSustainedReleaseOutcomes();
                _globalReclaimDetailTracker.Track(
                    family.Key,
                    family.DisplayName,
                    after,
                    Math.Max(0, before - after),
                    trackedProcessIds,
                    family.Processes.Select(process => process.ProcessId).ToArray(),
                    family.Processes.Select(process => process.ExecutablePath)
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Cast<string>()
                        .ToArray());
                foreach (var component in componentResults.Values)
                {
                    _applicationBackoffTracker.BeginComponent(
                        family.Key,
                        component.ComponentKey,
                        component.ExecutablePath,
                        component.WorkingSetBeforeBytes,
                        component.WorkingSetAfterBytes,
                        reboundSettings,
                        startedAt,
                        learnOutcome: true,
                        targetProcessIds: component.ProcessIds,
                        baselineFamilyProcessIds: family.Processes.Select(process => process.ProcessId).ToArray(),
                        launchSignature: component.ProcessStartTimes.Count == 0
                            ? null
                            : string.Join(',', component.ProcessStartTimes.OrderBy(value => value)),
                        recoveryOrigin: NaturalStableObservationOrigin.GlobalReclaim);
                }
            }

            SynchronizeGlobalReclaimRunHistory(DateTimeOffset.Now);
            SaveReboundHistoryIfDue(DateTimeOffset.Now, force: true);
            if (workingSetReduction > 0)
            {
                _cumulativeTrimBytes = checked(_cumulativeTrimBytes + workingSetReduction);
                hooks.ReportMetric("RecentTrim", workingSetReduction);
                _recentTrimBytes = workingSetReduction;
                hooks.ReportMetric("CumulativeTrim", _cumulativeTrimBytes);
                if (_memoryStatus.TryGetSnapshot(out var memoryAfter))
                {
                    RecordProtocolMemory(memoryAfter);
                    var netAvailable = checked((long)memoryAfter.AvailablePhysicalBytes -
                                               (long)memoryBefore.AvailablePhysicalBytes);
                    _cumulativeNetGainBytes = checked(_cumulativeNetGainBytes + netAvailable);
                    hooks.ReportMetric("BoostNetGain", netAvailable);
                    _recentNetGainBytes = netAvailable;
                    hooks.ReportMetric("CumulativeNetGain", _cumulativeNetGainBytes);
                    hooks.UpdateMetrics(memoryAfter);
                    NotifyCoreSnapshot(Protocol.EngineSnapshotReason.Optimization);
                }
                else
                {
                    hooks.ReportMetric("BoostNetGain", null);
                    _recentNetGainBytes = null;
                }
            }
            // After the net gain above is taken: the trimmed pages are on the lists by now, and the
            // clean's figures stay separate from the trim's.
            var clean = await RunSystemCleanAsync(cleanTrigger, hooks);
            if (clean.Ran) ReportSystemClean(hooks, clean, succeeded, skipped, failed);
            else hooks.ReportStatus("GlobalReclaimCompletedFormat", succeeded, skipped, failed);
            hooks.ReportResultFallback("GlobalReclaimRecorded");
            _lastResultFallbackKey = "GlobalReclaimRecorded";
            hooks.UpdateApplicationReboundSummary();
        }
        catch
        {
            hooks.SetRunResult(Protocol.EngineRunResultCode.Failed);
            throw;
        }
        finally
        {
            hooks.SetBusy(false);
            hooks.UpdateMonitoringInterval();
            NotifyCoreSnapshot(Protocol.EngineSnapshotReason.OptimizationCompleted);
            hooks.EndRun();
        }
    }
}
