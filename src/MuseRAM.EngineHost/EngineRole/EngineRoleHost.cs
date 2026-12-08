using System.Diagnostics;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

internal sealed class EngineRoleHost : IDisposable
{
    private readonly EngineHostRole _role;
    private EngineHost Engine => _role.Engine;
    private EngineRuntime Runtime => _role.Runtime;
    private readonly SynchronizationContext _context;
    private readonly InterfaceProcessController _interface;
    private readonly NativeMessageLoop _loop;
    private readonly bool _ownsLoop;
    private readonly NativeMessageTimer _memoryTimer;
    private readonly NativeMessageTimer _trimTimer;
    internal const int InterfaceExitTrimDelayMilliseconds = 5_000;
    private readonly INativeTrayShell? _trayShell;
    private readonly INativeTrayMenuApi? _menuApi;
    private NativeTrayMenu? _menu;
    private NamedPipeEngineListener? _listener;
    private SingleInstanceActivation? _activation;
    private NativeTrayIconHost? _tray;
    private bool _disposed;
    private bool _ready;
    private bool _interfaceReady;
    private bool _openWhenReady;
    private InterfaceOpenRequest? _pendingStartupOpen;
    private bool _continueOptimization;
    private int _interfaceGeneration;
    private Task? _shutdown;
    private long _nextOpenId;
    private long _flyoutHiddenAt = long.MinValue;
    private readonly Dictionary<long, InterfaceOpenTiming> _openTimings = new();

    internal static int Run(string[] args)
    {
        using var instance = new SingleInstanceGuard(ProcessInstanceNames.SingleInstanceMutexName);
        if (!instance.IsPrimary)
        {
            if (!StartupLaunchPolicy.ShouldStartHidden(args))
                SingleInstanceActivation.TrySignal(ProcessInstanceNames.ActivationName);
            return 0;
        }
        NativeEngineEnvironment.SetDpiAwareness();
        using var styles = new NativeVisualStyles();
        using var context = new NativeMessageLoop();
        SynchronizationContext.SetSynchronizationContext(context);
        using var host = new EngineRoleHost(context);
        context.Post(async _ =>
        {
            try { await host.InitializeAsync(!StartupLaunchPolicy.ShouldStartHidden(args)); }
            catch (Exception exception)
            {
                host.Engine.DiagnosticLog.Error("Engine startup failed.", exception);
                Environment.ExitCode = 1;
                await host.RequestExitAsync();
            }
        }, null);
        context.Run();
        return Environment.ExitCode;
    }

    internal EngineRoleHost(SynchronizationContext context) : this(context, CreateRole(context), true) { }

    private static EngineHostRole CreateRole(SynchronizationContext context)
    {
        AppDataPaths.MigrateLegacyAuxiliaryFiles();
        var assembly = typeof(EngineRoleHost).Assembly;
        return new EngineHostRole(assembly.GetName().Version?.ToString() ?? "unknown", context,
            yieldForRender: () => default, buildId: BuildIdentity.Current);
    }

    internal EngineRoleHost(SynchronizationContext context, EngineHostRole role, bool registerActivation = false)
        : this(context, role, registerActivation, null) { }

