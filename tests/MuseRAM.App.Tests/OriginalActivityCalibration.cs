using MuseRAM.Core;
using MuseRAM.Engine;
namespace MuseRAM.App.Tests;
public sealed class OriginalProcessIoCalibrationTracker
{
    private const double SummaryIntervalSeconds = 120;
    private readonly Dictionary<ProcessIoIdentity, Episode> _episodes = new();

    public void Reset() => _episodes.Clear();

    public IReadOnlyList<ProcessIoCalibrationObservation> Observe(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        OptimizationPlan plan,
        OptimizationSettings settings,
        IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var observations = new List<ProcessIoCalibrationObservation>();
        var currentIdentities = new HashSet<ProcessIoIdentity>();
        var candidates = plan.Candidates.ToDictionary(
            candidate => candidate.Family.Key,
            StringComparer.OrdinalIgnoreCase);
        var evaluations = plan.CandidateEvaluations.ToDictionary(
            evaluation => evaluation.FamilyKey,
            StringComparer.OrdinalIgnoreCase);

        foreach (var family in families)
        {
            candidates.TryGetValue(family.Key, out var candidate);
            var reasons = evaluations.TryGetValue(family.Key, out var evaluation)
                ? evaluation.ExclusionReasons.Select(reason => reason.ToString()).Distinct().ToArray()
                : Array.Empty<string>();
            foreach (var process in family.Processes)
            {
                var identity = new ProcessIoIdentity(
                    family.Key,
                    process.ProcessId,
                    process.StartTimeFileTimeUtc);
                currentIdentities.Add(identity);
                if (!process.HasReliableActivitySample) continue;

                var isAboveThreshold =
                    process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond;
                var wasAboveThreshold = _episodes.TryGetValue(identity, out var episode);
                if (!isAboveThreshold && !wasAboveThreshold) continue;

                var processIsCandidateTarget = candidate?.TargetProcesses.Any(target =>
                    target.ProcessId == process.ProcessId &&
                    target.StartTimeFileTimeUtc == process.StartTimeFileTimeUtc) == true;
                var currentMetric = CreateMetric(
                    runContext,
                    recordedAt,
                    family,
                    process,
                    settings,
                    candidate is not null,
                    processIsCandidateTarget,
                    reasons);
                if (!isAboveThreshold)
                {
                    _episodes.Remove(identity);
                    observations.Add(new ProcessIoCalibrationObservation(
                        family.Key,
                        WithEpisode(currentMetric with { EventKind = "threshold-exited" }, episode!)));
                    continue;
                }

                episode = wasAboveThreshold
                    ? episode!.Add(process.IoBytesPerSecond, process.IoSampleIntervalSeconds, currentMetric)
                    : Episode.Start(process.IoBytesPerSecond, process.IoSampleIntervalSeconds, currentMetric);
                _episodes[identity] = episode;
                var eventKind = wasAboveThreshold
                    ? episode.ObservedDurationSeconds - episode.LastSummaryDurationSeconds >= SummaryIntervalSeconds
                        ? "threshold-summary"
                        : null
                    : "threshold-entered";
                if (eventKind is null) continue;
                if (eventKind == "threshold-summary")
                {
                    episode = episode with { LastSummaryDurationSeconds = episode.ObservedDurationSeconds };
                    _episodes[identity] = episode;
                }
                observations.Add(new ProcessIoCalibrationObservation(
                    family.Key,
                    WithEpisode(currentMetric with { EventKind = eventKind }, episode)));
            }
        }

        foreach (var pair in _episodes.Where(pair => !currentIdentities.Contains(pair.Key)).ToArray())
        {
            _episodes.Remove(pair.Key);
            observations.Add(new ProcessIoCalibrationObservation(
                pair.Key.FamilyKey,
                WithEpisode(pair.Value.LastMetric with
                {
                    RecordedAt = recordedAt,
                    EventKind = "process-ended"
                }, pair.Value)));
        }
        return observations;
    }

    private static ProcessIoCalibrationMetric CreateMetric(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        ProcessFamilySnapshot family,
        ProcessSnapshot process,
        OptimizationSettings settings,
        bool familyIsCandidate,
        bool processIsCandidateTarget,
        IReadOnlyList<string> reasons) => new(
            runContext,
            recordedAt,
            string.Empty,
            string.Empty,
            process.ProcessId,
            process.StartTimeFileTimeUtc,
            process.IoReadTransferCount,
            process.IoWriteTransferCount,
            process.IoReadDeltaBytes,
            process.IoWriteDeltaBytes,
            Math.Max(0, process.IoReadBytesPerSecond),
            Math.Max(0, process.IoWriteBytesPerSecond),
            Math.Max(0, process.IoBytesPerSecond),
            Math.Max(0, process.IoSampleIntervalSeconds),
            Math.Max(0, process.CpuPercent),
            process.IsForeground,
            Math.Max(0, family.IoBytesPerSecond),
            family.HasForegroundProcess,
            settings.ActiveIoThresholdBytesPerSecond,
            familyIsCandidate,
            processIsCandidateTarget,
            reasons);

