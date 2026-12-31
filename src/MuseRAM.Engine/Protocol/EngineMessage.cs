using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

public enum EngineMessageKind { Hello, Snapshot, Event, Request, Response, ProcessSnapshot }
public enum EngineRequestKind { GetCoreSnapshot, Optimize, GlobalReclaim, SetProcessSubscription, RefreshPreview, AcquireBusyLease, ReleaseBusyLease, PrepareDeepRelease, ExecuteDeepRelease, CompleteDeepRelease, CheckFreeze, Freeze, Thaw, ThawAll, UpdateSettings, SetStartWithWindows, ReplaceSettings, GetLongIdleStatus, SynchronizeStartupRegistration, ChangeLearning, ClearDiagnosticData, ClearHealthData, GetLearning, GetHealthHours, GetActivityHistory, AddActivityHistory, RecordUiCalibration, GetRuleStates, GetReboundData, ObserveReboundRate, WriteUiLog, SetHealthWindowVisible, RefreshObservation, SampleMemory, ForegroundProcessChanged, SessionEnding, SetWindowVisible, TransferConfiguration, ExitEngine, ShowNotification, InterfaceReady, InterfaceOpened, OpenInterface, FlyoutHidden, InstallUpdate, GetRecentLog, GetSystemClean }
public enum EngineResponseStatus { Success, Timeout, ChannelClosed, ProtocolMismatch, InvalidMessage }
public enum EngineSnapshotReason { Connected, Observation, MemorySample, Optimization, OptimizationCompleted, StateChanged }
public enum EngineEventKind { ConnectionClosing, RunStarted, RunCompleted, Status, Plan, ResultFallback, Metric, Result, ApplicationReboundSummary, HistoryAdded, Thawed, BenefitLearningChanged, RuleStatesChanged, ReboundHistoryChanged, HealthStored, HealthSampled, ActivateInterface, ContinueOptimization, ToggleFlyout }

public sealed class EngineMessage
{
    public const int CurrentProtocolVersion = 1;
    public int ProtocolVersion { get; init; } = CurrentProtocolVersion;
    public static string DefaultBuildId { get; } = BuildIdentity.Current;
    public string BuildId { get; init; } = DefaultBuildId;
    public EngineMessageKind Kind { get; init; }
    public long? RequestId { get; init; }
    public long Revision { get; init; }
    public EngineHello? Hello { get; init; }
    public EngineCoreSnapshot? Snapshot { get; init; }
    public EngineProcessSnapshot? ProcessSnapshot { get; init; }
    public EngineEvent? Event { get; init; }
    public EngineRequest? Request { get; init; }
    public EngineResponse? Response { get; init; }
}

public sealed record EngineNotification(string Title, string Message, bool Warning = false, bool Error = false);

public sealed record EngineHello(EngineResponseStatus Status = EngineResponseStatus.Success);
public sealed record EngineEvent(EngineEventKind Code, string? Detail = null,
    EngineTextArgument[]? Arguments = null, EnginePlanSummary? Plan = null,
    long? Bytes = null, EngineOptimizationResult? Result = null,
    string? RunId = null, EngineRunResultCode? RunResult = null, EngineThawed? Thawed = null, HealthSampleData? HealthSample = null, InterfaceOpenRequest? InterfaceOpen = null);
public sealed record EngineRequest(EngineRequestKind Command, OptimizeCommand? Optimize = null, ProcessSubscription? ProcessSubscription = null, bool RecordPreviewTransitions = true, BusyLeaseRequest? BusyLease = null, string? LeaseId = null,
    ExecuteDeepReleaseCommand? DeepRelease = null, bool Force = false, EngineApplicationIdentity? Identity = null,
    UpdateSettingsCommand? SettingsUpdate = null, bool? StartWithWindows = null, ReplaceSettingsCommand? SettingsReplacement = null, LearningCommand? Learning = null, DateTimeOffset? QueryTime = null,
    ActivityHistoryEntry? HistoryEntry = null, string? HistoryLogText = null, UiCalibrationCommand? UiCalibration = null, bool IncludeGlobalReclaim = false, ReboundRateCommand? ReboundRate = null, UiLogCommand? UiLog = null, bool? HealthWindowVisible = null, int? ProcessId = null, bool WaitForRefresh = false, bool? WindowVisible = null, ConfigTransferCommand? ConfigTransfer = null, EngineNotification? Notification = null, InterfaceOpenReport? InterfaceOpen = null, string? StagedExecutable = null);