    internal EngineRoleHost(SynchronizationContext context, EngineHostRole role, bool registerActivation,
        Func<InterfaceOpenRequest?, Action, IInterfaceProcess>? startInterface,
        INativeTrayShell? trayShell = null, INativeTrayMenuApi? menuApi = null)
    {
        _trayShell = trayShell;
        _menuApi = menuApi;
        _context = context;
        _ownsLoop = context is not NativeMessageLoop;
        _loop = context as NativeMessageLoop ?? new NativeMessageLoop();
        _memoryTimer = new(_loop, 3000);
        _trimTimer = new(_loop, 20_000);
        _role = role;
        _interface = new(request =>
        {
            _interfaceReady = false;
            _ = _role.DisconnectInterfaceAsync();
            var generation = ++_interfaceGeneration;
            return startInterface is not null ? startInterface(request, () => OnInterfaceExited(generation))
                : InterfaceProcessController.Start(_listener!.PipeName, context, () => OnInterfaceExited(generation), request);
        },
            request => _role.NotifyInterface(new(request?.Flyout == true ? EngineEventKind.ToggleFlyout : EngineEventKind.ActivateInterface, InterfaceOpen: request)));
        _role.ExitRequested += () => _ = RequestExitAsync();
        _role.NotificationRequested += ShowNotification;
        _role.InterfaceReady += () =>
        {
            _interfaceReady = true;
            _interface.Connected = true;
            if (_interface.TakePendingMain() is { } pending)
                OpenInterface(pending.Trigger, false, null, pending.TriggeredAt);
            if (_continueOptimization)
            {
                _continueOptimization = false;
                _role.NotifyInterface(new(EngineEventKind.ContinueOptimization));
            }
        };
        _role.InterfaceOpenRequested += () => OpenInterface("Activation");
        _role.FlyoutHidden += () => _flyoutHiddenAt = Stopwatch.GetTimestamp();
        _role.WindowVisibilityChanged += OnInterfaceVisibilityChanged;
        _role.InterfaceOpened += report =>
        {
            if (!_openTimings.Remove(report.Id, out var timing)) return;
            if (report.FirstFrameAt == 0 || !Engine.Settings.DiagnosticDataCollectionEnabled) return;
            try { Engine.DiagnosticLog.Info(timing.Format(report)); }
            catch (ArgumentException exception) { Engine.DiagnosticLog.Warning("Invalid interface timing report.", exception); }
        };
        Engine.CoreSnapshotChanged += _ => UpdateTray();
        Engine.FreezeEvent += OnEngineEvent;
        Engine.ObservationAdvanced += phase =>
        {
            if (phase != "retry") return;
            if (Engine.ReboundTracker.HasResult) Engine.ReboundTracker.Observe(Engine.CurrentMemory, DateTimeOffset.Now);
            Engine.ObserveLongIdlePresence();
        };
        _memoryTimer.Tick += (_, _) => { Runtime.SampleMemory(); UpdateTray(); };
        _trimTimer.Tick += (_, _) => TrimIfIdle(() => SelfMemoryTrim.Run(Engine.DiagnosticLog));
        if (registerActivation)
            _activation = new(ProcessInstanceNames.ActivationName, () => context.Post(_ => OpenInterface("Relaunch"), null));
    }

    private async Task InitializeAsync(bool openInterface)
    {
        PrepareStartup(CreateTray);
        try { InterfacePayload.CleanupOldFiles(); }
        catch (Exception exception) { Engine.DiagnosticLog.Warning("Unable to clean old interface payload.", exception); }
        if (Engine.SettingsLoad.ErrorMessage is null)
        {
            var registration = Engine.SynchronizeStartupRegistration();
            if (registration.Code != SettingsResultCode.Success)
            {
                Engine.StartupRegistrationError = registration.Error ?? registration.Code.ToString();
                Engine.DiagnosticLog.Warning(Text("StartupFailureFormat", registration.Error ?? registration.Code.ToString()));
            }
        }
        await _role.StartAsync();
        if (_shutdown is not null) return;
        _listener = new(_context, transport => _role.OpenConnectionAsync(transport),
            log: message => Engine.DiagnosticLog.Warning(message));
        _ready = true;
        UpdateTray();
        _memoryTimer.Start();
        _trimTimer.Start();
        if (_pendingStartupOpen is { } pending) OpenInterface(pending.Trigger, pending.Flyout, pending.Anchor, pending.TriggeredAt);
        else if (openInterface || _openWhenReady) OpenInterface();
        if (Engine.SettingsLoad.ErrorMessage is { } settingsError)
            ShowNotification(new(Text("LocalDataLoadWarningTitle"), Text("SettingsLoadFailureFormat", settingsError), Warning: true));
        else if (Engine.BenefitLearningLoad.ErrorMessage is { } learningError)
            ShowNotification(new(Text("LocalDataLoadWarningTitle"), Text("BenefitLearningLoadFailureFormat", learningError), Warning: true));
    }

    internal void PrepareStartup(Action initializeTray)
    {
        _role.Prepare(beforeHistory: () =>
        {
            if (Engine.SettingsLoad.ErrorMessage is { } settingsError)
                Engine.DiagnosticLog.Warning(Text("SettingsLoadFailureFormat", settingsError));
            else if (Engine.BenefitLearningLoad.ErrorMessage is { } learningError)
                Engine.DiagnosticLog.Warning(Text("BenefitLearningLoadFailureFormat", learningError));
        }, afterHistory: initializeTray);
        Engine.InitializeGlobalReclaimStartupDelayEligibility(Runtime.MuseRamStartedAt);
    }

