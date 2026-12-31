using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

public enum LearningAction { ClearAll, RemoveLegacy, RemoveFamilies, ResetStableAnchor, DismissSuggestions }
public enum StateResultCode { Success, NoChange, InvalidRequest, InProgress, Failed }
public sealed record LearningCommand(LearningAction Action, string[]? Keys = null);
public sealed record StateCommandResult(StateResultCode Code, int Removed = 0, string? Error = null, int FamiliesRemoved = 0);
public sealed record LearningData(ApplicationBenefitLearningRecord[] Records,
    ApplicationStableLearningRecord[] FamilyStableRecords, string[] DismissedSuggestionIds,
    NaturalStableScopeRequest[] ScopeRequests, ApplicationStableCandidateStatus[] CandidateStatuses);
// These samples describe the UI process. Only the host owns their shared calibration file.
public sealed record UiCalibrationCommand(ResponsivenessStallCalibrationMetric? Stall = null,
    MonitoringCalibrationMetric? Monitoring = null);

public sealed class RuleDisplayState
{
    public string Id { get; init; } = "";
    public DateTimeOffset? LastExecutionAt { get; init; }
    public long LastReleasedBytes { get; init; }
    public long? LastRetainedBytes { get; init; }
    public string? LastSkippedReason { get; init; }
    public string? LastSkippedReasonCode { get; init; }
    public string[]? LastSkippedReasonArguments { get; init; }
    public string NextCheckKey { get; init; } = "ApplicationRuleNextRefresh";
    public DateTimeOffset? NextCheckAt { get; init; }
}

public sealed record ReboundData(ReboundHistoryRun[] Runs, ApplicationReboundDetail[] Details,
    bool Tracking, TimeSpan Elapsed, bool HasResult, double RatePercent);

public sealed record ReboundRateCommand(MemorySnapshot Memory, DateTimeOffset At);
public sealed record ReboundRateResult(bool HasResult, double RatePercent);

public enum UiLogLevel { Info, Warning, Error }
public sealed record UiLogCommand(UiLogLevel Level, string Message, string? ExceptionType = null, string? ExceptionMessage = null);

/// <summary>One system-clean item on the health page. Current: what is there now, null when unknown beforehand.</summary>
public sealed record SystemCleanStatus(SystemCleanItems Item, long? Current, SystemCleanDecision Decision, DateTimeOffset? CooldownEnd,
    DateTimeOffset? LastRunAt, bool LastFailed, long? LastBytes, long? RetainedBytes, long DayBytes, int DayCount,
    long[] Recent);

public sealed record HealthSampleData(DateTimeOffset At, long SelfPrivateWorkingSetBytes, MemoryComposition? Composition);