public sealed record EngineResponse(EngineResponseStatus Status, EngineCoreSnapshot? Snapshot = null, EngineRunResult? Run = null, EngineProcessSnapshot? ProcessSnapshot = null, BusyLeaseResult? BusyLease = null,
    DeepReleaseResult? DeepRelease = null, EngineFreezeResult? Freeze = null, SettingsCommandResult? SettingsResult = null, LongIdleStatusResult? LongIdleStatus = null, StateCommandResult? StateResult = null,
    LearningData? Learning = null, HealthHour[]? HealthHours = null, ActivityHistoryEntry[]? History = null, RuleDisplayState[]? Rules = null, ReboundData? Rebound = null, ReboundRateResult? Rate = null, ConfigTransferResult? ConfigTransfer = null, string[]? RecentLog = null, SystemCleanStatus[]? SystemClean = null);
public sealed record EngineOptimizationResult(long WorkingSetReductionBytes, long NetAvailableBytes);

public sealed class EngineCoreSnapshot
{
    public DateTimeOffset SampledAt { get; init; }
    public long Revision { get; init; }
    public long EnginePrivateWorkingSetBytes { get; init; }
    public AppOverheadSnapshot? EngineOverhead { get; init; }
    public EngineSnapshotReason Reason { get; init; }
    public ulong AvailablePhysicalBytes { get; init; }
    public ulong UsedPhysicalBytes { get; init; }
    public ulong TotalPhysicalBytes { get; init; }
    public uint LoadPercent { get; init; }
    public ulong CommittedBytes { get; init; }
    public ulong CommitLimitBytes { get; init; }
    public double CommitLoadPercent { get; init; }
    public bool IsBusy { get; init; }
    public string? ActiveOptimizationRunId { get; init; }
    public TimeSpan SessionUptime { get; init; }
    public TimeSpan MonitoringInterval { get; init; }
    public EngineOptimizationResult? LastResult { get; init; }
    public string LastResultFallbackKey { get; init; } = "RuntimeNotRun";
    public long? RecentTrimBytes { get; init; }
    public long? RecentNetGainBytes { get; init; }
    public long CumulativeTrimBytes { get; init; }
    public long CumulativeNetGainBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LocalSettings? Settings { get; set; }
    public long SettingsRevision { get; init; }
    public string? SettingsLoadError { get; init; }
    public bool SettingsMigrated { get; init; }
    public bool SettingsWriteAvailable { get; init; }
    public string? StartupRegistrationError { get; init; }
    public bool ScheduledOptimizationUnavailable { get; init; }
    public bool CanRunUnattendedOptimization { get; init; }
    public DateTimeOffset ScheduledOptimizationAnchor { get; init; }
    public DateTimeOffset GlobalReclaimIntervalAnchor { get; init; }
    public bool GlobalReclaimStartupDelayCompleted { get; init; }
    public DateTimeOffset LastSuccessfulOptimizationAt { get; init; }
    public DateTimeOffset? LastLongIdleEvaluationAt { get; init; }
    public int MemoryCapCount { get; init; }
    public string? BenefitLearningLoadError { get; init; }
    public bool BenefitLearningMigrated { get; init; }
    public double CaptureDurationMilliseconds { get; init; }
    public ProcessCaptureDiagnostics CaptureDiagnostics { get; init; }
    /// <summary>Newer version found by the engine's automatic check; null when none or not checked.</summary>
    public UpdateAsset? AvailableUpdate { get; init; }
    public DateTimeOffset EngineStartedAt { get; init; }
    public int FrozenCount { get; init; }
}

// Stopwatch timestamps are Windows QPC values: a common monotonic clock across both processes.
public sealed record TrayAnchor(int X, int Y);
public static class InterfaceOpenTriggers
{
    /// <summary>Tray menu "update available": the window opens with the update dialog.</summary>
    public const string Update = "Update";
}
public sealed record InterfaceOpenRequest(long Id, string Trigger, bool Flyout, long TriggeredAt, TrayAnchor? Anchor = null);
public sealed record InterfaceOpenReport(long Id, long ConnectedAt, long WindowCreatedAt, long FirstFrameAt, long ProcessStartedAt = 0,
    InterfaceConstructionTiming? Construction = null, InterfaceStartupTiming? Startup = null);
public sealed record InterfaceConstructionTiming(long XamlTicks, long LanguageTicks, long ThemeTicks, long RestTicks);
public sealed record InterfaceStartupTiming(long AppResourcesAt, long PipeConnectedAt, long HandshakeAt, long FirstSnapshotAt);
