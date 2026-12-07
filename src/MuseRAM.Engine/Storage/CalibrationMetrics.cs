using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed record CandidatePlanCalibrationMetric(
    OptimizationRunContext RunContext,
    DateTimeOffset RecordedAt,
    OptimizationPlanOutcome Outcome,
    ulong TotalPhysicalBytes,
    ulong AvailablePhysicalBytes,
    uint MemoryLoadPercent,
    ulong EffectiveTriggerAvailableBytes,
    int ObservedFamilyCount,
    int EvaluatedFamilyCount,
    int EligibleFamilyCount,
    int SelectedFamilyCount,
    double CandidateRatePercent,
    int MaxApplications,
    long MinimumFamilyWorkingSetBytes,
    long MinimumProcessWorkingSetBytes,
    double LegacyIdleThreshold,
    double ActiveCpuThresholdPercent,
    double ActiveIoThresholdBytesPerSecond,
    double VisibleWindowIdleDelaySeconds,
    double ProcessCooldownSeconds,
    double AutoCooldownSeconds,
    bool IgnoreMemoryPressureThreshold,
    bool QuickCandidateSelection,
    int LegacyOnlyEligibleCount,
    int ShadowOnlyEligibleCount,
    ProcessPopulationCalibrationMetric Population,
    IReadOnlyDictionary<string, int> ExclusionReasonCounts)
{
    public int LegacyOnlyExperimentalEligibleCount { get; init; }
    public int ExperimentalOnlyEligibleCount { get; init; }
    public IReadOnlyList<IdleScoreShadowMetric> IdleScoreShadows { get; init; } =
        Array.Empty<IdleScoreShadowMetric>();
    public IReadOnlyList<ActivityThresholdShadowMetric> ActivityThresholdShadows { get; init; } =
        Array.Empty<ActivityThresholdShadowMetric>();
    public IReadOnlyList<ProfileParameterShadowMetric> ProfileParameterShadows { get; init; } =
        Array.Empty<ProfileParameterShadowMetric>();
}

public sealed record ProfileParameterShadowPlanningOptions(
    Func<OptimizationSettings, OptimizationPlan>? CreateReadOnlyPlan = null,
    bool Enabled = true)
{
    public static ProfileParameterShadowPlanningOptions Disabled { get; } = new(null, false);
}

public sealed record ProfileParameterShadowMetric(
    string Key,
    string BaselineKey,
    string ParameterName,
    double BaselineValue,
    double ShadowValue,
    bool IsBaseline,
    int EvaluatedFamilyCount,
    int EligibleFamilyCount,
    int TargetProcessCount,
    long PotentialReleaseBytes,
    int AddedCandidateCount,
    int RemovedCandidateCount)
{
    public string ComparisonKind { get; init; } = string.Empty;
    public IReadOnlyList<string> AddedFamilyIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RemovedFamilyIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<ProfileParameterCandidateDifferenceMetric> Differences { get; init; } =
        Array.Empty<ProfileParameterCandidateDifferenceMetric>();
}

public sealed record ProfileParameterCandidateDifferenceMetric(
    string FamilyId,
    bool FormalEligible,
    bool ShadowEligible,
    double FormalIdleScore,
    double ShadowIdleScore,
    long FormalTargetWorkingSetBytes,
    long ShadowTargetWorkingSetBytes,
    long FormalTotalWorkingSetBytes,
    long ShadowTotalWorkingSetBytes,
    int FormalReliableTargetProcessCount,
    int ShadowReliableTargetProcessCount,
    IReadOnlyList<string> FormalExclusionReasons,
    IReadOnlyList<string> ShadowExclusionReasons)
{
    public bool BaselineEligible => FormalEligible;
    public double BaselineIdleScore => FormalIdleScore;
    public long BaselineTargetWorkingSetBytes => FormalTargetWorkingSetBytes;
    public long BaselineTotalWorkingSetBytes => FormalTotalWorkingSetBytes;
    public int BaselineReliableTargetProcessCount => FormalReliableTargetProcessCount;
    public IReadOnlyList<string> BaselineExclusionReasons => FormalExclusionReasons;
}