    private static ProcessIoCalibrationMetric WithEpisode(
        ProcessIoCalibrationMetric metric,
        Episode episode) => metric with
        {
            EpisodeDurationSeconds = episode.ObservedDurationSeconds,
            EpisodeSampleCount = episode.SampleCount,
            EpisodeAverageBytesPerSecond = episode.SampleCount == 0
                ? 0
                : episode.TotalValue / episode.SampleCount,
            EpisodePeakBytesPerSecond = episode.PeakValue
        };

    private sealed record Episode(
        double ObservedDurationSeconds,
        double LastSummaryDurationSeconds,
        int SampleCount,
        double TotalValue,
        double PeakValue,
        ProcessIoCalibrationMetric LastMetric)
    {
        public static Episode Start(
            double value,
            double intervalSeconds,
            ProcessIoCalibrationMetric metric) => new(
                Math.Max(0, intervalSeconds),
                0,
                1,
                Math.Max(0, value),
                Math.Max(0, value),
                metric);

        public Episode Add(
            double value,
            double intervalSeconds,
            ProcessIoCalibrationMetric metric) => this with
            {
                ObservedDurationSeconds = ObservedDurationSeconds + Math.Max(0, intervalSeconds),
                SampleCount = SampleCount + 1,
                TotalValue = TotalValue + Math.Max(0, value),
                PeakValue = Math.Max(PeakValue, Math.Max(0, value)),
                LastMetric = metric
            };
    }

    private sealed record ProcessIoIdentity(
        string FamilyKey,
        int ProcessId,
        long? ProcessStartTimeFileTimeUtc);
}

public sealed class OriginalProcessCpuCalibrationTracker
{
    private const double SummaryIntervalSeconds = 120;
    private readonly Dictionary<ProcessCpuIdentity, Episode> _episodes = new();

    public void Reset() => _episodes.Clear();

    public IReadOnlyList<ProcessCpuCalibrationObservation> Observe(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        OptimizationPlan plan,
        OptimizationSettings settings,
        IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var observations = new List<ProcessCpuCalibrationObservation>();
        var currentIdentities = new HashSet<ProcessCpuIdentity>();
        var candidates = plan.Candidates.ToDictionary(candidate => candidate.Family.Key, StringComparer.OrdinalIgnoreCase);
        var evaluations = plan.CandidateEvaluations.ToDictionary(evaluation => evaluation.FamilyKey, StringComparer.OrdinalIgnoreCase);
        foreach (var family in families)
        {
            candidates.TryGetValue(family.Key, out var candidate);
            var reasons = evaluations.TryGetValue(family.Key, out var evaluation)
                ? evaluation.ExclusionReasons.Select(reason => reason.ToString()).Distinct().ToArray()
                : Array.Empty<string>();
            foreach (var process in family.Processes)
            {
                var identity = new ProcessCpuIdentity(family.Key, process.ProcessId, process.StartTimeFileTimeUtc);
                currentIdentities.Add(identity);
                if (!process.HasReliableActivitySample) continue;

                var isAboveThreshold = process.CpuPercent >= settings.ActiveCpuThresholdPercent;
                var wasAboveThreshold = _episodes.TryGetValue(identity, out var episode);
                if (!isAboveThreshold && !wasAboveThreshold) continue;
                var processIsCandidateTarget = candidate?.TargetProcesses.Any(target =>
                    target.ProcessId == process.ProcessId &&
                    target.StartTimeFileTimeUtc == process.StartTimeFileTimeUtc) == true;
                var currentMetric = CreateMetric(
                    runContext, recordedAt, family, process, settings,
                    candidate is not null, processIsCandidateTarget, reasons);
                if (!isAboveThreshold)
                {
                    _episodes.Remove(identity);
                    observations.Add(new ProcessCpuCalibrationObservation(
                        family.Key,
                        WithEpisode(currentMetric with { EventKind = "threshold-exited" }, episode!)));
                    continue;
                }

                episode = wasAboveThreshold
                    ? episode!.Add(process.CpuPercent, process.IoSampleIntervalSeconds, currentMetric)
                    : Episode.Start(process.CpuPercent, process.IoSampleIntervalSeconds, currentMetric);
                _episodes[identity] = episode;
                var eventKind = wasAboveThreshold
                    ? episode.ObservedDurationSeconds - episode.LastSummaryDurationSeconds >= SummaryIntervalSeconds
                        ? "threshold-summary"
                        : null
                    : "threshold-entered";
                if (eventKind is null) continue;
                if (eventKind == "threshold-summary")
                {
                    episode = episode with { LastSummaryDurationSeconds = episode.ObservedDurationSeconds };
                    _episodes[identity] = episode;
                }
                observations.Add(new ProcessCpuCalibrationObservation(
                    family.Key,
                    WithEpisode(currentMetric with { EventKind = eventKind }, episode)));
            }
        }

        foreach (var pair in _episodes.Where(pair => !currentIdentities.Contains(pair.Key)).ToArray())
        {
            _episodes.Remove(pair.Key);
            observations.Add(new ProcessCpuCalibrationObservation(
                pair.Key.FamilyKey,
                WithEpisode(pair.Value.LastMetric with
                {
                    RecordedAt = recordedAt,
                    EventKind = "process-ended"
                }, pair.Value)));
        }
        return observations;
    }

