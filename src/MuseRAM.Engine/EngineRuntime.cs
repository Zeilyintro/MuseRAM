using System.Diagnostics;
using MuseRAM.Core;

namespace MuseRAM.Engine;

// All entry points are called on the owning host thread. The timer only posts work.
public sealed partial class EngineRuntime : IDisposable, IEngineObservationHooks, IEngineScheduleHooks
{
    private readonly EngineHost _engine;
    private readonly SynchronizationContext _context;
    private readonly IEngineObservationHooks _observationHooks;
    private readonly Func<UiYield> _yieldForRender;
    private readonly string _currentBuildId;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly AsyncLocal<bool> _ownsRefreshGate = new();
    private readonly long _sessionStartedTimestamp = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _museRamStartedAt = DateTimeOffset.UtcNow;
    private TimeSpan _restoredSessionUptime;
    private Timer? _monitorTimer;
    private int _tickPosted;
    private Task _activeRefresh = Task.CompletedTask;
    private bool _shutdownRequested;
    private bool _shutdownPrepared;
    private bool _disposed;

    // scheduleHooks is retained only for pre-B3 test fixture source compatibility. It is never stored or called.
    public EngineRuntime(EngineHost engine, SynchronizationContext context,
        IEngineObservationHooks observationHooks, IEngineScheduleHooks? scheduleHooks = null,
        Func<UiYield>? yieldForRender = null, string? currentBuildId = null)
    {
        _engine = engine;
        _context = context;
        engine.PostToOwner = action => context.Post(_ => action(), null);
        _observationHooks = observationHooks;
        _yieldForRender = yieldForRender ?? (() => default);
        engine.YieldForRender = _yieldForRender;
        engine.ApplicationRuleStartedAt = ApplicationRuleMuseRamStartedAt;
        engine.InitializeGlobalReclaimStartupDelayEligibility(_museRamStartedAt);
        _currentBuildId = currentBuildId ?? typeof(EngineRuntime).Assembly.ManifestModule.ModuleVersionId.ToString("N");
    }

    public bool IsBusy { get; private set; }
    public bool IsVisible { get; set; }
    public bool HasForegroundWork => _engine.MemoryCaps.CappedProcesses.Count > 0 ||
                                     _engine.Freezes.FrozenApplications.Count > 0;
    public bool IsShutdownRequested => _shutdownRequested;
    public TimeSpan MonitoringInterval { get; private set; } = MonitoringIntervalPolicy.IdleInterval;
    public DateTimeOffset MuseRamStartedAt => _museRamStartedAt;
    public TimeSpan CurrentProcessUptime => Stopwatch.GetElapsedTime(_sessionStartedTimestamp);
    public TimeSpan RestoredSessionUptime { get => _restoredSessionUptime; set => _restoredSessionUptime = value; }
    public event Action<bool>? BusyChanged;

    // The original SetBusyState updated controls even when the value was unchanged.
    public void SetBusy(bool busy)
    {
        IsBusy = busy || _busyLease is not null;
        BusyChanged?.Invoke(IsBusy);
        _engine.NotifyCoreSnapshot(Protocol.EngineSnapshotReason.StateChanged);
    }

    public TimeSpan CurrentSessionUptime()
    {
        var currentProcessUptime = Stopwatch.GetElapsedTime(_sessionStartedTimestamp);
        return _restoredSessionUptime > TimeSpan.MaxValue - currentProcessUptime
            ? TimeSpan.MaxValue : _restoredSessionUptime + currentProcessUptime;
    }

    public DateTimeOffset ApplicationRuleMuseRamStartedAt() => _museRamStartedAt - _restoredSessionUptime;