public sealed record IdleScoreShadowMetric(
    string FamilyId,
    double LegacyIdleScore,
    double IdleConfidenceScore,
    double ExperimentalIdleScore,
    double IdleThreshold,
    bool LegacyMeetsThreshold,
    bool IdleConfidenceMeetsThreshold,
    bool ExperimentalMeetsThreshold,
    bool ActualPolicyEligible,
    bool SelectedForPlan,
    double IdleForSeconds,
    double MaximumReliableProcessCpuPercent,
    double MaximumReliableProcessIoBytesPerSecond,
    bool HasForegroundProcess,
    bool HasVisibleWindow,
    long WorkingSetBytes,
    int ProcessCount,
    int ReliableActivityProcessCount,
    IReadOnlyList<string> ExclusionReasons)
{
    public long TargetWorkingSetBytes { get; init; }
    public long TotalWorkingSetBytes { get; init; }
    public int TargetProcessCount { get; init; }
    public int ReliableTargetProcessCount { get; init; }
    public string SamplingReason { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, bool> FormalThresholdConclusions { get; init; } =
        new Dictionary<string, bool>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, bool> LocalThresholdConclusions { get; init; } =
        new Dictionary<string, bool>(StringComparer.Ordinal);
    public IReadOnlyList<IdleScoreProcessInputMetric> ProcessInputs { get; init; } =
        Array.Empty<IdleScoreProcessInputMetric>();
}

public sealed record IdleScoreProcessInputMetric(
    long WorkingSetBytes,
    double CpuPercent,
    double IoBytesPerSecond,
    bool IsForeground,
    bool HasVisibleWindow,
    bool HasReliableActivitySample,
    double FormalIdleScore);

public sealed record ActivityThresholdShadowMetric(
    string Key,
    double CpuThresholdPercent,
    double IoThresholdBytesPerSecond,
    int EligibleFamilyCount,
    int SelectedFamilyCount,
    int TargetProcessCount,
    long PotentialReleaseBytes,
    int AddedCandidateCount,
    int RemovedCandidateCount,
    int CpuBlockedFamilyCount,
    int IoBlockedFamilyCount)
{
    public string ComparisonKind { get; init; } = string.Empty;
    public string ParameterName { get; init; } = "baseline";
    public double BaselineValue { get; init; }
    public double ShadowValue { get; init; }
    public bool IsBaseline { get; init; }
    public IReadOnlyList<string> AddedFamilyIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RemovedFamilyIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<ActivityThresholdCandidateDifferenceMetric> Differences { get; init; } =
        Array.Empty<ActivityThresholdCandidateDifferenceMetric>();
}

public sealed record ActivityThresholdCandidateDifferenceMetric(
    string FamilyId,
    bool ShadowEligible,
    double BaselineIdleScore,
    double ShadowIdleScore,
    long TargetWorkingSetBytes,
    long TotalWorkingSetBytes,
    int ReliableTargetProcessCount,
    IReadOnlyList<string> ExclusionReasons);

public sealed record ActivityThresholdExperiment(
    string Key,
    double CpuThresholdPercent,
    double IoThresholdBytesPerSecond)
{
    public string ParameterName { get; init; } = "baseline";
    public double BaselineValue { get; init; }
    public double ShadowValue { get; init; }
    public bool IsBaseline { get; init; }
}

public static class ActivityThresholdExperimentCatalog
{
    private const double Mebibyte = 1024d * 1024d;

    public static IReadOnlyList<ActivityThresholdExperiment> All { get; } =
        For(OptimizationProfile.Turbo);

    public static IReadOnlyList<ActivityThresholdExperiment> For(
        OptimizationProfile profile,
        OptimizationSettings? baselineSettings = null) =>
        For(profile, profile, baselineSettings);

    public static IReadOnlyList<ActivityThresholdExperiment> For(
        OptimizationProfile profile,
        OptimizationProfile baseProfile,
        OptimizationSettings? baselineSettings = null)
    {
        var prefix = baseProfile switch
        {
            OptimizationProfile.Lite => "lite",
            OptimizationProfile.Turbo => "turbo",
            OptimizationProfile.Ultimate => "ultimate",
            _ => "turbo"
        };
        var baselineCpu = baselineSettings?.ActiveCpuThresholdPercent ??
                          OptimizationSettings.For(baseProfile).ActiveCpuThresholdPercent;
        var baselineIoMib = (baselineSettings?.ActiveIoThresholdBytesPerSecond ??
                             OptimizationSettings.For(baseProfile).ActiveIoThresholdBytesPerSecond) / Mebibyte;
        baselineCpu = Math.Round(Math.Max(0.1, baselineCpu), 1, MidpointRounding.AwayFromZero);
        baselineIoMib = Math.Round(Math.Max(0.1, baselineIoMib), 1, MidpointRounding.AwayFromZero);

        var (cpuLow, cpuHigh, ioLow, ioHigh) = baseProfile switch
        {
            OptimizationProfile.Lite => (2d, 8d, 1d, 4d),
            OptimizationProfile.Turbo => (7.5d, 8.5d, 3.6d, 4.4d),
            OptimizationProfile.Ultimate => (6d, 20d, 4d, 16d),
            _ => throw new ArgumentOutOfRangeException(nameof(baseProfile), baseProfile, null)
        };
        cpuLow = ShiftForCustomBaseline(cpuLow, baselineCpu,
            OptimizationSettings.For(baseProfile).ActiveCpuThresholdPercent);
        cpuHigh = ShiftForCustomBaseline(cpuHigh, baselineCpu,
            OptimizationSettings.For(baseProfile).ActiveCpuThresholdPercent);
        var profileIoMib = OptimizationSettings.For(baseProfile).ActiveIoThresholdBytesPerSecond / Mebibyte;
        ioLow = ShiftForCustomBaseline(ioLow, baselineIoMib, profileIoMib);
        ioHigh = ShiftForCustomBaseline(ioHigh, baselineIoMib, profileIoMib);

        return new[]
        {
            CreateBaseline(prefix, baselineCpu, baselineIoMib),
            CreateVariant(prefix, "cpu", cpuLow, baselineCpu, baselineIoMib),
            CreateVariant(prefix, "cpu", cpuHigh, baselineCpu, baselineIoMib),
            CreateVariant(prefix, "io", ioLow, baselineCpu, baselineIoMib),
            CreateVariant(prefix, "io", ioHigh, baselineCpu, baselineIoMib)
        }.DistinctBy(experiment => (
            experiment.CpuThresholdPercent,
            experiment.IoThresholdBytesPerSecond)).ToArray();
    }

    public static long IoBytesPerSecond(double mebibytesPerSecond) =>
        Math.Max(1L, (long)Math.Round(
            mebibytesPerSecond * Mebibyte,
            MidpointRounding.AwayFromZero));

    private static double RoundThreshold(double value) =>
        Math.Round(value, 1, MidpointRounding.AwayFromZero);

    private static double ShiftForCustomBaseline(double profileValue, double baseline, double profileBaseline) =>
        RoundThreshold(Math.Max(0.1, baseline + profileValue - profileBaseline));

    private static ActivityThresholdExperiment CreateBaseline(
        string prefix,
        double cpu,
        double ioMib) => new(
        $"{prefix}-baseline",
        cpu,
        IoBytesPerSecond(ioMib))
    {
        ParameterName = "baseline",
        BaselineValue = 0,
        ShadowValue = 0,
        IsBaseline = true
    };

    private static ActivityThresholdExperiment CreateVariant(
        string prefix,
        string parameterName,
        double shadowValue,
        double baselineCpu,
        double baselineIoMib)
    {
        var value = parameterName == "cpu"
            ? shadowValue.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
            : shadowValue.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "mib";
        var key = $"{prefix}-{parameterName}-{value}";
        return new ActivityThresholdExperiment(
            key,
            parameterName == "cpu" ? shadowValue : baselineCpu,
            parameterName == "io" ? IoBytesPerSecond(shadowValue) : IoBytesPerSecond(baselineIoMib))
        {
            ParameterName = parameterName,
            BaselineValue = parameterName == "cpu" ? baselineCpu : baselineIoMib,
            ShadowValue = shadowValue,
            IsBaseline = false
        };
    }
}

public sealed record ProfileParameterExperiment(
    string Key,
    string ParameterName,
    double BaselineValue,
    double ShadowValue,
    OptimizationSettings Settings,
    bool IsBaseline);

public static class ProfileParameterExperimentCatalog
{
    private const double Mebibyte = 1024d * 1024d;

    public static IReadOnlyList<ProfileParameterExperiment> For(
        OptimizationProfile baseProfile,
        OptimizationSettings? baselineSettings = null)
    {
        var baseline = baselineSettings ?? OptimizationSettings.For(baseProfile);
        var profileSettings = OptimizationSettings.For(baseProfile);
        var prefix = PrefixFor(baseProfile);
        var experiments = new List<ProfileParameterExperiment>
        {
            CreateBaseline(prefix, baseline)
        };

        AddWorkingSetVariants(
            experiments,
            prefix,
            "family-ws",
            baseline,
            profileSettings.MinimumFamilyWorkingSetBytes,
            baseProfile,
            settings => settings.MinimumFamilyWorkingSetBytes,
            (settings, value) => settings with { MinimumFamilyWorkingSetBytes = value });
        AddWorkingSetVariants(
            experiments,
            prefix,
            "process-ws",
            baseline,
            profileSettings.MinimumProcessWorkingSetBytes,
            baseProfile,
            settings => settings.MinimumProcessWorkingSetBytes,
            (settings, value) => settings with { MinimumProcessWorkingSetBytes = value });
        AddDoubleVariants(
            experiments,
            prefix,
            "idle-score",
            baseline,
            profileSettings.MinimumIdleScore,
            baseProfile,
            settings => settings.MinimumIdleScore,
            (settings, value) => settings with { MinimumIdleScore = value },
            FormatScore);

        if (baseProfile != OptimizationProfile.Ultimate)
        {
            AddDoubleVariants(
                experiments,
                prefix,
                "visible-window",
                baseline,
                profileSettings.VisibleWindowIdleDelay.TotalMinutes,
                baseProfile,
                settings => settings.VisibleWindowIdleDelay.TotalMinutes,
                (settings, value) => settings with
                {
                    VisibleWindowIdleDelay = TimeSpan.FromMinutes(value)
                },
                FormatMinutes);
        }

        return experiments;
    }

    private static void AddWorkingSetVariants(
        ICollection<ProfileParameterExperiment> experiments,
        string prefix,
        string parameterName,
        OptimizationSettings baseline,
        long profileBaselineBytes,
        OptimizationProfile baseProfile,
        Func<OptimizationSettings, long> currentValue,
        Func<OptimizationSettings, long, OptimizationSettings> withValue)
    {
        var currentBaselineBytes = currentValue(baseline);
        var currentBaseline = currentBaselineBytes / Mebibyte;
        var profileBaselineMib = profileBaselineBytes / Mebibyte;
        var shadowValues = parameterName == "family-ws"
            ? baseProfile switch
            {
                OptimizationProfile.Lite => new[] { 192d, 384d },
                OptimizationProfile.Turbo => new[] { 96d },
                OptimizationProfile.Ultimate => new[] { 32d, 64d },
                _ => throw new ArgumentOutOfRangeException(nameof(baseProfile), baseProfile, null)
            }
            : baseProfile switch
            {
                OptimizationProfile.Lite => new[] { 12d, 40d },
                OptimizationProfile.Turbo => Array.Empty<double>(),
                OptimizationProfile.Ultimate => new[] { 2d, 8d },
                _ => throw new ArgumentOutOfRangeException(nameof(baseProfile), baseProfile, null)
            };
        AddVariants(
            experiments,
            prefix,
            parameterName,
            baseline,
            currentBaseline,
            profileBaselineMib,
            shadowValues,
            value => withValue(baseline, ToBytes(currentBaselineBytes, value - profileBaselineMib)),
            FormatMebibytes);
    }

    private static void AddDoubleVariants(
        ICollection<ProfileParameterExperiment> experiments,
        string prefix,
        string parameterName,
        OptimizationSettings baseline,
        double profileBaseline,
        OptimizationProfile baseProfile,
        Func<OptimizationSettings, double> currentValue,
        Func<OptimizationSettings, double, OptimizationSettings> withValue,
        Func<double, string> formatValue)
    {
        var currentBaseline = currentValue(baseline);
        var shadowValues = parameterName switch
        {
            "idle-score" => baseProfile switch
            {
                OptimizationProfile.Lite => new[] { 50d, 80d },
                OptimizationProfile.Turbo => new[] { 35d, 55d },
                OptimizationProfile.Ultimate => new[] { 15d, 45d },
                _ => throw new ArgumentOutOfRangeException(nameof(baseProfile), baseProfile, null)
            },
            "visible-window" => baseProfile switch
            {
                OptimizationProfile.Lite => new[] { 5d, 15d },
                OptimizationProfile.Turbo => new[] { 3d, 8d },
                _ => throw new ArgumentOutOfRangeException(nameof(baseProfile), baseProfile, null)
            },
            _ => throw new ArgumentOutOfRangeException(nameof(parameterName), parameterName, null)
        };
        AddVariants(
            experiments,
            prefix,
            parameterName,
            baseline,
            currentBaseline,
            profileBaseline,
            shadowValues,
            value => withValue(baseline, currentBaseline + value - profileBaseline),
            formatValue);
    }

    private static void AddVariants(
        ICollection<ProfileParameterExperiment> experiments,
        string prefix,
        string parameterName,
        OptimizationSettings baseline,
        double currentBaseline,
        double profileBaseline,
        IReadOnlyList<double> profileShadowValues,
        Func<double, OptimizationSettings> createSettings,
        Func<double, string> formatValue)
    {
        foreach (var profileShadowValue in profileShadowValues)
        {
            var shadowValue = currentBaseline + profileShadowValue - profileBaseline;
            if (shadowValue <= 0) continue;
            var settings = createSettings(profileShadowValue);
            if (settings == baseline) continue;
            experiments.Add(new ProfileParameterExperiment(
                $"{prefix}-{parameterName}-{formatValue(shadowValue)}",
                parameterName,
                currentBaseline,
                shadowValue,
                settings,
                false));
        }
    }

    private static ProfileParameterExperiment CreateBaseline(
        string prefix,
        OptimizationSettings settings) => new(
        $"{prefix}-baseline",
        "baseline",
        0,
        0,
        settings with { },
        true);

    private static long ToBytes(double currentBaselineBytes, double deltaMebibytes) =>
        Math.Max(1L, (long)Math.Round(
            currentBaselineBytes + deltaMebibytes * Mebibyte,
            MidpointRounding.AwayFromZero));

    private static string PrefixFor(OptimizationProfile profile) => profile switch
    {
        OptimizationProfile.Lite => "lite",
        OptimizationProfile.Turbo => "turbo",
        OptimizationProfile.Ultimate => "ultimate",
        _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, null)
    };

    private static string FormatMebibytes(double value) =>
        $"{value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}mib";

    private static string FormatScore(double value) =>
        value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatMinutes(double value) =>
        $"{value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}min";
}

