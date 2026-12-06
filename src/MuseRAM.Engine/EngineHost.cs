using System.Diagnostics;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private readonly MemoryStatusService _memoryStatus = new();
    private readonly ProcessSampler _processSampler = new();
    private readonly OptimizationPlanner _planner = new();
    private readonly OptimizationReboundTracker _reboundTracker = new();
    private readonly ApplicationReboundDetailTracker _applicationReboundDetailTracker = new();
    private readonly ApplicationReboundDetailTracker _globalReclaimDetailTracker = new();
    private readonly ApplicationReboundBackoffTracker _applicationBackoffTracker;
    private readonly ApplicationOptimizationRuleRuntime _applicationRuleRuntime = new();
    private readonly Dictionary<ApplicationRuleOutcomeAttributionKey, HashSet<ApplicationRuleTargetReference>>
        _applicationRuleOutcomeAttributions = new();
    private readonly BackgroundActivityTracker _activityTracker = new(resetIdleOnBackgroundActivity: false);
    private readonly BackgroundActivityTracker _strictActivityTracker = new();
    private readonly CandidateIdleTracker _candidateIdleTracker = new();
    private readonly LocalSettingsStore _settingsStore = new();
    private readonly ActivityHistoryStore _historyStore = new();
    private readonly List<ActivityHistoryEntry> _activityHistory = new();
    private readonly BenefitLearningStore _benefitLearningStore = new();
    private readonly HashSet<string> _dismissedSuggestionIds;
    private readonly CalibrationMetricsStore _calibrationMetricsStore = new();
    private readonly RuntimeProgressStore _runtimeProgressStore = new();
    private readonly ReboundHistoryStore _reboundHistoryStore = new();
    private readonly ProcessIoCalibrationTracker _processIoCalibrationTracker = new();
    private readonly SustainedReleaseTracker _sustainedReleaseTracker = new();
    private readonly ReleasePacingPolicy _releasePacingPolicy = new();
    private readonly TaskActivityTracker _taskActivityTracker = new();
    private readonly ProcessCpuCalibrationTracker _processCpuCalibrationTracker = new();
    private readonly ActivityThresholdShadowTracker _activityThresholdShadowTracker = new();
    private readonly DiagnosticLog _diagnosticLog;
    private IReadOnlyList<ApplicationOptimizationRuleTargetProgress> _pendingApplicationRuleProgress =
        Array.Empty<ApplicationOptimizationRuleTargetProgress>();
    private readonly object _calibrationWriteQueueGate = new();
    private readonly Dictionary<int, DateTimeOffset> _lastTrimTimes = new();
    private readonly Dictionary<int, long> _lastTrimProcessStartTimes = new();
    private LocalSettings _settings;
    private IReadOnlyList<ProcessFamilySnapshot> _families = Array.Empty<ProcessFamilySnapshot>();
    private IReadOnlyDictionary<string, BackgroundActivity> _activity =
        new Dictionary<string, BackgroundActivity>();
    private IReadOnlyDictionary<string, BackgroundActivity> _strictActivity =
        new Dictionary<string, BackgroundActivity>();
    private IReadOnlyDictionary<int, CandidateIdleReadiness> _candidateIdleReadiness =
        new Dictionary<int, CandidateIdleReadiness>();
    private IReadOnlyList<ActivityThresholdShadowState> _activityThresholdShadowStates =
        Array.Empty<ActivityThresholdShadowState>();
    private MemorySnapshot _currentMemory;
    private DateTimeOffset? _lastRuntimeProgressSaveAt;
    private TimeSpan _lastProcessCaptureDuration;
    private ProcessCaptureDiagnostics _lastProcessCaptureDiagnostics;
    private Task _calibrationWriteQueue = Task.CompletedTask;
    private int _calibrationWriteGeneration;
    private int _diagnosticClearInProgress;
    private List<RuntimeActivityProgress> _pendingRuntimeActivities = new();
    private List<RuntimeTrimProgress> _pendingRuntimeTrimHistory = new();
    private readonly List<ReboundHistoryRun> _reboundRunHistory = new();
    private readonly Dictionary<string, ApplicationOptimizationRuleExecutionState> _applicationRuleStates =
        new(StringComparer.OrdinalIgnoreCase);
    private OptimizationRunKind _pendingReboundRunKind;
    private int _nextReboundRunSequence;
    private int? _activeReboundRunSequence;
    private int? _activeGlobalReclaimRunSequence;
    private DateTimeOffset? _lastReboundHistorySaveAt;
    private readonly HashSet<string> _firstBootAnchorExceededScopeKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _firstBootAnchorPendingLaunchesByScope =
        new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _scheduledOptimizationAnchor = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastSuccessfulOptimizationAt = DateTimeOffset.UtcNow;
    private DateTimeOffset? _automaticOptimizationSafetyAnchor;
    private long _cumulativeTrimBytes;
    private long _cumulativeNetGainBytes;
    private long? _recentTrimBytes;
    private long? _recentNetGainBytes;
    private readonly FrozenProcessStore _frozenProcessStore = new();
    private readonly MemoryCapStore _memoryCapStore = new();
    private IEngineSubsystemHooks? _subsystemHooks;

    public void AttachSubsystemHooks(IEngineSubsystemHooks hooks) => _subsystemHooks = hooks;

    private readonly string _currentAppVersion;
    private readonly Func<IReadOnlyList<ProcessSnapshot>>? _captureProcesses;

    internal EngineHost(
        string currentAppVersion,
        string dataDirectory,
        Func<IReadOnlyList<ProcessSnapshot>> captureProcesses)
        : this(currentAppVersion, dataDirectory)
    {
        _captureProcesses = captureProcesses;
    }

    internal EngineHost(string currentAppVersion, string dataDirectory, IWorkingSetLimiter limiter)
        : this(currentAppVersion, dataDirectory, () => Array.Empty<ProcessSnapshot>())
    {
        _memoryCaps = new BackgroundMemoryCapController(limiter);
    }

    public EngineHost(string currentAppVersion, string? dataDirectory = null)
    {
        _currentAppVersion = currentAppVersion;
        if (dataDirectory is not null)
        {
            _healthStore = new HealthDataStore(System.IO.Path.Combine(dataDirectory, "health"));
            _frozenProcessStore = new FrozenProcessStore(dataDirectory);
            _memoryCapStore = new MemoryCapStore(dataDirectory);
            _settingsStore = new LocalSettingsStore(System.IO.Path.Combine(dataDirectory, "settings.json"));
            _historyStore = new ActivityHistoryStore(System.IO.Path.Combine(dataDirectory, "history.json"));
            _benefitLearningStore = new BenefitLearningStore(System.IO.Path.Combine(dataDirectory, "benefit-learning.json"));
            _calibrationMetricsStore = new CalibrationMetricsStore(System.IO.Path.Combine(dataDirectory, "calibration.jsonl"));
            _runtimeProgressStore = new RuntimeProgressStore(System.IO.Path.Combine(dataDirectory, "runtime-progress.json"));
            _reboundHistoryStore = new ReboundHistoryStore(System.IO.Path.Combine(dataDirectory, "rebound-history.json"));
        }
        SettingsLoad = _settingsStore.LoadWithStatus();
        BenefitLearningLoad = _benefitLearningStore.LoadWithStatus();
        _dismissedSuggestionIds = BenefitLearningLoad.DismissedSuggestionIds
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _settings = SettingsLoad.Settings;
        _settingsWriteAvailable = SettingsLoad.ErrorMessage is null;
        _diagnosticLog = new DiagnosticLog(
            path: dataDirectory is null ? null : System.IO.Path.Combine(dataDirectory, "diagnostic.log"),
            isEnabled: () => _settings.DiagnosticDataCollectionEnabled);
        _applicationBackoffTracker = new ApplicationReboundBackoffTracker(
            BenefitLearningLoad.Records,
            DateTimeOffset.UtcNow,
            BenefitLearningLoad.FamilyStableRecords);
    }

    internal FrozenProcessStore FrozenProcessStore => _frozenProcessStore;
    internal MemoryCapStore MemoryCapStore => _memoryCapStore;

    internal LocalSettingsLoadResult SettingsLoad { get; }
    internal BenefitLearningLoadResult BenefitLearningLoad { get; }
    internal ref int CalibrationWriteGenerationReference() => ref _calibrationWriteGeneration;
    internal ref int DiagnosticClearInProgressReference() => ref _diagnosticClearInProgress;

    internal MemoryStatusService MemoryStatus => _memoryStatus;
    internal ProcessSampler ProcessSampler => _processSampler;
    internal OptimizationPlanner Planner => _planner;
    internal OptimizationReboundTracker ReboundTracker => _reboundTracker;
    internal ApplicationReboundDetailTracker ApplicationReboundDetailTracker => _applicationReboundDetailTracker;
    internal ApplicationReboundDetailTracker GlobalReclaimDetailTracker => _globalReclaimDetailTracker;
    internal ApplicationReboundBackoffTracker ApplicationBackoffTracker => _applicationBackoffTracker;
    internal ApplicationOptimizationRuleRuntime ApplicationRuleRuntime => _applicationRuleRuntime;
    internal Dictionary<ApplicationRuleOutcomeAttributionKey, HashSet<ApplicationRuleTargetReference>> ApplicationRuleOutcomeAttributions => _applicationRuleOutcomeAttributions;
    internal BackgroundActivityTracker ActivityTracker => _activityTracker;
    internal BackgroundActivityTracker StrictActivityTracker => _strictActivityTracker;
    internal CandidateIdleTracker CandidateIdleTracker => _candidateIdleTracker;
    internal LocalSettingsStore SettingsStore => _settingsStore;
    internal ActivityHistoryStore HistoryStore => _historyStore;
    internal List<ActivityHistoryEntry> ActivityHistory => _activityHistory;
    internal BenefitLearningStore BenefitLearningStore => _benefitLearningStore;
    internal HashSet<string> DismissedSuggestionIds => _dismissedSuggestionIds;
    internal CalibrationMetricsStore CalibrationMetricsStore => _calibrationMetricsStore;
    internal RuntimeProgressStore RuntimeProgressStore => _runtimeProgressStore;
    internal ReboundHistoryStore ReboundHistoryStore => _reboundHistoryStore;
    internal ProcessIoCalibrationTracker ProcessIoCalibrationTracker => _processIoCalibrationTracker;
    internal SustainedReleaseTracker SustainedReleaseTracker => _sustainedReleaseTracker;
    internal ReleasePacingPolicy ReleasePacingPolicy => _releasePacingPolicy;
    internal TaskActivityTracker TaskActivityTracker => _taskActivityTracker;
    internal ProcessCpuCalibrationTracker ProcessCpuCalibrationTracker => _processCpuCalibrationTracker;
    internal ActivityThresholdShadowTracker ActivityThresholdShadowTracker => _activityThresholdShadowTracker;
    internal DiagnosticLog DiagnosticLog => _diagnosticLog;
    internal IReadOnlyList<ApplicationOptimizationRuleTargetProgress> PendingApplicationRuleProgress { get => _pendingApplicationRuleProgress; set => _pendingApplicationRuleProgress = value; }
    internal object CalibrationWriteQueueGate => _calibrationWriteQueueGate;
    internal Dictionary<int, DateTimeOffset> LastTrimTimes => _lastTrimTimes;
    internal Dictionary<int, long> LastTrimProcessStartTimes => _lastTrimProcessStartTimes;
    public LocalSettings Settings
    {
        get => _settings;
        set
        {
            _settings = value;
            NotifyCoreSnapshot(Protocol.EngineSnapshotReason.StateChanged);
        }
    }
    internal IReadOnlyList<ProcessFamilySnapshot> Families { get => _families; set => _families = value; }
    internal IReadOnlyDictionary<string, BackgroundActivity> Activity { get => _activity; set => _activity = value; }
    internal IReadOnlyDictionary<string, BackgroundActivity> StrictActivity { get => _strictActivity; set => _strictActivity = value; }
    internal IReadOnlyDictionary<int, CandidateIdleReadiness> CandidateIdleReadiness { get => _candidateIdleReadiness; set => _candidateIdleReadiness = value; }
    internal IReadOnlyList<ActivityThresholdShadowState> ActivityThresholdShadowStates { get => _activityThresholdShadowStates; set => _activityThresholdShadowStates = value; }
    internal MemorySnapshot CurrentMemory { get => _currentMemory; set => _currentMemory = value; }
    internal DateTimeOffset? LastRuntimeProgressSaveAt { get => _lastRuntimeProgressSaveAt; set => _lastRuntimeProgressSaveAt = value; }
    internal TimeSpan LastProcessCaptureDuration { get => _lastProcessCaptureDuration; set => _lastProcessCaptureDuration = value; }
    internal ProcessCaptureDiagnostics LastProcessCaptureDiagnostics { get => _lastProcessCaptureDiagnostics; set => _lastProcessCaptureDiagnostics = value; }
    internal Task CalibrationWriteQueue { get => _calibrationWriteQueue; set => _calibrationWriteQueue = value; }
    internal int CalibrationWriteGeneration { get => _calibrationWriteGeneration; set => _calibrationWriteGeneration = value; }
    internal int DiagnosticClearInProgress { get => _diagnosticClearInProgress; set => _diagnosticClearInProgress = value; }
    internal List<RuntimeActivityProgress> PendingRuntimeActivities { get => _pendingRuntimeActivities; set => _pendingRuntimeActivities = value; }
    internal List<RuntimeTrimProgress> PendingRuntimeTrimHistory { get => _pendingRuntimeTrimHistory; set => _pendingRuntimeTrimHistory = value; }
    internal List<ReboundHistoryRun> ReboundRunHistory => _reboundRunHistory;
    internal Dictionary<string, ApplicationOptimizationRuleExecutionState> ApplicationRuleStates => _applicationRuleStates;
    internal OptimizationRunKind PendingReboundRunKind { get => _pendingReboundRunKind; set => _pendingReboundRunKind = value; }
    internal int NextReboundRunSequence { get => _nextReboundRunSequence; set => _nextReboundRunSequence = value; }
    internal int? ActiveReboundRunSequence { get => _activeReboundRunSequence; set => _activeReboundRunSequence = value; }
    internal int? ActiveGlobalReclaimRunSequence { get => _activeGlobalReclaimRunSequence; set => _activeGlobalReclaimRunSequence = value; }
    internal DateTimeOffset? LastReboundHistorySaveAt { get => _lastReboundHistorySaveAt; set => _lastReboundHistorySaveAt = value; }
    internal HashSet<string> FirstBootAnchorExceededScopeKeys => _firstBootAnchorExceededScopeKeys;
    internal Dictionary<string, string> FirstBootAnchorPendingLaunchesByScope => _firstBootAnchorPendingLaunchesByScope;
    internal DateTimeOffset ScheduledOptimizationAnchor { get => _scheduledOptimizationAnchor; set => _scheduledOptimizationAnchor = value; }
    internal DateTimeOffset LastSuccessfulOptimizationAt { get => _lastSuccessfulOptimizationAt; set => _lastSuccessfulOptimizationAt = value; }
    internal DateTimeOffset? AutomaticOptimizationSafetyAnchor { get => _automaticOptimizationSafetyAnchor; set => _automaticOptimizationSafetyAnchor = value; }
    internal long CumulativeTrimBytes { get => _cumulativeTrimBytes; set => _cumulativeTrimBytes = value; }
    internal long CumulativeNetGainBytes { get => _cumulativeNetGainBytes; set => _cumulativeNetGainBytes = value; }
    internal long? RecentTrimBytes { get => _recentTrimBytes; set => _recentTrimBytes = value; }
    internal long? RecentNetGainBytes { get => _recentNetGainBytes; set => _recentNetGainBytes = value; }

    internal sealed class ApplicationOptimizationRuleExecutionState
    {
        public int ExecutionsCompleted { get; set; }
        public DateTimeOffset? LastExecutionAt { get; set; }
        public DateTimeOffset? LastExecutionStartedAt { get; set; }
        public long LastReleasedBytes { get; set; }
        public long? LastRetainedBytes { get; set; }
        public string? LastSkippedReason { get; set; }
        public string? LastSkippedReasonCode { get; set; }
        public IReadOnlyList<string>? LastSkippedReasonArguments { get; set; }
        public string? TargetLaunchSignature { get; set; }
    }

    internal readonly record struct ApplicationRuleOutcomeAttributionKey(
        DateTimeOffset StartedAt,
        string ComponentKey);

    internal readonly record struct ApplicationRuleTargetReference(
        string RuleId,
        string TargetIdentity);
}
