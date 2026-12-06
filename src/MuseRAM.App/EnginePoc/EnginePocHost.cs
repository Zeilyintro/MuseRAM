using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using MuseRAM.Core;
using Forms = System.Windows.Forms;

namespace MuseRAM.App;

internal sealed partial class EnginePocHost : Forms.ApplicationContext,
    IEngineObservationHooks, IEngineSubsystemHooks
{
    private static readonly string CurrentAppVersion = typeof(EnginePocHost).Assembly.GetName().Version?.ToString() ?? "unknown";
    private readonly EngineHost _engine;
    private readonly EngineRuntime _runtime;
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
    private bool _busy => _runtime.IsBusy;
    private bool _exitRequested;
    private bool _preparedForExit;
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
        _runtime = new EngineRuntime(engine, SynchronizationContext.Current!, this, yieldForRender: YieldForRender,
            currentBuildId: typeof(EnginePocHost).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
    }

    private async Task InitializeAsync()
    {
        _engine.SettingsWriteAvailable = _engine.SettingsLoad.ErrorMessage is null;
        _runtime.LoadProgressAndReboundHistory();
        if (_engine.SettingsLoad.Migrated) Log.Info("Migrated settings.json to schema version 1.");
        if (_engine.BenefitLearningLoad.Migrated)
            Log.Info($"Migrated benefit-learning.json to schema version {BenefitLearningStore.CurrentSchemaVersion}.");
        if (_engine.SettingsLoad.ErrorMessage is { } settingsError) Log.Warning(Text("SettingsLoadFailureFormat", settingsError));
        else if (_engine.BenefitLearningLoad.ErrorMessage is { } learningError) Log.Warning(Text("BenefitLearningLoadFailureFormat", learningError));
        _runtime.LoadActivityHistory();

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
        _runtime.LiftCapsLeftByPreviousRun();
        _foregroundHookProc = OnForegroundChanged;
        _foregroundHook = SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, _foregroundHookProc, 0, 0, 0);
        if (_foregroundHook == IntPtr.Zero) throw new InvalidOperationException("Engine PoC foreground hook could not be installed.");
        _runtime.ResumeFreezesLeftByPreviousRun();
        _runtime.PruneHealth();
        _ = _messageWindow.Handle;
        Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
        _engine.InitializeGlobalReclaimStartupDelayEligibility(_runtime.MuseRamStartedAt);
        await _runtime.StartAsync();
        if (_exitRequested) return;
        _memoryTimer.Start();
    }

    internal Task<bool> RefreshSnapshotAsync(bool waitForCurrentRefresh = false) =>
        _runtime.RefreshSnapshotAsync(waitForCurrentRefresh);

    private void UpdateTray()
    {
        var percent = _engine.CurrentMemory.TotalPhysicalBytes > 0 ? (int?)_engine.CurrentMemory.LoadPercent : null;
        var tooltip = $"MuseRAM 引擎 PoC · 内存 {percent?.ToString() ?? "--"}% · 自身 {_engine.ProcessSampler.LastSelfPrivateWorkingSetBytes / 1048576d:0.0} MB";
        _tray?.UpdateTrayMemoryIcon(_engine.Settings.ShowMemoryUsageInTrayIcon, percent, tooltip[..Math.Min(63, tooltip.Length)]);
    }

    public void UpdateMonitoringInterval() => _runtime.UpdateMonitoringInterval();

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint threadId, uint time)
    {
        if (window == IntPtr.Zero) return;
        if (!_runtime.HasForegroundWork) return;
        if (GetWindowThreadProcessId(window, out var processId) == 0 || processId > int.MaxValue) return;
        _runtime.OnForegroundProcess((int)processId);
    }

    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e)
    {
        // SystemEvents may use its own thread: finish persistence on the owner STA before returning.
        if (_messageWindow.IsHandleCreated)
            _messageWindow.Invoke(() =>
            {
                _exitRequested = true;
                _runtime.OnSessionEnding();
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
        await _runtime.DrainRefreshAsync();
        PrepareForExit();
        ExitThread();
    }

    private void DrainRuntimeRefresh()
    {
        var drain = _runtime.DrainRefreshAsync();
        // Session ending and Dispose are synchronous; keep the owner pump alive while draining.
        while (!drain.IsCompleted) Forms.Application.DoEvents();
        drain.GetAwaiter().GetResult();
    }

    private void PrepareForExit()
    {
        if (_preparedForExit) return;
        _preparedForExit = true;
        DrainRuntimeRefresh();
        _runtime.BeginShutdown();
        if (_foregroundHook != IntPtr.Zero) { UnhookWinEvent(_foregroundHook); _foregroundHook = IntPtr.Zero; }
        _runtime.SaveShutdownState();
        _runtime.StopMonitoring();
        _memoryTimer.Stop();
        _selfTrimTimer.Stop();
        _recordTimer.Stop();
        _assembliesTimer.Stop();
        _runtime.CompleteShutdown();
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
            _runtime.Dispose();
            _memoryTimer.Dispose();
            _selfTrimTimer.Dispose();
            _recordTimer.Dispose();
            _assembliesTimer.Dispose();
            _menu.Dispose();
            _messageWindow.Dispose();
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