public sealed record ProcessPopulationCalibrationMetric(
    int FamilyCount,
    int ProcessCount,
    int ReliableActivityProcessCount,
    int UnreliableActivityProcessCount,
    IReadOnlyDictionary<string, int> CpuPercentBucketCounts,
    IReadOnlyDictionary<string, int> IoRateBucketCounts,
    IReadOnlyDictionary<string, int> ProcessWorkingSetBucketCounts,
    IReadOnlyDictionary<string, int> FamilyWorkingSetBucketCounts,
    IReadOnlyDictionary<string, int> LegacyIdleScoreBucketCounts,
    IReadOnlyDictionary<string, int> IdleConfidenceBucketCounts,
    IReadOnlyDictionary<string, int> WindowStateCounts)
{
    public IReadOnlyDictionary<string, int> ExperimentalIdleScoreBucketCounts { get; init; } =
        new Dictionary<string, int>();
}

public sealed record CandidateTransitionCalibrationMetric(
    OptimizationRunContext RunContext,
    DateTimeOffset RecordedAt,
    string FamilyId,
    bool EnteredCandidate,
    int ProcessCount,
    int ReliableProcessCount,
    double FamilyCpuPercent,
    double MaximumProcessCpuPercent,
    double FamilyIoBytesPerSecond,
    double MaximumProcessIoBytesPerSecond,
    int? MaximumIoProcessId,
    double MaximumProcessIoReadBytesPerSecond,
    double MaximumProcessIoWriteBytesPerSecond,
    double MaximumProcessIoSampleIntervalSeconds,
    bool HasForegroundProcess,
    bool HasVisibleWindow,
    double ActiveCpuThresholdPercent,
    double ActiveIoThresholdBytesPerSecond,
    IReadOnlyList<string> ExclusionReasons);

public sealed record ProcessIoCalibrationMetric(
    OptimizationRunContext RunContext,
    DateTimeOffset RecordedAt,
    string FamilyId,
    string EventKind,
    int ProcessId,
    long? ProcessStartTimeFileTimeUtc,
    ulong ReadTransferCount,
    ulong WriteTransferCount,
    ulong ReadDeltaBytes,
    ulong WriteDeltaBytes,
    double ReadBytesPerSecond,
    double WriteBytesPerSecond,
    double TotalBytesPerSecond,
    double SampleIntervalSeconds,
    double ProcessCpuPercent,
    bool ProcessIsForeground,
    double FamilyIoBytesPerSecond,
    bool FamilyHasForegroundProcess,
    double ActiveIoThresholdBytesPerSecond,
    bool FamilyIsCandidate,
    bool ProcessIsCandidateTarget,
    IReadOnlyList<string> ExclusionReasons)
{
    public double EpisodeDurationSeconds { get; init; }
    public int EpisodeSampleCount { get; init; }
    public double EpisodeAverageBytesPerSecond { get; init; }
    public double EpisodePeakBytesPerSecond { get; init; }
}

public sealed record ProcessIoCalibrationObservation(
    string FamilyKey,
    ProcessIoCalibrationMetric Metric);

public sealed record ProcessCpuCalibrationMetric(
    OptimizationRunContext RunContext,
    DateTimeOffset RecordedAt,
    string FamilyId,
    string EventKind,
    int ProcessId,
    long? ProcessStartTimeFileTimeUtc,
    double ProcessCpuPercent,
    bool ProcessIsForeground,
    double FamilyCpuPercent,
    bool FamilyHasForegroundProcess,
    double ActiveCpuThresholdPercent,
    bool FamilyIsCandidate,
    bool ProcessIsCandidateTarget,
    IReadOnlyList<string> ExclusionReasons,
    double EpisodeDurationSeconds,
    int EpisodeSampleCount,
    double EpisodeAverageCpuPercent,
    double EpisodePeakCpuPercent);

public sealed record ProcessCpuCalibrationObservation(
    string FamilyKey,
    ProcessCpuCalibrationMetric Metric);

public sealed class ProcessIoCalibrationTracker
{
    private const double SummaryIntervalSeconds = 120;
    private readonly Dictionary<ProcessIoIdentity, Episode> _episodes = new();
    private readonly HashSet<ProcessIoIdentity> _currentIdentities = new();

    public void Reset()
    {
        _episodes.Clear();
        _currentIdentities.Clear();
    }

    public IReadOnlyList<ProcessIoCalibrationObservation> Observe(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        OptimizationPlan plan,
        OptimizationSettings settings,
        IReadOnlyList<ProcessFamilySnapshot> families)
    {
        return Observe(runContext, recordedAt, () => plan, settings, families);
    }

