using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal event Action<Func<EngineEvent>>? StateEvent;
    internal void NotifyStateEvent(EngineEventKind code) => StateEvent?.Invoke(() => new(code));

    internal LearningData GetLearning(DateTimeOffset now) => new(
        _applicationBackoffTracker.LearningRecords.ToArray(),
        _applicationBackoffTracker.FamilyStableLearningRecords.ToArray(),
        _dismissedSuggestionIds.ToArray(),
        _applicationBackoffTracker.NaturalStableScopeRequests(now).ToArray(),
        _applicationBackoffTracker.StableCandidateStatuses.ToArray());

    internal ReboundRateResult ObserveReboundRate(ReboundRateCommand command) => new(_reboundTracker.HasResult,
        _reboundTracker.HasResult ? _reboundTracker.Observe(command.Memory, command.At) : _reboundTracker.RatePercent);

    internal ReboundData GetReboundData(DateTimeOffset now, bool includeGlobalReclaim)
    {
        SynchronizeReboundRunHistory(now);
        if (includeGlobalReclaim) SynchronizeGlobalReclaimRunHistory(now);
        return new(_reboundRunHistory.ToArray(), _applicationReboundDetailTracker.Details.ToArray(),
            _applicationReboundDetailTracker.IsTracking(now), _applicationReboundDetailTracker.Elapsed(now),
            _reboundTracker.HasResult, _reboundTracker.RatePercent);
    }

    internal StateCommandResult ChangeLearning(LearningCommand command)
    {
        if (!Enum.IsDefined(command.Action) || (command.Action is LearningAction.RemoveFamilies or
            LearningAction.ResetStableAnchor or LearningAction.DismissSuggestions) &&
            (command.Keys is null || command.Keys.Any(string.IsNullOrWhiteSpace)))
            return new(StateResultCode.InvalidRequest);
        var removed = 0;
        var familiesRemoved = 0;
        switch (command.Action)
        {
            case LearningAction.ClearAll:
                _applicationBackoffTracker.ClearLearning();
                _dismissedSuggestionIds.Clear();
                break;
            case LearningAction.RemoveLegacy:
                removed = _applicationBackoffTracker.RemoveLegacyOnlyLearning();
                if (removed == 0) return new(StateResultCode.NoChange);
                break;
            case LearningAction.RemoveFamilies:
                foreach (var key in command.Keys!)
                {
                    var ids = _applicationBackoffTracker.LearningRecords
                        .Where(record => string.Equals(record.FamilyKey, key, StringComparison.OrdinalIgnoreCase))
                        .Where(record => !string.IsNullOrWhiteSpace(record.ComponentKey))
                        .Select(ProtectionSuggestionPolicy.SuggestionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var count = _applicationBackoffTracker.RemoveLearningForFamily(key);
                    if (count == 0) continue;
                    removed += count;
                    familiesRemoved++;
                    _dismissedSuggestionIds.RemoveWhere(ids.Contains);
                }
                if (removed == 0) return new(StateResultCode.NoChange);
                break;
            case LearningAction.ResetStableAnchor:
                if (command.Keys!.Length != 1) return new(StateResultCode.InvalidRequest);
                if (!_applicationBackoffTracker.ResetStableAnchorLearning(command.Keys[0])) return new(StateResultCode.NoChange);
                break;
            case LearningAction.DismissSuggestions:
                foreach (var id in command.Keys!) _dismissedSuggestionIds.Add(id);
                break;
        }
        // Original writes update memory first and log (without rolling back) on save failure.
        SaveBenefitLearning();
        NotifyStateEvent(EngineEventKind.BenefitLearningChanged);
        return new(StateResultCode.Success, removed, FamiliesRemoved: familiesRemoved);
    }

    internal StateCommandResult ClearDiagnosticData() => ClearDiagnosticDataAsync(false).GetAwaiter().GetResult();

    internal async Task<StateCommandResult> ClearDiagnosticDataAsync(bool yieldWhileFlushing = true)
    {
        if (Interlocked.CompareExchange(ref _diagnosticClearInProgress, 1, 0) != 0)
            return new(StateResultCode.InProgress);
        try
        {
            Interlocked.Increment(ref _calibrationWriteGeneration);
            if (yieldWhileFlushing)
            {
                Task pending;
                lock (_calibrationWriteQueueGate) pending = _calibrationWriteQueue;
                try { await pending.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (TimeoutException) { }
                catch (AggregateException) { }
            }
            else FlushCalibrationWrites();
            _calibrationMetricsStore.Delete();
            _diagnosticLog.Delete();
            _processIoCalibrationTracker.Reset();
            _processCpuCalibrationTracker.Reset();
            _activityThresholdShadowTracker.Reset();
            _activityThresholdShadowStates = Array.Empty<ActivityThresholdShadowState>();
            ResetPreviewTransitions();
            _lastCandidateCalibrations.Clear();
            _lastLargeMemoryOpportunityAt = null;
            return new(StateResultCode.Success);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to clear diagnostic data.", exception);
            return new(StateResultCode.Failed, Error: exception.Message);
        }
        finally { Interlocked.Exchange(ref _diagnosticClearInProgress, 0); }
    }

    internal StateCommandResult ClearHealthData()
    {
        RunHealthStore(store => store.Clear(), "clear");
        _healthAccumulator.Reset();
        ClearSystemCleanHistory();
        return new(StateResultCode.Success);
    }

    internal StateCommandResult RecordUiCalibration(UiCalibrationCommand command)
    {
        if ((command.Stall is null) == (command.Monitoring is null)) return new(StateResultCode.InvalidRequest);
        if (command.Stall is { } stall) QueueCalibrationWrite(() => _calibrationMetricsStore.AppendResponsivenessStall(stall));
        if (command.Monitoring is { } monitoring) QueueCalibrationWrite(() => _calibrationMetricsStore.AppendMonitoring(monitoring));
        return new(StateResultCode.Success);
    }

    internal StateCommandResult AddActivityHistory(ActivityHistoryEntry entry, string logText)
    {
        InsertActivityHistory(entry);
        SaveActivityHistory();
        _diagnosticLog.Info(logText);
        return new(StateResultCode.Success);
    }
}