    internal void CreateTray()
    {
        _tray = new(_loop, Engine.DiagnosticLog, _trayShell);
        _menu = new(_loop.Handle, _menuApi);
        _tray.Clicked += button =>
        {
            if (button == NativeTrayButton.Left)
            {
                NativeMethods.GetCursorPos(out var point);
                OpenInterface("TrayLeft", !Engine.Settings.TrayClickOpensMainWindow, new(point.X, point.Y));
            }
            else if (button == NativeTrayButton.Right)
            {
                var command = _menu.Show(NativeTrayMenu.Build(Engine.Settings.LanguageCode,
                    Engine.Freezes.FrozenApplications.Count, _ready, Runtime.IsBusy, _shutdown is not null), GetCursorPosition());
                switch (command)
                {
                    case NativeTrayMenu.Open: OpenInterface("Menu"); break;
                    case NativeTrayMenu.Optimize: _ = OptimizeAsync(); break;
                    case NativeTrayMenu.Thaw: Engine.ReportThaw(Engine.Freezes.ThawAll(ThawReason.User), announce: true); break;
                    case NativeTrayMenu.Exit: _ = RequestExitAsync(); break;
                }
            }
        };
        _tray.DoubleClicked += (_, _) => OpenInterface("TrayDouble");
        UpdateTray();
    }

    internal static (string Open, string Optimize, string Thaw, string Exit, bool ThawVisible) MenuState(
        string languageCode, int frozenCount)
    {
        var texts = UiTextCatalog.For(UiLanguageCatalog.FromCode(languageCode));
        return (texts["TrayOpen"], texts["TrayOptimize"], texts["ThawAllApplications"], texts["TrayExit"], frozenCount > 0);
    }

    private void UpdateTray()
    {
        if (_tray is null) return;
        var percent = Engine.CurrentMemory.TotalPhysicalBytes > 0 ? (int?)Engine.CurrentMemory.LoadPercent : null;
        var tooltip = Engine.Settings.ShowMemoryUsageInTrayIcon && percent.HasValue
            ? Text("TrayMemoryUsageFormat", percent.Value) : "MuseRAM";
        _tray.UpdateTrayMemoryIcon(Engine.Settings.ShowMemoryUsageInTrayIcon, percent, tooltip[..Math.Min(63, tooltip.Length)]);
    }

    private async Task OptimizeAsync()
    {
        if (!_ready || _shutdown is not null) return;
        var result = await Runtime.OptimizeAsync(new());
        if (result.Code == EngineRunResultCode.NeedsForegroundConfirmation)
        {
            _continueOptimization = true;
            OpenInterface();
            if (_role.HasInterface && _interface.Connected)
            {
                _continueOptimization = false;
                _role.NotifyInterface(new(EngineEventKind.ContinueOptimization));
            }
        }
        else if (result.Code == EngineRunResultCode.NoCandidates)
            ShowNotification(new(Text("TrayOptimize"), Text("PlanNoCandidates")));
    }

    private void OpenInterface(string trigger = "Menu", bool flyout = false, TrayAnchor? anchor = null, long? triggeredAt = null)
    {
        var receivedAt = triggeredAt ?? Stopwatch.GetTimestamp();
        if (_shutdown is not null) return;
        if (flyout && _flyoutHiddenAt != long.MinValue && Stopwatch.GetElapsedTime(_flyoutHiddenAt).TotalMilliseconds < 300) return;
        if (!_ready)
        {
            _openWhenReady = true;
            _pendingStartupOpen = new(0, trigger, flyout, receivedAt, anchor);
            return;
        }
        // Connection alone precedes window construction; activation is safe after InterfaceReady.
        _interface.Connected = _interfaceReady && _role.HasInterface;
        try
        {
            var request = new InterfaceOpenRequest(++_nextOpenId, trigger, flyout, receivedAt, anchor);
            var cold = !_interface.Connected;
            var dispatchedAt = Stopwatch.GetTimestamp();
            if (_interface.Open(request))
                _openTimings[request.Id] = new(request, cold, dispatchedAt);
            Engine.InterfaceProcessId = _interface.ProcessId;
        }
        catch (Exception exception)
        {
            Engine.DiagnosticLog.Warning("Unable to open interface.", exception);
            ShowNotification(new(Text("EngineStartupFailureTitle"), Text("EngineStartupFailureMessage"), Error: true));
        }
    }