    internal IReadOnlyList<ProcessIoCalibrationObservation> Observe(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        Func<OptimizationPlan> getPlan,
        OptimizationSettings settings,
        IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var observations = new List<ProcessIoCalibrationObservation>();
        var currentIdentities = _currentIdentities;
        currentIdentities.Clear();
        Dictionary<string, OptimizationCandidate>? candidates = null;
        Dictionary<string, CandidateEvaluation>? evaluations = null;

        foreach (var family in families)
        {
            string[]? reasons = null;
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

                if (candidates is null)
                {
                    var plan = getPlan();
                    candidates = plan.Candidates.ToDictionary(candidate => candidate.Family.Key, StringComparer.OrdinalIgnoreCase);
                    evaluations = plan.CandidateEvaluations.ToDictionary(evaluation => evaluation.FamilyKey, StringComparer.OrdinalIgnoreCase);
                }
                candidates.TryGetValue(family.Key, out var candidate);
                reasons ??= evaluations!.TryGetValue(family.Key, out var evaluation)
                    ? evaluation.ExclusionReasons.Select(reason => reason.ToString()).Distinct().ToArray()
                    : Array.Empty<string>();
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

    private readonly record struct ProcessIoIdentity(
        string FamilyKey,
        int ProcessId,
        long? ProcessStartTimeFileTimeUtc);
}

public sealed class ProcessCpuCalibrationTracker
{
    private const double SummaryIntervalSeconds = 120;
    private readonly Dictionary<ProcessCpuIdentity, Episode> _episodes = new();
    private readonly HashSet<ProcessCpuIdentity> _currentIdentities = new();

    public void Reset()
    {
        _episodes.Clear();
        _currentIdentities.Clear();
    }

    public IReadOnlyList<ProcessCpuCalibrationObservation> Observe(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        OptimizationPlan plan,
        OptimizationSettings settings,
        IReadOnlyList<ProcessFamilySnapshot> families)
    {
        return Observe(runContext, recordedAt, () => plan, settings, families);
    }

    internal IReadOnlyList<ProcessCpuCalibrationObservation> Observe(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        Func<OptimizationPlan> getPlan,
        OptimizationSettings settings,
        IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var observations = new List<ProcessCpuCalibrationObservation>();
        var currentIdentities = _currentIdentities;
        currentIdentities.Clear();
        Dictionary<string, OptimizationCandidate>? candidates = null;
        Dictionary<string, CandidateEvaluation>? evaluations = null;

        foreach (var family in families)
        {
            string[]? reasons = null;
            foreach (var process in family.Processes)
            {
                var identity = new ProcessCpuIdentity(family.Key, process.ProcessId, process.StartTimeFileTimeUtc);
                currentIdentities.Add(identity);
                if (!process.HasReliableActivitySample) continue;

                var isAboveThreshold = process.CpuPercent >= settings.ActiveCpuThresholdPercent;
                var wasAboveThreshold = _episodes.TryGetValue(identity, out var episode);
                if (!isAboveThreshold && !wasAboveThreshold) continue;
                if (candidates is null)
                {
                    var plan = getPlan();
                    candidates = plan.Candidates.ToDictionary(candidate => candidate.Family.Key, StringComparer.OrdinalIgnoreCase);
                    evaluations = plan.CandidateEvaluations.ToDictionary(evaluation => evaluation.FamilyKey, StringComparer.OrdinalIgnoreCase);
                }
                candidates.TryGetValue(family.Key, out var candidate);
                reasons ??= evaluations!.TryGetValue(family.Key, out var evaluation)
                    ? evaluation.ExclusionReasons.Select(reason => reason.ToString()).Distinct().ToArray()
                    : Array.Empty<string>();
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

    private readonly record struct ProcessCpuIdentity(string FamilyKey, int ProcessId, long? ProcessStartTimeFileTimeUtc);
}

public sealed record ActivityThresholdShadowState(
    ActivityThresholdExperiment Experiment,
    IReadOnlyDictionary<string, BackgroundActivity> Activity,
    IReadOnlyDictionary<int, CandidateIdleReadiness> CandidateIdleReadiness);

public sealed class ActivityThresholdShadowTracker
{
    private readonly Dictionary<string, ExperimentState> _states =
        new(StringComparer.Ordinal);
    private OptimizationProfile? _activeProfile;
    private OptimizationSettings? _activeSettings;

    public IReadOnlyList<ActivityThresholdShadowState> Observe(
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
        .Select(state => new ActivityThresholdShadowState(state.Experiment, activity, readiness))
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
        if (_activeProfile == profile && Equals(_activeSettings, settings))
        {
            return;
        }

        var experiments = ActivityThresholdExperimentCatalog.For(profile, profile, settings);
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

public static class CandidatePlanCalibrationPolicy
{
    private const double IdleScoreNearThresholdRange = 5;
    private const int ControlSampleDivisor = 20;

    public static CandidatePlanCalibrationMetric AttachActivityThresholdShadows(
        CandidatePlanCalibrationMetric metric,
        IReadOnlyList<ActivityThresholdShadowMetric> shadows)
    {
        var hasSharedBaseline = shadows.Any(shadow => shadow.IsBaseline);
        return metric with
        {
            ActivityThresholdShadows = shadows,
            ProfileParameterShadows = hasSharedBaseline
                ? metric.ProfileParameterShadows.Where(shadow => !shadow.IsBaseline).ToArray()
                : metric.ProfileParameterShadows
        };
    }

    public static CandidatePlanCalibrationMetric Create(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        OptimizationPlan plan,
        OptimizationSettings settings,
        MemorySnapshot memory,
        IReadOnlyList<ProcessFamilySnapshot> families,
        int observedFamilyCount,
        IReadOnlyDictionary<string, BackgroundActivity>? activity = null,
        ProfileParameterShadowPlanningOptions? profileParameterShadows = null)
    {
        var reasonCounts = plan.CandidateEvaluations
            .SelectMany(evaluation => evaluation.ExclusionReasons.Distinct())
            .GroupBy(reason => reason)
            .OrderBy(group => group.Key)
            .ToDictionary(group => group.Key.ToString(), group => group.Count(), StringComparer.Ordinal);
        var evaluated = plan.CandidateEvaluations.Count;
        var eligible = plan.CandidateEvaluations.Count(evaluation => evaluation.IsEligible);
        var legacyOnly = plan.CandidateEvaluations.Count(evaluation =>
            evaluation.IsEligible && evaluation.IdleConfidenceScore < settings.MinimumIdleScore);
        var shadowOnly = plan.CandidateEvaluations.Count(evaluation =>
            !evaluation.IsEligible &&
            evaluation.TargetProcessCount > 0 &&
            evaluation.IdleConfidenceScore >= settings.MinimumIdleScore &&
            evaluation.ExclusionReasons.Contains(CandidateExclusionReason.BelowIdleScore) &&
            evaluation.ExclusionReasons.All(reason =>
                reason is CandidateExclusionReason.Protected or CandidateExclusionReason.BelowIdleScore));
        var familyByKey = families.ToDictionary(family => family.Key, StringComparer.OrdinalIgnoreCase);
        var targetFamilyByKey = CreateTargetFamilies(plan, familyByKey);
        var experimentalScores = targetFamilyByKey.ToDictionary(
            pair => pair.Key,
            pair => LocalIdleScoreShadowPolicy.Calculate(
                pair.Value,
                activity?.GetValueOrDefault(pair.Key)?.IdleFor ?? TimeSpan.Zero),
            StringComparer.OrdinalIgnoreCase);
        var legacyOnlyExperimental = plan.CandidateEvaluations.Count(evaluation =>
            evaluation.IsEligible &&
            experimentalScores.GetValueOrDefault(evaluation.FamilyKey) < settings.MinimumIdleScore);
        var experimentalOnly = plan.CandidateEvaluations.Count(evaluation =>
            !evaluation.IsEligible &&
            evaluation.TargetProcessCount > 0 &&
            familyByKey.ContainsKey(evaluation.FamilyKey) &&
            experimentalScores.GetValueOrDefault(evaluation.FamilyKey) >= settings.MinimumIdleScore &&
            evaluation.ExclusionReasons.Count > 0 &&
            evaluation.ExclusionReasons.All(reason => reason == CandidateExclusionReason.BelowIdleScore));
        var idleScoreShadows = CreateIdleScoreShadows(
            plan,
            settings.MinimumIdleScore,
            familyByKey,
            targetFamilyByKey,
            experimentalScores,
            activity,
            recordedAt);
        return new CandidatePlanCalibrationMetric(
            runContext,
            recordedAt,
            plan.Outcome,
            memory.TotalPhysicalBytes,
            memory.AvailablePhysicalBytes,
            memory.LoadPercent,
            EffectiveTriggerAvailableBytes(memory, settings),
            Math.Max(0, observedFamilyCount),
            evaluated,
            eligible,
            plan.Candidates.Count,
            evaluated == 0 ? 0 : eligible / (double)evaluated * 100d,
            settings.MaxApplications,
            settings.MinimumFamilyWorkingSetBytes,
            settings.MinimumProcessWorkingSetBytes,
            settings.MinimumIdleScore,
            settings.ActiveCpuThresholdPercent,
            settings.ActiveIoThresholdBytesPerSecond,
            settings.VisibleWindowIdleDelay.TotalSeconds,
            settings.ProcessCooldown.TotalSeconds,
            settings.AutoCooldown.TotalSeconds,
            settings.IgnoreMemoryPressureThreshold,
            settings.QuickCandidateSelection,
            legacyOnly,
            shadowOnly,
            SummarizePopulation(families, experimentalScores),
            reasonCounts)
        {
            LegacyOnlyExperimentalEligibleCount = legacyOnlyExperimental,
            ExperimentalOnlyEligibleCount = experimentalOnly,
            IdleScoreShadows = idleScoreShadows,
            ProfileParameterShadows = profileParameterShadows?.Enabled == false
                ? Array.Empty<ProfileParameterShadowMetric>()
                : CreateProfileParameterShadows(
                    runContext,
                    recordedAt,
                    plan,
                    settings,
                    memory,
                    families,
                    activity,
                    profileParameterShadows)
        };
    }

    public static IReadOnlyList<ProfileParameterShadowMetric> CreateProfileParameterShadows(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        OptimizationPlan formalPlan,
        OptimizationSettings settings,
        MemorySnapshot memory,
        IReadOnlyList<ProcessFamilySnapshot> families,
        IReadOnlyDictionary<string, BackgroundActivity>? activity = null,
        ProfileParameterShadowPlanningOptions? options = null)
    {
        if (options?.Enabled == false) return Array.Empty<ProfileParameterShadowMetric>();

        var experiments = ProfileParameterExperimentCatalog.For(runContext.BaseProfile, settings);
        var baseline = experiments.Single(experiment => experiment.IsBaseline);
        var createPlan = options?.CreateReadOnlyPlan ?? CreateFallbackReadOnlyPlanFactory(
            runContext,
            recordedAt,
            formalPlan,
            settings,
            memory,
            families,
            activity);
        var recomputedBaselinePlan = createPlan(baseline.Settings);
        var metrics = new List<ProfileParameterShadowMetric>(experiments.Count);

        foreach (var experiment in experiments)
        {
            var shadowPlan = experiment.IsBaseline
                ? recomputedBaselinePlan
                : createPlan(experiment.Settings);
            metrics.Add(CreateProfileParameterShadowMetric(
                experiment,
                baseline.Key,
                experiment.IsBaseline ? formalPlan : recomputedBaselinePlan,
                shadowPlan,
                families));
        }

        return metrics;
    }

    private static Func<OptimizationSettings, OptimizationPlan> CreateFallbackReadOnlyPlanFactory(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        OptimizationPlan formalPlan,
        OptimizationSettings settings,
        MemorySnapshot memory,
        IReadOnlyList<ProcessFamilySnapshot> families,
        IReadOnlyDictionary<string, BackgroundActivity>? activity)
    {
        var familyByKey = families.ToDictionary(
            family => family.Key,
            StringComparer.OrdinalIgnoreCase);
        var evaluations = formalPlan.CandidateEvaluations.ToDictionary(
            evaluation => evaluation.FamilyKey,
            StringComparer.OrdinalIgnoreCase);
        var protectedPaths = evaluations.Values
            .Where(evaluation => evaluation.ExclusionReasons.Contains(CandidateExclusionReason.Protected))
            .SelectMany(evaluation => familyByKey.GetValueOrDefault(evaluation.FamilyKey)?.Processes ??
                                      Array.Empty<ProcessSnapshot>())
            .Select(process => process.ExecutablePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var protection = new ProtectionRules(protectedPaths, protectRelatedProcesses: false);
        var automaticBackoffFamilies = FamilyKeysWithReason(
            evaluations,
            CandidateExclusionReason.AutomaticBackoff);
        var releasePacingFamilies = FamilyKeysWithReason(evaluations, CandidateExclusionReason.ReleasePacing);
        // The fallback only has family summaries; retain its task hold conservatively for that family.
        var workingTaskProcessIds = families
            .Where(family => evaluations.GetValueOrDefault(family.Key)?.ExclusionReasons.Contains(
                CandidateExclusionReason.TaskProcessWorking) == true)
            .SelectMany(family => family.Processes).Select(process => process.ProcessId).ToHashSet();
        var pendingReboundObservationFamilies = FamilyKeysWithReason(
            evaluations,
            CandidateExclusionReason.ReboundObservationPending);
        var automaticBackoffComponents = ComponentKeysWithReason(
            evaluations,
            familyByKey,
            CandidateExclusionReason.AutomaticBackoff);
        var pendingReboundObservationComponents = ComponentKeysWithReason(
            evaluations,
            familyByKey,
            CandidateExclusionReason.ReboundObservationPending);
        var stableSuppressedComponents = ComponentKeysWithReason(
            evaluations,
            familyByKey,
            CandidateExclusionReason.StableStateSuppression);
        var candidateIdleReadiness = CreateReadinessSnapshot(families, evaluations);
        var lastTrimTimes = CreateCooldownSnapshot(
            families,
            evaluations,
            settings.ProcessCooldown,
            recordedAt);
        var planner = new OptimizationPlanner();
        var manual = runContext.Trigger == OptimizationTriggerKind.Manual;

        return shadowSettings => planner.CreatePlan(
            memory,
            families,
            shadowSettings,
            protection,
            lastTrimTimes,
            recordedAt,
            manual,
            activity,
            automaticBackoffFamilies: automaticBackoffFamilies,
            outcomeMultipliers: null,
            intelligentPreview: true,
            learningConfidences: null,
            candidateIdleReadiness: candidateIdleReadiness,
            enforceUnattendedSafety: false,
            pendingReboundObservationFamilies: pendingReboundObservationFamilies,
            lastTrimProcessStartTimes: null,
            automaticBackoffComponents: automaticBackoffComponents,
            pendingReboundObservationComponents: pendingReboundObservationComponents,
            stableSuppressedComponents: stableSuppressedComponents,
            releasePacingFamilies: releasePacingFamilies,
            workingTaskProcessIds: workingTaskProcessIds);
    }

    private static ProfileParameterShadowMetric CreateProfileParameterShadowMetric(
        ProfileParameterExperiment experiment,
        string baselineKey,
        OptimizationPlan formalPlan,
        OptimizationPlan shadowPlan,
        IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var formalKeys = formalPlan.Candidates
            .Select(candidate => candidate.Family.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shadowKeys = shadowPlan.Candidates
            .Select(candidate => candidate.Family.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addedKeys = shadowKeys
            .Except(formalKeys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var removedKeys = formalKeys
            .Except(shadowKeys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var familyByKey = families.ToDictionary(
            family => family.Key,
            StringComparer.OrdinalIgnoreCase);
        var formalEvaluations = formalPlan.CandidateEvaluations.ToDictionary(
            evaluation => evaluation.FamilyKey,
            StringComparer.OrdinalIgnoreCase);
        var shadowEvaluations = shadowPlan.CandidateEvaluations.ToDictionary(
            evaluation => evaluation.FamilyKey,
            StringComparer.OrdinalIgnoreCase);
        var differences = addedKeys
            .Concat(removedKeys)
            .Select(key => CreateProfileParameterDifference(
                key,
                familyByKey,
                formalEvaluations,
                shadowEvaluations))
            .Where(difference => difference is not null)
            .Select(difference => difference!)
            .ToArray();

        return new ProfileParameterShadowMetric(
            experiment.Key,
            baselineKey,
            experiment.ParameterName,
            experiment.BaselineValue,
            experiment.ShadowValue,
            experiment.IsBaseline,
            shadowPlan.CandidateEvaluations.Count,
            shadowPlan.CandidateEvaluations.Count(evaluation => evaluation.IsEligible),
            shadowPlan.Candidates.Sum(candidate => candidate.TargetProcesses.Count),
            shadowPlan.Candidates.Sum(candidate => candidate.PotentialReleaseBytes),
            addedKeys.Length,
            removedKeys.Length)
        {
            ComparisonKind = experiment.IsBaseline ? "formal-plan-drift" : "recomputed-baseline",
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
    }

    private static ProfileParameterCandidateDifferenceMetric? CreateProfileParameterDifference(
        string familyKey,
        IReadOnlyDictionary<string, ProcessFamilySnapshot> familyByKey,
        IReadOnlyDictionary<string, CandidateEvaluation> formalEvaluations,
        IReadOnlyDictionary<string, CandidateEvaluation> shadowEvaluations)
    {
        if (!familyByKey.TryGetValue(familyKey, out var family)) return null;
        var formal = formalEvaluations.GetValueOrDefault(familyKey);
        var shadow = shadowEvaluations.GetValueOrDefault(familyKey);
        return new ProfileParameterCandidateDifferenceMetric(
            CalibrationFamilyIdentity.Create(familyKey),
            formal?.IsEligible == true,
            shadow?.IsEligible == true,
            formal?.LegacyIdleScore ?? family.IdleScore,
            shadow?.LegacyIdleScore ?? family.IdleScore,
            formal?.TargetWorkingSetBytes ?? 0,
            shadow?.TargetWorkingSetBytes ?? 0,
            formal?.TotalWorkingSetBytes ?? family.WorkingSetBytes,
            shadow?.TotalWorkingSetBytes ?? family.WorkingSetBytes,
            CountReliableTargetProcesses(family, formal),
            CountReliableTargetProcesses(family, shadow),
            ExclusionReasonNames(formal),
            ExclusionReasonNames(shadow));
    }

    private static int CountReliableTargetProcesses(
        ProcessFamilySnapshot family,
        CandidateEvaluation? evaluation)
    {
        if (evaluation is null) return 0;
        var targetIds = evaluation.TargetProcessIds.ToHashSet();
        return family.Processes.Count(process =>
            targetIds.Contains(process.ProcessId) && process.HasReliableActivitySample);
    }

    private static IReadOnlyList<string> ExclusionReasonNames(CandidateEvaluation? evaluation) =>
        (evaluation?.ExclusionReasons ?? Array.Empty<CandidateExclusionReason>())
        .Distinct()
        .OrderBy(reason => reason)
        .Select(reason => reason.ToString())
        .ToArray();

    private static IReadOnlySet<string> FamilyKeysWithReason(
        IReadOnlyDictionary<string, CandidateEvaluation> evaluations,
        CandidateExclusionReason reason) => evaluations.Values
        .Where(evaluation => evaluation.ExclusionReasons.Contains(reason))
        .Select(evaluation => evaluation.FamilyKey)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlySet<string> ComponentKeysWithReason(
        IReadOnlyDictionary<string, CandidateEvaluation> evaluations,
        IReadOnlyDictionary<string, ProcessFamilySnapshot> familyByKey,
        CandidateExclusionReason reason)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var evaluation in evaluations.Values.Where(
                     evaluation => evaluation.ExclusionReasons.Contains(reason)))
        {
            if (!familyByKey.TryGetValue(evaluation.FamilyKey, out var family)) continue;
            foreach (var process in family.Processes)
                result.Add(ApplicationComponentIdentity.ForProcess(family.Key, process));
        }
        return result;
    }

    private static IReadOnlyDictionary<int, CandidateIdleReadiness> CreateReadinessSnapshot(
        IReadOnlyList<ProcessFamilySnapshot> families,
        IReadOnlyDictionary<string, CandidateEvaluation> evaluations)
    {
        var result = new Dictionary<int, CandidateIdleReadiness>();
        foreach (var family in families)
        {
            var pending = evaluations.GetValueOrDefault(family.Key)?.ExclusionReasons.Contains(
                CandidateExclusionReason.IdleConfirmationPending) == true;
            var samples = pending ? 0 : CandidateIdleTracker.MinimumReliableLowActivitySamples;
            foreach (var process in family.Processes)
            {
                result[process.ProcessId] = new CandidateIdleReadiness(
                    process.ProcessId,
                    samples,
                    samples >= CandidateIdleTracker.MinimumReliableLowActivitySamples);
            }
        }
        return result;
    }

    private static IReadOnlyDictionary<int, DateTimeOffset> CreateCooldownSnapshot(
        IReadOnlyList<ProcessFamilySnapshot> families,
        IReadOnlyDictionary<string, CandidateEvaluation> evaluations,
        TimeSpan cooldown,
        DateTimeOffset now)
    {
        var result = new Dictionary<int, DateTimeOffset>();
        if (cooldown <= TimeSpan.Zero) return result;
        foreach (var family in families)
        {
            var evaluation = evaluations.GetValueOrDefault(family.Key);
            if (evaluation?.ExclusionReasons.Contains(CandidateExclusionReason.ProcessCooldown) != true)
                continue;
            foreach (var processId in evaluation.TargetProcessIds)
                result[processId] = now - TimeSpan.FromTicks(cooldown.Ticks / 2);
        }
        return result;
    }

    private static IReadOnlyList<IdleScoreShadowMetric> CreateIdleScoreShadows(
        OptimizationPlan plan,
        double idleThreshold,
        IReadOnlyDictionary<string, ProcessFamilySnapshot> familyByKey,
        IReadOnlyDictionary<string, ProcessFamilySnapshot> targetFamilyByKey,
        IReadOnlyDictionary<string, double> experimentalScores,
        IReadOnlyDictionary<string, BackgroundActivity>? activity,
        DateTimeOffset recordedAt)
    {
        var selectedFamilyKeys = plan.Candidates
            .Select(candidate => candidate.Family.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shadows = new List<IdleScoreShadowMetric>();
        foreach (var evaluation in plan.CandidateEvaluations)
        {
            if (!familyByKey.TryGetValue(evaluation.FamilyKey, out var family) ||
                !targetFamilyByKey.TryGetValue(evaluation.FamilyKey, out var targetFamily)) continue;

            var experimentalScore = experimentalScores.GetValueOrDefault(evaluation.FamilyKey);
            var legacyMeetsThreshold = evaluation.LegacyIdleScore >= idleThreshold;
            var confidenceMeetsThreshold = evaluation.IdleConfidenceScore >= idleThreshold;
            var experimentalMeetsThreshold = experimentalScore >= idleThreshold;
            var hasTargetProcesses = targetFamily.Processes.Count > 0;
            var hasEligibilityDisagreement = hasTargetProcesses && (
                legacyMeetsThreshold != confidenceMeetsThreshold ||
                legacyMeetsThreshold != experimentalMeetsThreshold);
            var isNearThreshold = hasTargetProcesses && (
                Math.Abs(evaluation.LegacyIdleScore - idleThreshold) <= IdleScoreNearThresholdRange ||
                Math.Abs(evaluation.IdleConfidenceScore - idleThreshold) <= IdleScoreNearThresholdRange ||
                Math.Abs(experimentalScore - idleThreshold) <= IdleScoreNearThresholdRange);
            var samplingReason = hasEligibilityDisagreement
                ? "Disagreement"
                : isNearThreshold
                    ? "NearThreshold"
                    : ShouldIncludeControlSample(evaluation.FamilyKey, recordedAt)
                        ? "ControlSample"
                        : null;
            if (samplingReason is null) continue;

            var reliableProcesses = targetFamily.Processes
                .Where(process => process.HasReliableActivitySample)
                .ToArray();
            var familyReliableProcessCount = family.Processes.Count(process => process.HasReliableActivitySample);
            shadows.Add(new IdleScoreShadowMetric(
                CalibrationFamilyIdentity.Create(evaluation.FamilyKey),
                evaluation.LegacyIdleScore,
                evaluation.IdleConfidenceScore,
                experimentalScore,
                idleThreshold,
                legacyMeetsThreshold,
                confidenceMeetsThreshold,
                experimentalMeetsThreshold,
                evaluation.IsEligible,
                selectedFamilyKeys.Contains(evaluation.FamilyKey),
                Math.Max(0, activity?.GetValueOrDefault(evaluation.FamilyKey)?.IdleFor.TotalSeconds ?? 0),
                reliableProcesses.Length == 0
                    ? 0
                    : reliableProcesses.Max(process => Math.Max(0, process.CpuPercent)),
                reliableProcesses.Length == 0
                    ? 0
                    : reliableProcesses.Max(process => Math.Max(0, process.IoBytesPerSecond)),
                targetFamily.HasForegroundProcess,
                targetFamily.HasVisibleWindow,
                family.WorkingSetBytes,
                family.Processes.Count,
                familyReliableProcessCount,
                evaluation.ExclusionReasons
                    .Distinct()
                    .OrderBy(reason => reason)
                    .Select(reason => reason.ToString())
                    .ToArray())
            {
                TargetWorkingSetBytes = targetFamily.WorkingSetBytes,
                TotalWorkingSetBytes = family.WorkingSetBytes,
                TargetProcessCount = targetFamily.Processes.Count,
                ReliableTargetProcessCount = reliableProcesses.Length,
                SamplingReason = samplingReason,
                FormalThresholdConclusions = ThresholdConclusions(
                    evaluation.LegacyIdleScore,
                    idleThreshold),
                LocalThresholdConclusions = ThresholdConclusions(
                    experimentalScore,
                    idleThreshold),
                ProcessInputs = targetFamily.Processes
                    .Select(process => new IdleScoreProcessInputMetric(
                        Math.Max(0, process.WorkingSetBytes),
                        Math.Max(0, process.CpuPercent),
                        Math.Max(0, process.IoBytesPerSecond),
                        process.IsForeground,
                        process.HasVisibleWindow,
                        process.HasReliableActivitySample,
                        Math.Clamp(process.IdleScore, 0, 100)))
                    .ToArray()
            });
        }

        return shadows;
    }

    public static OptimizationPlan ApplyLongIdleFilter(
        OptimizationPlan plan,
        IReadOnlyDictionary<string, BackgroundActivity> activity,
        TimeSpan minimumIdle,
        int maxApplications)
    {
        var candidates = plan.Candidates
            .Where(candidate =>
                activity.TryGetValue(candidate.Family.Key, out var assessment) &&
                assessment.State == BackgroundActivityState.Idle &&
                assessment.IdleFor >= minimumIdle)
            .Take(maxApplications <= 0 ? int.MaxValue : maxApplications)
            .ToArray();
        return plan with
        {
            ShouldRun = candidates.Length > 0,
            Candidates = candidates,
            Outcome = candidates.Length > 0
                ? OptimizationPlanOutcome.CandidatesFound
                : OptimizationPlanOutcome.NoCandidates
        };
    }

    private static IReadOnlyDictionary<string, bool> ThresholdConclusions(
        double score,
        double baselineThreshold) => new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["-2.5"] = score >= baselineThreshold - 2.5,
        ["baseline"] = score >= baselineThreshold,
        ["+2.5"] = score >= baselineThreshold + 2.5
    };

    private static IReadOnlyDictionary<string, ProcessFamilySnapshot> CreateTargetFamilies(
        OptimizationPlan plan,
        IReadOnlyDictionary<string, ProcessFamilySnapshot> familyByKey)
    {
        var result = new Dictionary<string, ProcessFamilySnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var evaluation in plan.CandidateEvaluations)
        {
            if (!familyByKey.TryGetValue(evaluation.FamilyKey, out var family)) continue;
            var targetProcessIds = evaluation.TargetProcessIds.ToHashSet();
            result[evaluation.FamilyKey] = new ProcessFamilySnapshot(
                family.Key,
                family.DisplayName,
                family.ExecutableDirectory,
                family.Processes
                    .Where(process => targetProcessIds.Contains(process.ProcessId))
                    .ToArray());
        }
        return result;
    }

    internal static bool ShouldIncludeControlSample(string familyKey, DateTimeOffset recordedAt)
    {
        var timeBucket = recordedAt.ToUnixTimeSeconds() / (15 * 60);
        var input = $"{familyKey.Trim().ToLowerInvariant()}|{timeBucket}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var value = (uint)(hash[0] | hash[1] << 8 | hash[2] << 16 | hash[3] << 24);
        return value % ControlSampleDivisor == 0;
    }

    private static ProcessPopulationCalibrationMetric SummarizePopulation(
        IReadOnlyList<ProcessFamilySnapshot> families,
        IReadOnlyDictionary<string, double> experimentalScores)
    {
        var processes = families.SelectMany(family => family.Processes).ToArray();
        var reliable = processes.Where(process => process.HasReliableActivitySample).ToArray();
        return new ProcessPopulationCalibrationMetric(
            families.Count,
            processes.Length,
            reliable.Length,
            processes.Length - reliable.Length,
            BucketCounts(reliable, process => CpuBucket(process.CpuPercent)),
            BucketCounts(reliable, process => IoBucket(process.IoBytesPerSecond)),
            BucketCounts(processes, process => ProcessWorkingSetBucket(process.WorkingSetBytes)),
            BucketCounts(families, family => FamilyWorkingSetBucket(family.WorkingSetBytes)),
            BucketCounts(families, family => ScoreBucket(family.IdleScore)),
            BucketCounts(families, family => ScoreBucket(family.IdleConfidenceScore)),
            BucketCounts(processes, WindowStateBucket))
        {
            ExperimentalIdleScoreBucketCounts = BucketCounts(
                families,
                family => ScoreBucket(experimentalScores.GetValueOrDefault(family.Key)))
        };
    }

    private static IReadOnlyDictionary<string, int> BucketCounts<T>(
        IEnumerable<T> values,
        Func<T, string> bucket) => values
        .GroupBy(bucket, StringComparer.Ordinal)
        .OrderBy(group => group.Key, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    private static string CpuBucket(double value) => value switch
    {
        < 0.5 => "lt-0.5",
        < 2 => "0.5-2",
        < 4 => "2-4",
        < 8 => "4-8",
        < 16 => "8-16",
        < 25 => "16-25",
        _ => "gte-25"
    };

    private static string IoBucket(double value) => value switch
    {
        < 32d * 1024 => "lt-32-kib",
        < 256d * 1024 => "32-256-kib",
        < 1d * 1024 * 1024 => "256-kib-1-mib",
        < 4d * 1024 * 1024 => "1-4-mib",
        < 16d * 1024 * 1024 => "4-16-mib",
        _ => "gte-16-mib"
    };

    private static string ProcessWorkingSetBucket(long value) => value switch
    {
        < 4L * 1024 * 1024 => "lt-4-mib",
        < 8L * 1024 * 1024 => "4-8-mib",
        < 24L * 1024 * 1024 => "8-24-mib",
        < 64L * 1024 * 1024 => "24-64-mib",
        < 256L * 1024 * 1024 => "64-256-mib",
        _ => "gte-256-mib"
    };

    private static string FamilyWorkingSetBucket(long value) => value switch
    {
        < 64L * 1024 * 1024 => "lt-64-mib",
        < 96L * 1024 * 1024 => "64-96-mib",
        < 280L * 1024 * 1024 => "96-280-mib",
        < 512L * 1024 * 1024 => "280-512-mib",
        _ => "gte-512-mib"
    };

    private static string ScoreBucket(double value) => value switch
    {
        < 20 => "lt-20",
        < 45 => "20-45",
        < 65 => "45-65",
        < 80 => "65-80",
        _ => "gte-80"
    };

    private static string WindowStateBucket(ProcessSnapshot process)
    {
        if (process.IsForeground) return "foreground";
        if (process.HasVisibleWindow) return "visible";
        if (process.HasMinimizedWindow) return "minimized";
        return "hidden";
    }

    internal static ulong EffectiveTriggerAvailableBytes(
        MemorySnapshot memory,
        OptimizationSettings settings)
    {
        if (settings.IgnoreMemoryPressureThreshold) return 0;
        if (settings.TriggerAvailablePercent <= 0) return settings.TriggerAvailableBytes;

        var percent = (ulong)Math.Clamp(settings.TriggerAvailablePercent, 1, 95);
        var percentThreshold = memory.TotalPhysicalBytes * percent / 100;
        return settings.TriggerAvailableBytes == 0
            ? percentThreshold
            : Math.Min(settings.TriggerAvailableBytes, percentThreshold);
    }
}

public sealed record SustainedReleaseCalibrationMetric(
    string FamilyId,
    OptimizationRunContext? RunContext,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string EndReason,
    long ReleasedBytes,
    long WorkingSetAfterTrimBytes,
    long? WorkingSetAt120SecondsBytes,
    long EndWorkingSetBytes,
    long MaxWorkingSetBytes,
    long SustainedReleasedBytes,
    long RegrowthBeforeForegroundBytes,
    double? FirstForegroundReturnSeconds,
    int ForegroundSampleCount,
    int SampleCount,
    double? SecondsSinceLastForegroundAtTrim,
    bool HadVisibleWindowAtTrim,
    int ForegroundEntriesLast2HoursAtTrim);

public sealed record ApplicationOutcomeCalibrationMetric(
    OptimizationRunContext RunContext,
    string FamilyId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    double ObservationWindowSeconds,
    long ReleasedBytes,
    long RegainedBytes,
    long RetainedBytes,
    double ReboundPercent,
    bool BackoffTriggered,
    double? TimeToForegroundSeconds)
{
    public long LateWorkingSetBytes { get; init; }
}

public sealed record StableStateObservationCalibrationMetric(
    OptimizationRunContext RunContext,
    string FamilyId,
    string ScopeId,
    string LaunchId,
    DateTimeOffset ObservedAt,
    int ComponentCount,
    long CurrentWorkingSetBytes,
    long PreviousWorkingSetBytes,
    long ConvergenceToleranceBytes,
    bool QualityEligible,
    ApplicationStableCandidateState? StateBefore,
    ApplicationStableCandidateState StateAfter,
    ApplicationStableObservationDecision Decision)
{
    public double ReboundPercent { get; init; }
}

public sealed record MonitoringCalibrationMetric(
    DateTimeOffset RecordedAt,
    double ProcessCaptureMilliseconds,
    double ConfiguredMonitoringIntervalSeconds,
    int ProcessCount,
    int FamilyCount,
    bool AutomaticOptimizationEnabled,
    long AppWorkingSetBytes,
    long AppPrivateMemoryBytes,
    double AppCpuPercent,
    double AppIoBytesPerSecond,
    int AppThreadCount,
    int AppHandleCount,
    bool HasReliableAppCpuSample,
    bool HasReliableAppIoSample)
{
    public long? EnginePrivateWorkingSetBytes { get; init; }
    public AppOverheadSnapshot? EngineOverhead { get; init; }
    public long? InterfacePrivateWorkingSetBytes { get; init; }
    public double RelationshipSnapshotMilliseconds { get; init; }
    public double WindowEnumerationMilliseconds { get; init; }
    public double PathReadMilliseconds { get; init; }
    public double SlowestPathReadMilliseconds { get; init; }
    public int SlowestPathProcessId { get; init; }
    public int MainModuleFallbackCount { get; init; }
    public int PathFailureCount { get; init; }
    public double CpuReadMilliseconds { get; init; }
    public double IoReadMilliseconds { get; init; }
    public double ProcessLoopMilliseconds { get; init; }
    public double OtherMilliseconds { get; init; }
}

public sealed record OptimizationProcessCalibrationMetric(
    OptimizationRunContext RunContext,
    string RunId,
    string BuildId,
    DateTimeOffset RecordedAt,
    string FamilyId,
    int ProcessIndex,
    int ProcessCount,
    bool Success,
    bool Skipped,
    bool SetProcessWorkingSetSucceeded,
    int? SetProcessWorkingSetErrorCode,
    bool EmptyWorkingSetSucceeded,
    int? EmptyWorkingSetErrorCode,
    double IdleConfidenceScore,
    string IdleState,
    double IdleSeconds,
    bool WasForeground,
    bool HadVisibleWindow,
    int SafetyScopeProcessCount,
    long WorkingSetBeforeBytes,
    long WorkingSetAfterBytes,
    uint? PageFaultCountDelta,
    double TotalMilliseconds,
    double OpenProcessMilliseconds,
    double IdentityCheckMilliseconds,
    double RelationshipCheckMilliseconds,
    double SetProcessWorkingSetMilliseconds,
    double EmptyWorkingSetMilliseconds,
    double MeasurementMilliseconds,
    double UiDispatchDelayMilliseconds);

public sealed record OptimizationRunCalibrationMetric(
    OptimizationRunContext RunContext,
    string RunId,
    string BuildId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    bool SnapshotAlreadyRefreshed,
    int CandidateCount,
    int TargetProcessCount,
    int SucceededProcessCount,
    int SkippedProcessCount,
    int FailedProcessCount,
    uint MemoryLoadPercentBefore,
    ulong AvailablePhysicalBytesBefore,
    uint? MemoryLoadPercentAfter,
    ulong? AvailablePhysicalBytesAfter,
    double SnapshotMilliseconds,
    double PlanningMilliseconds,
    double ExecutionMilliseconds,
    double CompletionMilliseconds,
    double MaximumUiDispatchDelayMilliseconds,
    double? AppAverageCpuPercent,
    double? AppPeakCpuPercent,
    ulong? SystemPageFaultCountDelta,
    ulong? SystemPageReadCountDelta,
    ulong? SystemPageReadIoCountDelta);

public sealed record OptimizationResourceSample(
    double AppAverageCpuPercent,
    double AppPeakCpuPercent,
    ulong? SystemPageFaultCountDelta,
    ulong? SystemPageReadCountDelta,
    ulong? SystemPageReadIoCountDelta);

public sealed class OptimizationResourceSampler
{
    private static readonly TimeSpan SamplingInterval = TimeSpan.FromMilliseconds(100);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly long _startedTimestamp = Stopwatch.GetTimestamp();
    private readonly TimeSpan _startedProcessorTime;
    private readonly SystemPagingSnapshot? _pagingBefore;
    private readonly Task _samplingTask;
    private double _peakCpuPercent;

    private OptimizationResourceSampler()
    {
        _startedProcessorTime = _process.TotalProcessorTime;
        _pagingBefore = SystemPagingCounter.TryCapture();
        _samplingTask = SampleAsync(_cancellation.Token);
    }

    public static OptimizationResourceSampler Start() => new();

    public async Task<OptimizationResourceSample> StopAsync()
    {
        _cancellation.Cancel();
        try { await _samplingTask.ConfigureAwait(false); }
        catch (OperationCanceledException) { }

        var elapsed = Stopwatch.GetElapsedTime(_startedTimestamp);
        _process.Refresh();
        var processorTime = _process.TotalProcessorTime - _startedProcessorTime;
        var averageCpu = CpuPercent(processorTime, elapsed);
        var pagingAfter = SystemPagingCounter.TryCapture();
        var result = new OptimizationResourceSample(
            averageCpu,
            _peakCpuPercent,
            CounterDelta(_pagingBefore?.PageFaultCount, pagingAfter?.PageFaultCount),
            CounterDelta(_pagingBefore?.PageReadCount, pagingAfter?.PageReadCount),
            CounterDelta(_pagingBefore?.PageReadIoCount, pagingAfter?.PageReadIoCount));
        _process.Dispose();
        _cancellation.Dispose();
        return result;
    }

    private async Task SampleAsync(CancellationToken cancellationToken)
    {
        var previousTimestamp = _startedTimestamp;
        var previousProcessorTime = _startedProcessorTime;
        while (true)
        {
            await Task.Delay(SamplingInterval, cancellationToken).ConfigureAwait(false);
            var timestamp = Stopwatch.GetTimestamp();
            _process.Refresh();
            var processorTime = _process.TotalProcessorTime;
            var cpu = CpuPercent(
                processorTime - previousProcessorTime,
                Stopwatch.GetElapsedTime(previousTimestamp, timestamp));
            _peakCpuPercent = Math.Max(_peakCpuPercent, cpu);
            previousTimestamp = timestamp;
            previousProcessorTime = processorTime;
        }
    }

    private static double CpuPercent(TimeSpan processorTime, TimeSpan elapsed) =>
        elapsed <= TimeSpan.Zero
            ? 0
            : Math.Clamp(
                processorTime.TotalMilliseconds / elapsed.TotalMilliseconds /
                Math.Max(1, Environment.ProcessorCount) * 100,
                0,
                100);

    private static ulong? CounterDelta(uint? before, uint? after)
    {
        if (!before.HasValue || !after.HasValue) return null;
        return after.Value >= before.Value
            ? after.Value - before.Value
            : (ulong)uint.MaxValue + 1 + after.Value - before.Value;
    }
}

public readonly record struct SystemPagingSnapshot(
    uint PageFaultCount,
    uint PageReadCount,
    uint PageReadIoCount);

public static class SystemPagingCounter
{
    private const int SystemPerformanceInformation = 2;
    private const int BufferSize = 1024;
    private const int PageFaultCountOffset = 60;
    private const int PageReadCountOffset = 80;
    private const int PageReadIoCountOffset = 84;

    public static SystemPagingSnapshot? TryCapture()
    {
        var buffer = Marshal.AllocHGlobal(BufferSize);
        try
        {
            if (NtQuerySystemInformation(
                    SystemPerformanceInformation,
                    buffer,
                    BufferSize,
                    out _) != 0)
            {
                return null;
            }

            return new SystemPagingSnapshot(
                unchecked((uint)Marshal.ReadInt32(buffer, PageFaultCountOffset)),
                unchecked((uint)Marshal.ReadInt32(buffer, PageReadCountOffset)),
                unchecked((uint)Marshal.ReadInt32(buffer, PageReadIoCountOffset)));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength,
        out int returnLength);
}

public sealed record ResponsivenessStallCalibrationMetric(
    DateTimeOffset RecordedAt,
    string BuildId,
    string Source,
    double DelayMilliseconds,
    bool OptimizationRunning,
    string? RunId);

public sealed record LargeMemoryOpportunityCalibrationMetric(
    OptimizationRunContext RunContext,
    DateTimeOffset RecordedAt,
    ulong TotalPhysicalBytes,
    ulong AvailablePhysicalBytes,
    uint MemoryLoadPercent,
    int EvaluatedFamilyCount,
    int EligibleFamilyCount,
    long PotentialReleaseBytes,
    IReadOnlyDictionary<string, int> ExclusionReasonCounts);

public static class LargeMemoryOpportunityPolicy
{
    public const ulong MinimumTotalPhysicalBytes = 30UL * 1024 * 1024 * 1024;
    public const uint MaximumMemoryLoadPercentExclusive = 50;
    public static readonly TimeSpan MinimumObservationInterval = TimeSpan.FromMinutes(10);

    public static bool ShouldObserve(
        MemorySnapshot memory,
        OptimizationPlanOutcome outcome,
        DateTimeOffset? lastObservedAt,
        DateTimeOffset now) =>
        outcome == OptimizationPlanOutcome.LowMemoryPressure &&
        memory.TotalPhysicalBytes >= MinimumTotalPhysicalBytes &&
        memory.LoadPercent < MaximumMemoryLoadPercentExclusive &&
        (!lastObservedAt.HasValue || now - lastObservedAt.Value >= MinimumObservationInterval);

    public static LargeMemoryOpportunityCalibrationMetric CreateMetric(
        OptimizationRunContext runContext,
        DateTimeOffset recordedAt,
        MemorySnapshot memory,
        OptimizationPlan shadowPlan)
    {
        var evaluated = shadowPlan.CandidateEvaluations.Count;
        var eligible = shadowPlan.CandidateEvaluations.Count(candidate => candidate.IsEligible);
        var reasons = shadowPlan.CandidateEvaluations
            .SelectMany(candidate => candidate.ExclusionReasons.Distinct())
            .GroupBy(reason => reason)
            .OrderBy(group => group.Key)
            .ToDictionary(group => group.Key.ToString(), group => group.Count(), StringComparer.Ordinal);
        return new LargeMemoryOpportunityCalibrationMetric(
            runContext,
            recordedAt,
            memory.TotalPhysicalBytes,
            memory.AvailablePhysicalBytes,
            memory.LoadPercent,
            evaluated,
            eligible,
            shadowPlan.Candidates.Sum(candidate => candidate.PotentialReleaseBytes),
            reasons);
    }
}

public sealed class CalibrationMetricsStore
{
    private const int SchemaVersion = 10;
    private const long MaximumBytes = 64L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = StorageJsonContext.Default.Options;
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private long _sequence;

    public CalibrationMetricsStore(string? path = null)
    {
        _path = path ?? AppDataPaths.CalibrationMetricsFile;
    }

    public string MetricsFile => _path;

    public void AppendCandidatePlan(CandidatePlanCalibrationMetric metric) =>
        Append("candidate-plan", metric);

    public void AppendSustainedRelease(SustainedReleaseOutcome outcome) =>
        Append("sustained-release", new SustainedReleaseCalibrationMetric(
            CalibrationFamilyIdentity.Create(outcome.FamilyKey),
            outcome.RunContext,
            outcome.StartedAt,
            outcome.EndedAt,
            outcome.EndReason.ToString(),
            outcome.ReleasedBytes,
            outcome.WorkingSetAfterTrimBytes,
            outcome.WorkingSetAt120SecondsBytes,
            outcome.EndWorkingSetBytes,
            outcome.MaxWorkingSetBytes,
            outcome.SustainedReleasedBytes,
            outcome.RegrowthBeforeForegroundBytes,
            outcome.FirstForegroundReturnSeconds,
            outcome.ForegroundSampleCount,
            outcome.SampleCount,
            outcome.SecondsSinceLastForegroundAtTrim,
            outcome.HadVisibleWindowAtTrim,
            outcome.ForegroundEntriesLast2HoursAtTrim));

    public void AppendApplicationOutcome(ApplicationReboundOutcome outcome)
    {
        if (outcome.RunContext is null) return;
        Append("application-outcome", new ApplicationOutcomeCalibrationMetric(
            outcome.RunContext,
            CalibrationFamilyIdentity.Create(outcome.FamilyKey),
            outcome.StartedAt,
            outcome.CompletedAt,
            outcome.ObservationWindowSeconds,
            outcome.ReleasedBytes,
            outcome.RegainedBytes,
            outcome.RetainedBytes,
            outcome.ReboundPercent,
            outcome.BackoffTriggered,
            outcome.TimeToForeground?.TotalSeconds)
        {
            LateWorkingSetBytes = Math.Max(0, outcome.LateWorkingSetBytes)
        });
    }

    public void AppendStableStateObservation(ApplicationStableObservation observation)
    {
        if (observation.RunContext is null) return;
        Append("stable-state-observation", new StableStateObservationCalibrationMetric(
            observation.RunContext,
            CalibrationFamilyIdentity.Create(observation.FamilyKey),
            CalibrationFamilyIdentity.Create(observation.ScopeKey),
            string.IsNullOrWhiteSpace(observation.LaunchSignature)
                ? string.Empty
                : CalibrationFamilyIdentity.Create(observation.LaunchSignature),
            observation.ObservedAt,
            observation.ComponentCount,
            observation.CurrentWorkingSetBytes,
            observation.PreviousWorkingSetBytes,
            observation.ConvergenceToleranceBytes,
            observation.QualityEligible,
            observation.StateBefore,
            observation.StateAfter,
            observation.Decision)
        {
            ReboundPercent = observation.ReboundPercent
        });
    }

    public void AppendMonitoring(MonitoringCalibrationMetric metric) =>
        Append("monitoring", metric);

    public void AppendCandidateTransition(
        string familyKey,
        CandidateTransitionCalibrationMetric metric) =>
        Append("candidate-transition", metric with { FamilyId = CalibrationFamilyIdentity.Create(familyKey) });

    public void AppendProcessIoSample(
        string familyKey,
        ProcessIoCalibrationMetric metric) =>
        Append("process-io-sample", metric with { FamilyId = CalibrationFamilyIdentity.Create(familyKey) });

    public void AppendProcessCpuSample(
        string familyKey,
        ProcessCpuCalibrationMetric metric) =>
        Append("process-cpu-sample", metric with { FamilyId = CalibrationFamilyIdentity.Create(familyKey) });

    public void AppendOptimizationProcess(
        string familyKey,
        OptimizationProcessCalibrationMetric metric) =>
        Append("optimization-process", metric with { FamilyId = CalibrationFamilyIdentity.Create(familyKey) });

    public void AppendOptimizationRun(OptimizationRunCalibrationMetric metric) =>
        Append("optimization-run", metric);

    public void AppendResponsivenessStall(ResponsivenessStallCalibrationMetric metric) =>
        Append("responsiveness-stall", metric);

    public void AppendLargeMemoryOpportunity(LargeMemoryOpportunityCalibrationMetric metric) =>
        Append("large-memory-opportunity", metric);

    public void Delete()
    {
        lock (_gate)
        {
            if (File.Exists(_path)) File.Delete(_path);
            var previousPath = _path + ".previous";
            if (File.Exists(previousPath)) File.Delete(previousPath);
        }
    }

    private void Append(string kind, object payload)
    {
        lock (_gate)
        {
            var directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            if (File.Exists(_path) && new FileInfo(_path).Length >= MaximumBytes)
                File.Move(_path, _path + ".previous", true);
            var envelope = new CalibrationMetricEnvelope(
                    SchemaVersion,
                    _sessionId,
                    ++_sequence,
                    DateTimeOffset.UtcNow,
                    kind,
                    payload);
            // The original string serializer failed before opening the append file.
            // Validate with the same generated converters without retaining a whole line.
            StreamingJson.Write(Stream.Null, envelope, JsonOptions);
            using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
            StreamingJson.Write(stream, envelope, JsonOptions);
            stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
        }
    }

    internal sealed record CalibrationMetricEnvelope(
        int SchemaVersion,
        string SessionId,
        long Sequence,
        DateTimeOffset WrittenAtUtc,
        string Kind,
        object Payload);
}

internal static class CalibrationFamilyIdentity
{
    public static string Create(string familyKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(familyKey.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes.AsSpan(0, 12));
    }
}

public static class SelectedApplicationOptimizationPolicy
{
    public static OptimizationSettings Apply(OptimizationSettings settings) => settings with
    {
        MaxApplications = 0,
        MinimumFamilyWorkingSetBytes = 0,
        MinimumProcessWorkingSetBytes = 0,
        MinimumIdleScore = 0,
        ProcessCooldown = TimeSpan.Zero,
        VisibleWindowIdleDelay = TimeSpan.Zero,
        QuickCandidateSelection = false
    };
}

public static class MonitoringIntervalPolicy
{
    public static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(15);

    public static TimeSpan Resolve(bool automaticOptimizationEnabled, bool reboundTrackingActive) =>
        automaticOptimizationEnabled || reboundTrackingActive ? ActiveInterval : IdleInterval;
}

public static class OptimizationResultAttributionPolicy
{
    public static bool CanAttributeSystemMemoryChange(int successfulRequestCount) =>
        successfulRequestCount > 0;
}