    public async Task StartAsync()
    {
        await RefreshSnapshotAsync();
        await Task.Delay(300);
        if (_shutdownRequested) return;
        await RefreshSnapshotAsync();
        if (_shutdownRequested) return;
        _monitorTimer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref _tickPosted, 1) != 0) return;
            _context.Post(async _ =>
            {
                Interlocked.Exchange(ref _tickPosted, 0);
                await TickAsync();
            }, null);
        }, null, MonitoringInterval, MonitoringInterval);
    }

    internal async Task TickAsync()
    {
        if (_shutdownRequested || _disposed) return;
        if (!IsBusy) await RefreshSnapshotAsync();
        CollectAfterHiddenSample();
    }

    private void CollectAfterHiddenSample()
    {
        if (IsVisible || _shutdownRequested) return;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
    }

    public Task<bool> RefreshSnapshotAsync(bool waitForCurrentRefresh = false)
    {
        if (_shutdownRequested) return Task.FromResult(false);
        // Only the same async call chain may reuse the gate. Other callers still wait/skip.
        if (_ownsRefreshGate.Value) return ObserveAndRunAsync();
        var task = RefreshCoreAsync(waitForCurrentRefresh);
        if (!task.IsCompleted) _activeRefresh = task;
        return task;
    }

    private async Task<bool> RefreshCoreAsync(bool waitForCurrentRefresh)
    {
        if (waitForCurrentRefresh) await _refreshGate.WaitAsync();
        else if (!await _refreshGate.WaitAsync(0)) return false;
        try
        {
            if (_shutdownRequested) return false;
            _ownsRefreshGate.Value = true;
            return await ObserveAndRunAsync();
        }
        finally
        {
            _ownsRefreshGate.Value = false;
            _refreshGate.Release();
            UpdateMonitoringInterval();
        }
    }

    private async Task<bool> ObserveAndRunAsync()
    {
        try
        {
            var observation = await _engine.ObserveAsync(this);
            if (!observation.MemorySnapshotAvailable)
            {
                PublishRunEvent(() => new(Protocol.EngineEventKind.Status, "StatusMemoryUnavailable"));
                return false;
            }
            if (_shutdownRequested) return false;
            _engine.NotifyCoreSnapshot(Protocol.EngineSnapshotReason.Observation);
            await _engine.RunDueWorkAsync(observation.ApplicationRules, this);
            return true;
        }
        catch (Exception exception)
        {
            PublishRunEvent(() => new(Protocol.EngineEventKind.Status, "StatusRefreshSkippedFormat",
                new[] { new Protocol.EngineTextArgument(Protocol.EngineArgumentKind.Text, exception.Message) }));
            _engine.DiagnosticLog.Warning("Monitoring refresh was skipped.", exception);
            return false;
        }
    }

    public void SampleMemory()
    {
        if (_shutdownRequested || !_engine.MemoryStatus.TryGetSnapshot(out var memory)) return;
        _engine.CurrentMemory = memory;
        _engine.RecordProtocolMemory(memory);
        _engine.NotifyCoreSnapshot(Protocol.EngineSnapshotReason.MemorySample);
    }

    public void UpdateMonitoringInterval()
    {
        var desired = MonitoringIntervalPolicy.Resolve(_engine.Settings.AutoOptimization,
            _engine.ReboundTracker.IsTracking(DateTimeOffset.Now) ||
            _engine.ApplicationReboundDetailTracker.IsTracking(DateTimeOffset.Now) ||
            _engine.MemoryCaps.CappedProcesses.Count > 0);
        if (MonitoringInterval == desired) return;
        MonitoringInterval = desired;
        if (!_shutdownRequested) _monitorTimer?.Change(desired, desired);
    }

    void IEngineObservationHooks.AfterRuleStatesObserved() => _observationHooks.AfterRuleStatesObserved();
    void IEngineObservationHooks.AfterReboundHistoryObserved() => _observationHooks.AfterReboundHistoryObserved();
    void IEngineObservationHooks.AfterBenefitLearningObserved() => _observationHooks.AfterBenefitLearningObserved();
    void IEngineObservationHooks.AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory) =>
        _observationHooks.AfterLongTermRetryPermissionsUpdated(memory);
    bool IEngineObservationHooks.TryUpdateSettings(Action<LocalSettings> mutate) => _engine.TryUpdateSettings(mutate).Succeeded;
    IEngineObservationHooks IEngineScheduleHooks.ObservationHooks => this;
    IEngineRunHooks IEngineScheduleHooks.CreateRunHooks() => new RuntimeRunHooks(this);
}