    // The timer and tests share the same busy/visibility guard; tests inject only the trim action.
    internal void TrimIfIdle(Action trim)
    {
        if (_shutdown is not null || (_role.HasInterface && Runtime.IsVisible)) { _trimTimer.Stop(); return; }
        if (Runtime.IsBusy) return;
        _trimTimer.Stop();
        trim();
    }

    private bool? _lastInterfaceVisible;

    private void OnInterfaceVisibilityChanged(bool visible)
    {
        if (_lastInterfaceVisible == visible) return;
        _lastInterfaceVisible = visible;
        _trimTimer.Stop();
        if (visible || _shutdown is not null) return;
        _trimTimer.Interval = InterfaceExitTrimDelayMilliseconds;
        _trimTimer.Start();
    }

    private void OnInterfaceExited(int generation)
    {
        if (generation != _interfaceGeneration) return;
        // Disconnect synchronously before exposing the not-running state. Cleanup may await a
        // deep-release tail, but it must not later dispose a replacement connection.
        _ = _role.DisconnectInterfaceAsync();
        _interfaceReady = false;
        _lastInterfaceVisible = null;
        _openTimings.Clear();
        Engine.InterfaceProcessId = null;
        _interface.ProcessExited();
        // Serving a window (process snapshots, history and health queries) grows the managed heap;
        // give it back once the window is gone, as the single-process build did after hiding.
        if (_shutdown is null)
        {
            _trimTimer.Stop();
            _trimTimer.Interval = InterfaceExitTrimDelayMilliseconds;
            _trimTimer.Start();
        }
    }

    private void OnEngineEvent(Func<EngineEvent> create)
    {
        if (_role.HasInterface || create().Thawed is not { NeedsPrompt: true } thawed) return;
        var results = thawed.Results.Where(result => result.Reason != ThawReason.ProcessGone).ToArray();
        if (results.Length == 0) return;
        var failures = results.Sum(result => result.ResumeFailures);
        var names = string.Join(", ", results.Select(result => result.DisplayName).Distinct());
        ShowNotification(new("MuseRAM", failures > 0 ? Text("ThawPartialFormat", names, failures)
            : Text("ThawDoneFormat", names), Warning: failures > 0));
    }

    private string Text(string key, params object?[] args)
    {
        var text = UiTextCatalog.For(UiLanguageCatalog.FromCode(Engine.Settings.LanguageCode))[key];
        return args.Length == 0 ? text : string.Format(text, args);
    }

    private void ShowNotification(EngineNotification notification) => _tray?.ShowBalloonTip(5000,
        notification.Title, string.IsNullOrWhiteSpace(notification.Message) ? notification.Title : notification.Message,
        notification.Error ? NativeBalloonIcon.Error : notification.Warning ? NativeBalloonIcon.Warning : NativeBalloonIcon.Info);

    internal Task RequestExitAsync() => _shutdown ??= ShutdownAsync();

    private async Task ShutdownAsync()
    {
        _ready = false;
        // Send while the pipe is still open. The client acknowledges by disconnecting itself.
        _role.NotifyInterface(new(EngineEventKind.ConnectionClosing));
        await _role.CloseAsync(stopInterface: () => { _memoryTimer.Stop(); _trimTimer.Stop(); });
        // Do not cancel the pipe writer before it has delivered the ordered closing event.
        if (_role.HasInterface)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
            while (_role.HasInterface && DateTimeOffset.UtcNow < deadline) await Task.Delay(25);
        }
        if (_listener is not null) await _listener.DisposeAsync();
        _tray?.Dispose();
        _tray = null;
        _loop.ExitThread();
    }

    private static NativeMethods.Point GetCursorPosition()
    {
        NativeMethods.GetCursorPos(out var point);
        return point;
    }

    public void Dispose()
    {
        if (_disposed) return;
        // Covers startup exceptions and an externally ended message loop too.
        _loop.PumpUntil(RequestExitAsync());
        _disposed = true;
        _activation?.Dispose();
        _interface.Dispose();
        _role.Dispose();
        _menu?.Dispose();
        _memoryTimer.Dispose();
        _trimTimer.Dispose();
        if (_ownsLoop) _loop.Dispose();
    }
}