    private static ProcessCpuCalibrationMetric CreateMetric(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        ProcessFamilySnapshot family,
        ProcessSnapshot process,
        OptimizationSettings settings,
        bool familyIsCandidate,
        bool processIsCandidateTarget,
        IReadOnlyList<string> reasons) => new(
            runContext,
            recordedAt,
            string.Empty,
            string.Empty,
            process.ProcessId,
            process.StartTimeFileTimeUtc,
            Math.Max(0, process.CpuPercent),
            process.IsForeground,
            Math.Max(0, family.CpuPercent),
            family.HasForegroundProcess,
            settings.ActiveCpuThresholdPercent,
            familyIsCandidate,
            processIsCandidateTarget,
            reasons,
            0,
            0,
            0,
            0);

    private static ProcessCpuCalibrationMetric WithEpisode(
        ProcessCpuCalibrationMetric metric,
        Episode episode) => metric with
        {
            EpisodeDurationSeconds = episode.ObservedDurationSeconds,
            EpisodeSampleCount = episode.SampleCount,
            EpisodeAverageCpuPercent = episode.SampleCount == 0 ? 0 : episode.TotalValue / episode.SampleCount,
            EpisodePeakCpuPercent = episode.PeakValue
        };

    private sealed record Episode(
        double ObservedDurationSeconds,
        double LastSummaryDurationSeconds,
        int SampleCount,
        double TotalValue,
        double PeakValue,
        ProcessCpuCalibrationMetric LastMetric)
    {
        public static Episode Start(double value, double intervalSeconds, ProcessCpuCalibrationMetric metric) => new(
            Math.Max(0, intervalSeconds), 0, 1, Math.Max(0, value), Math.Max(0, value), metric);

        public Episode Add(double value, double intervalSeconds, ProcessCpuCalibrationMetric metric) => this with
        {
            ObservedDurationSeconds = ObservedDurationSeconds + Math.Max(0, intervalSeconds),
            SampleCount = SampleCount + 1,
            TotalValue = TotalValue + Math.Max(0, value),
            PeakValue = Math.Max(PeakValue, Math.Max(0, value)),
            LastMetric = metric
        };
    }

    private sealed record ProcessCpuIdentity(string FamilyKey, int ProcessId, long? ProcessStartTimeFileTimeUtc);
}

public sealed record OriginalActivityThresholdShadowState(
    ActivityThresholdExperiment Experiment,
    IReadOnlyDictionary<string, BackgroundActivity> Activity,
    IReadOnlyDictionary<int, CandidateIdleReadiness> CandidateIdleReadiness);

public sealed class OriginalActivityThresholdShadowTracker
{
    private readonly Dictionary<string, ExperimentState> _states =
        new(StringComparer.Ordinal);
    private OptimizationProfile? _activeProfile;
    private OptimizationSettings? _activeSettings;

    public IReadOnlyList<OriginalActivityThresholdShadowState> Observe(
        IReadOnlyList<ProcessFamilySnapshot> families,
        DateTimeOffset now,
        OptimizationSettings settings,
        OptimizationProfile? profile = null)
    {
        var activeProfile = profile ?? OptimizationProfile.Turbo;
        EnsureExperiments(activeProfile, settings);
        var baselineState = _states.Values.Single(state => state.Experiment.IsBaseline);
        var activity = baselineState.ActivityTracker.Observe(
            families,
            now,
            settings.ActiveCpuThresholdPercent,
            settings.ActiveIoThresholdBytesPerSecond);
        var readiness = baselineState.CandidateIdleTracker.Observe(families, settings, now);
        return _states.Values
        .Select(state => new OriginalActivityThresholdShadowState(state.Experiment, activity, readiness))
        .ToArray();
    }

    public void Reset()
    {
        _states.Clear();
        _activeProfile = null;
        _activeSettings = null;
    }

    private void EnsureExperiments(
        OptimizationProfile profile,
        OptimizationSettings settings)
    {
        var experiments = ActivityThresholdExperimentCatalog.For(profile, profile, settings);
        if (_activeProfile == profile &&
            Equals(_activeSettings, settings) &&
            _states.Count == experiments.Count &&
            experiments.All(experiment => _states.ContainsKey(experiment.Key)))
        {
            return;
        }

        _states.Clear();
        foreach (var experiment in experiments)
        {
            _states[experiment.Key] = new ExperimentState(
                experiment,
                new BackgroundActivityTracker(resetIdleOnBackgroundActivity: false),
                new CandidateIdleTracker());
        }
        _activeProfile = profile;
        _activeSettings = settings with { };
    }

    private sealed record ExperimentState(
        ActivityThresholdExperiment Experiment,
        BackgroundActivityTracker ActivityTracker,
        CandidateIdleTracker CandidateIdleTracker);
}

