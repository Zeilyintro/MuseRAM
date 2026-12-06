using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using MuseRAM.Core;
using Forms = System.Windows.Forms;

namespace MuseRAM.App;

internal sealed partial class EnginePocHost : Forms.ApplicationContext,
    IEngineObservationHooks, IEngineScheduleHooks, IEngineRunHooks, IEngineSubsystemHooks
{
    private static readonly string CurrentAppVersion = typeof(EnginePocHost).Assembly.GetName().Version?.ToString() ?? "unknown";
    private readonly EngineHost _engine;
    private readonly long _sessionStartedTimestamp = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _museRamStartedAt = DateTimeOffset.UtcNow;
    private TimeSpan _restoredSessionUptime;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Forms.Timer _monitorTimer = new() { Interval = (int)MonitoringIntervalPolicy.IdleInterval.TotalMilliseconds };
    private readonly Forms.Timer _memoryTimer = new() { Interval = 3000 };
    private readonly Forms.Timer _selfTrimTimer = new() { Interval = 20_000 };
    private readonly Forms.Timer _recordTimer = new() { Interval = 60_000 };
    private readonly Forms.Timer _assembliesTimer = new() { Interval = 30_000 };
    private TrayIconHost? _tray;
    private Icon? _icon;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.Control _messageWindow = new();
    private WinEventDelegate? _foregroundHookProc;
    private IntPtr _foregroundHook;
    private bool _busy;
    private bool _exitRequested;
    private bool _preparedForExit;
    private Task _activeRefresh = Task.CompletedTask;
    private DiagnosticLog Log => _engine.DiagnosticLog;

    public static int Run(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: true, ProcessInstanceNames.SingleInstanceMutexName, out var primary);
        if (!primary)
        {
            new DiagnosticLog().Info("Engine PoC skipped: MuseRAM is already running.");
            return 1;
        }
        try
        {
            Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
            Forms.Application.EnableVisualStyles();
            Forms.Application.SetCompatibleTextRenderingDefault(false);
            using var context = new Forms.WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            using var host = new EnginePocHost(new EngineHost(CurrentAppVersion));
            // Queue startup so every continuation, including the first, has a running pump.
            context.Post(async _ =>
            {
                try { await host.InitializeAsync(); }
                catch (Exception exception)
                {
                    new DiagnosticLog().Error("Engine PoC startup failed.", exception);
                    Environment.ExitCode = 1;
                    await host.RequestExitAsync();
                }
            }, null);
            Forms.Application.Run(host);
            return Environment.ExitCode;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal EnginePocHost(EngineHost engine)
    {
        _engine = engine;
    }

    private async Task InitializeAsync()
    {
        _engine.SettingsWriteAvailable = _engine.SettingsLoad.ErrorMessage is null;
        if (_engine.Settings.RuntimeProgressPersistenceEnabled)
        {
            var loaded = _engine.RuntimeProgressStore.LoadWithStatus(DateTimeOffset.UtcNow);
            if (loaded.Progress is { } progress)
            {
                _engine.LoadRuntimeProgress(progress, DateTimeOffset.UtcNow, ref _restoredSessionUptime);
            }
            if (!string.IsNullOrWhiteSpace(loaded.ErrorMessage))
                Log.Warning($"Runtime progress was ignored: {loaded.ErrorMessage}");
        }
        var rebound = _engine.ReboundHistoryStore.LoadWithStatus(DateTimeOffset.UtcNow);
        if (rebound.History is { } history) _engine.LoadReboundHistory(history);
        if (!string.IsNullOrWhiteSpace(rebound.ErrorMessage))
            Log.Warning($"Rebound history was ignored: {rebound.ErrorMessage}");
        _engine.LastRuntimeProgressSaveAt = DateTimeOffset.UtcNow;
        if (_engine.SettingsLoad.Migrated) Log.Info("Migrated settings.json to schema version 1.");
        if (_engine.BenefitLearningLoad.Migrated)
            Log.Info($"Migrated benefit-learning.json to schema version {BenefitLearningStore.CurrentSchemaVersion}.");
        if (_engine.SettingsLoad.ErrorMessage is { } settingsError) Log.Warning(Text("SettingsLoadFailureFormat", settingsError));
        else if (_engine.BenefitLearningLoad.ErrorMessage is { } learningError) Log.Warning(Text("BenefitLearningLoadFailureFormat", learningError));
        _engine.ActivityHistory.AddRange(_engine.HistoryStore.Load());

        _icon = !string.IsNullOrWhiteSpace(Environment.ProcessPath) && Icon.ExtractAssociatedIcon(Environment.ProcessPath) is { } icon
            ? icon : (Icon)SystemIcons.Application.Clone();
        _tray = new TrayIconHost(_icon, Log);
        _menu.Items.Add("打开内存记录", null, (_, _) => OpenMemoryRecord());
        _menu.Items.Add("退出", null, async (_, _) => await RequestExitAsync());
        // TrayIconHost forwards mouse events without introducing a framework-specific menu API.
        _tray.Clicked += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Right) _menu.Show(Forms.Cursor.Position);
        };
        UpdateTray();
        _monitorTimer.Tick += async (_, _) =>
        {
            if (!_busy && !_exitRequested) await RefreshSnapshotAsync();
            if (!_exitRequested) GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        };
        _memoryTimer.Tick += (_, _) =>
        {
            if (!_engine.MemoryStatus.TryGetSnapshot(out var memory)) return;
            _engine.CurrentMemory = memory;
            UpdateTray();
            UpdateMetricsIfDue(memory);
        };
        _selfTrimTimer.Tick += (_, _) =>
        {
            if (_exitRequested) { _selfTrimTimer.Stop(); return; }
            if (_busy) return;
            _selfTrimTimer.Stop();
            SelfMemoryTrim.Run(Log);
        };
        _recordTimer.Tick += (_, _) => WriteMemoryRecord();
        _assembliesTimer.Tick += (_, _) => { _assembliesTimer.Stop(); WriteAssemblies(); };
        _selfTrimTimer.Start();
        _recordTimer.Start();
        _assembliesTimer.Start();
        _engine.AttachSubsystemHooks(this);
        _engine.LiftCapsLeftByPreviousRun();
        _foregroundHookProc = OnForegroundChanged;
        _foregroundHook = SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, _foregroundHookProc, 0, 0, 0);
        if (_foregroundHook == IntPtr.Zero) throw new InvalidOperationException("Engine PoC foreground hook could not be installed.");
        _engine.ResumeFreezesLeftByPreviousRun();
        _ = Task.Run(() => _engine.RunHealthStore(store => store.Prune(DateTimeOffset.Now), "prune"));
        _ = _messageWindow.Handle;
        Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
        _engine.InitializeGlobalReclaimStartupDelayEligibility(_museRamStartedAt);
        await RefreshSnapshotAsync();
        await Task.Delay(300);
        if (_exitRequested) return;
        await RefreshSnapshotAsync();
        if (_exitRequested) return;
        _monitorTimer.Start();
        _memoryTimer.Start();
    }

    internal Task<bool> RefreshSnapshotAsync(bool waitForCurrentRefresh = false)
    {
        var task = RefreshCoreAsync(waitForCurrentRefresh);
        if (!task.IsCompleted) _activeRefresh = task;
        return task;
    }

    private async Task<bool> RefreshCoreAsync(bool waitForCurrentRefresh)
    {
        if (_exitRequested) return false;
        if (waitForCurrentRefresh) await _refreshGate.WaitAsync();
        else if (!await _refreshGate.WaitAsync(0)) return false;
        try { return await ObserveAndRunAsync(); }
        finally
        {
            _refreshGate.Release();
            UpdateMonitoringInterval();
        }
    }

    private async Task<bool> ObserveAndRunAsync()
    {
        try
        {
            var observation = await _engine.ObserveAsync(this);
            if (!observation.MemorySnapshotAvailable || _exitRequested) return false;
            await _engine.RunDueWorkAsync(observation.ApplicationRules, this);
            return true;
        }
        catch (Exception exception)
        {
            Log.Warning("Monitoring refresh was skipped.", exception);
            return false;
        }
    }

    private void UpdateTray()
    {
        var percent = _engine.CurrentMemory.TotalPhysicalBytes > 0 ? (int?)_engine.CurrentMemory.LoadPercent : null;
        var tooltip = $"MuseRAM 引擎 PoC · 内存 {percent?.ToString() ?? "--"}% · 自身 {_engine.ProcessSampler.LastSelfPrivateWorkingSetBytes / 1048576d:0.0} MB";
        _tray?.UpdateTrayMemoryIcon(_engine.Settings.ShowMemoryUsageInTrayIcon, percent, tooltip[..Math.Min(63, tooltip.Length)]);
    }

    public void UpdateMonitoringInterval()
    {
        var desired = MonitoringIntervalPolicy.Resolve(_engine.Settings.AutoOptimization,
            _engine.ReboundTracker.IsTracking(DateTimeOffset.Now) ||
            _engine.ApplicationReboundDetailTracker.IsTracking(DateTimeOffset.Now) ||
            _engine.MemoryCaps.CappedProcesses.Count > 0);
        if (_monitorTimer.Interval != (int)desired.TotalMilliseconds)
            _monitorTimer.Interval = (int)desired.TotalMilliseconds;
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint threadId, uint time)
    {
        if (window == IntPtr.Zero) return;
        if (_engine.MemoryCaps.CappedProcesses.Count == 0 && _engine.Freezes.FrozenApplications.Count == 0) return;
        if (GetWindowThreadProcessId(window, out var processId) == 0 || processId > int.MaxValue) return;
        _engine.ThawOnForeground((int)processId);
        var action = _engine.MemoryCaps.LiftProcess((int)processId, MemoryCapLiftReason.Foreground);
        if (action is not null) _engine.ReportMemoryCapActions(new[] { action });
    }

    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e)
    {
        // SystemEvents may use its own thread: finish persistence on the owner STA before returning.
        if (_messageWindow.IsHandleCreated)
            _messageWindow.Invoke(() =>
            {
                _exitRequested = true;
                _engine.ReportThaw(_engine.Freezes.ThawAll(ThawReason.SessionEnding));
                PrepareForExit();
                ExitThread();
            });
    }

    private async Task RequestExitAsync()
    {
        if (_exitRequested) return;
        _exitRequested = true;
        // Drain asynchronous sampling/optimization while the pump is still alive, so nothing
        // can acquire a new cap or enqueue a write after shutdown has persisted the final state.
        await _activeRefresh;
        PrepareForExit();
        ExitThread();
    }

    private void PrepareForExit()
    {
        if (_preparedForExit) return;
        _preparedForExit = true;
        _engine.ShutdownFreeze();
        if (_foregroundHook != IntPtr.Zero) { UnhookWinEvent(_foregroundHook); _foregroundHook = IntPtr.Zero; }
        _engine.ReportMemoryCapActions(_engine.MemoryCaps.LiftAll(MemoryCapLiftReason.Exit));
        _engine.SynchronizeReboundRunHistory(DateTimeOffset.Now);
        _engine.SaveReboundHistoryIfDue(DateTimeOffset.Now, force: true);
        _engine.SaveRuntimeProgressIfDue(this, force: true);
        _engine.FlushHealth();
        _monitorTimer.Stop();
        _memoryTimer.Stop();
        _selfTrimTimer.Stop();
        _recordTimer.Stop();
        _assembliesTimer.Stop();
        _engine.FlushCalibrationWrites();
        Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
        _tray?.Dispose();
        _tray = null;
        _icon?.Dispose();
        _icon = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PrepareForExit();
            _monitorTimer.Dispose();
            _memoryTimer.Dispose();
            _selfTrimTimer.Dispose();
            _recordTimer.Dispose();
            _assembliesTimer.Dispose();
            _menu.Dispose();
            _messageWindow.Dispose();
            _refreshGate.Dispose();
        }
        base.Dispose(disposing);
    }

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint threadId, uint time);
    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
