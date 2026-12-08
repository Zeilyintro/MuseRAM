using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal EngineHost(string currentAppVersion, string dataDirectory,
        Func<IReadOnlyList<ProcessSnapshot>> captureProcesses,
        ProcessFreezeController freezes, BackgroundMemoryCapController memoryCaps)
        : this(currentAppVersion, dataDirectory, captureProcesses)
    {
        _freezes = freezes;
        _memoryCaps = memoryCaps;
    }

    internal void LoadRuntimeProgress(RuntimeProgressDocument progress, DateTimeOffset now,
        ref TimeSpan restoredSessionUptime, Action<string, long>? reportMetric = null)
    {
        _applicationBackoffTracker.EnablePersistedSessionHoldRestoration();
        restoredSessionUptime = RuntimeProgressPolicy.RestoreDuration(progress.SessionUptimeSeconds);
        _scheduledOptimizationAnchor = RuntimeProgressPolicy.RestoreAnchor(
            progress.ScheduledOptimizationElapsedSeconds,
            now);
        _lastSuccessfulOptimizationAt = RuntimeProgressPolicy.RestoreAnchor(
            progress.LastSuccessfulOptimizationElapsedSeconds,
            now);
        _automaticOptimizationSafetyAnchor = progress.AutomaticSafetyElapsedSeconds is { } safety
            ? RuntimeProgressPolicy.RestoreAnchor(safety, now)
            : null;
        _cumulativeTrimBytes = Math.Max(0, progress.CumulativeTrimBytes);
        _cumulativeNetGainBytes = progress.CumulativeNetGainBytes;
        if (progress.RecentTrimBytes is { } recentTrim)
        {
            _recentTrimBytes = recentTrim;
            reportMetric?.Invoke("RecentTrim", recentTrim);
        }
        if (progress.RecentNetGainBytes is { } recentNetGain)
        {
            _recentNetGainBytes = recentNetGain;
            reportMetric?.Invoke("BoostNetGain", recentNetGain);
        }
        reportMetric?.Invoke("CumulativeTrim", _cumulativeTrimBytes);
        reportMetric?.Invoke("CumulativeNetGain", _cumulativeNetGainBytes);
        _pendingRuntimeActivities = progress.Activities.ToList();
        _pendingRuntimeTrimHistory = progress.TrimHistory.ToList();
        _applicationBackoffTracker.RestoreProgress(progress.Backoffs, now);
        _applicationBackoffTracker.RestoreNaturalStableObservationProgress(
            progress.NaturalStableObservations,
            progress.SavedAtUtc,
            now);
        _applicationBackoffTracker.RestoreHistoricalReviewSessionProgress(
            progress.HistoricalReviewSessions);
        _pendingApplicationRuleProgress = progress.ApplicationRuleTargets ??
                                          Array.Empty<ApplicationOptimizationRuleTargetProgress>();
        _releasePacingPolicy.Import(progress.ReleasePacing ?? Array.Empty<ReleasePacingState>(), now);
        _sustainedReleaseTracker.RestorePending(
            progress.SustainedReleaseTrims ?? Array.Empty<SustainedReleasePendingState>(), now);
    }

    internal void InsertActivityHistory(ActivityHistoryEntry entry)
    {
        _activityHistory.Insert(0, entry);
        while (_activityHistory.Count > 30) _activityHistory.RemoveAt(_activityHistory.Count - 1);
    }

    internal void SaveActivityHistory()
    {
        try { _historyStore.Save(_activityHistory); }
        catch (Exception exception) { _diagnosticLog.Warning("Unable to save activity history.", exception); }
    }
}
