using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

// The owner context is supplied by the executable's composition root, never by the UI client.
public enum EngineStartupStage { Progress, History, Subsystems }

public sealed class EngineHostRole : IDisposable
{
    internal EngineHost Engine { get; }
    internal EngineRuntime Runtime { get; }
    private readonly SynchronizationContext _context;
    private EngineProtocolServer? _server;
    private IEngineHostTransport? _channel;
    private readonly IEngineSystemEvents? _systemEvents;
    private int _preparedStages;
    private Task? _close;
    public event Action? ExitRequested;
    public event Action? InterfaceReady;
    public event Action<InterfaceOpenReport>? InterfaceOpened;
    public event Action? InterfaceOpenRequested;
    public event Action? FlyoutHidden;
    public event Action<bool>? WindowVisibilityChanged;
    public event Action<EngineNotification>? NotificationRequested;
    public bool HasInterface => _server?.IsConnected == true;
    public void NotifyInterface(EngineEvent notification) => _server?.SendEvent(notification);
    public Task DisconnectInterfaceAsync()
    {
        _server?.Dispose();
        _server = null;
        _channel?.Dispose();
        _channel = null;
        return Runtime.ClientDisconnectedAsync();
    }
    internal Action<string>? LifecycleStep { get; set; }
    internal Action<string, int> LaunchUpdate { get; set; } = UpdateLauncher.LaunchReplacement;
    private bool _installingUpdate;

    private StateCommandResult InstallUpdate(string? stagedExecutable)
    {
        if (_close is not null || _installingUpdate || Runtime.IsShutdownRequested)
            return new(StateResultCode.InProgress);
        var errorKey = "UpdateStagedPathInvalid";
        try
        {
            var staged = UpdateStorage.ValidateStagedExecutable(stagedExecutable, UpdateStorage.Resolve(Engine.Settings.UpdateDirectory));
            Engine.DiagnosticLog.Info($"InstallUpdate received; launching updater for engine PID {Environment.ProcessId}.");
            errorKey = "UpdateInstallerLaunchFailed";
            LaunchUpdate(staged, Environment.ProcessId);
            _installingUpdate = true;
            return new(StateResultCode.Success);
        }
        catch (Exception exception)
        {
            Engine.DiagnosticLog.Warning("Unable to install update.", exception);
            return new(StateResultCode.Failed, Error: errorKey);
        }
    }

    public EngineHostRole(string version, SynchronizationContext context, Func<UiYield>? yieldForRender = null,
        string? buildId = null, string? dataDirectory = null)
        : this(new EngineHost(version, dataDirectory), context, yieldForRender, buildId, new EngineSystemEvents(context)) { }

    internal EngineHostRole(EngineHost engine, SynchronizationContext context, Func<UiYield>? yieldForRender = null,
        string? buildId = null, IEngineSystemEvents? systemEvents = null)
    {
        Engine = engine;
        _systemEvents = systemEvents;
        _context = context;
        Runtime = new(engine, context, yieldForRender: yieldForRender, currentBuildId: buildId);
    }

    public void Prepare(Action? afterHistory = null, Action? afterCaps = null, Action? afterFreezes = null,
        Action? beforeHistory = null, Action<string, long>? reportMetric = null)
    {
        PrepareStage(EngineStartupStage.Progress, reportMetric: reportMetric);
        PrepareStage(EngineStartupStage.History, beforeHistory: beforeHistory);
        afterHistory?.Invoke();
        PrepareStage(EngineStartupStage.Subsystems, afterCaps, afterFreezes);
    }

    public void PrepareStage(EngineStartupStage stage, Action? afterCaps = null, Action? afterFreezes = null,
        Action<string, long>? reportMetric = null, Action? beforeHistory = null)
    {
        var bit = 1 << (int)stage;
        if ((_preparedStages & bit) != 0) return;
        _preparedStages |= bit;
        switch (stage)
        {
            case EngineStartupStage.Progress:
                Step("LoadProgressAndReboundHistory", () => Runtime.LoadProgressAndReboundHistory(reportMetric ?? ((metric, bytes) =>
                    Runtime.PublishRunEvent(() => new(EngineEventKind.Metric, metric, Bytes: bytes)))));
                Engine.NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
                break;
            case EngineStartupStage.History:
                if (Engine.SettingsLoad.Migrated) Engine.DiagnosticLog.Info("Migrated settings.json to schema version 1.");
                if (Engine.BenefitLearningLoad.Migrated)
                    Engine.DiagnosticLog.Info($"Migrated benefit-learning.json to schema version {BenefitLearningStore.CurrentSchemaVersion}.");
                beforeHistory?.Invoke();
                Step("LoadActivityHistory", Runtime.LoadActivityHistory);
                break;
            case EngineStartupStage.Subsystems:
                Step("LiftCapsLeftByPreviousRun", Runtime.LiftCapsLeftByPreviousRun);
                _systemEvents?.InstallForeground(Runtime.OnForegroundProcess);
                afterCaps?.Invoke();
                Step("ResumeFreezesLeftByPreviousRun", Runtime.ResumeFreezesLeftByPreviousRun);
                _systemEvents?.SubscribeSessionEnding(Runtime.OnSessionEnding);
                afterFreezes?.Invoke();
                Step("PruneHealth", Runtime.PruneHealth);
                break;
        }
    }

    // Must be called on the owner thread. Closing the previous endpoint clears leases before
    // a replacement server starts accepting commands, including asynchronous deep-release cleanup.
    public async Task<IEngineTransport> OpenConnectionAsync(Func<IEngineTransport> createTransport)
    {
        var transport = createTransport();
        await OpenConnectionAsync(transport);
        return transport;
    }

    public async Task OpenConnectionAsync(IEngineHostTransport transport)
    {
        _server?.Dispose();
        _channel?.Dispose();
        await Runtime.ClientDisconnectedAsync();
        _channel = transport;
        _server = new(Engine, Runtime, _channel, InstallUpdate);
        _server.ExitRequested += () => ExitRequested?.Invoke();
        _server.InterfaceReady += () => InterfaceReady?.Invoke();
        _server.InterfaceOpened += report => InterfaceOpened?.Invoke(report);
        _server.InterfaceOpenRequested += () => InterfaceOpenRequested?.Invoke();
        _server.FlyoutHidden += () => FlyoutHidden?.Invoke();
        _server.WindowVisibilityChanged += visible => WindowVisibilityChanged?.Invoke(visible);
        _server.NotificationRequested += notification => NotificationRequested?.Invoke(notification);
    }

    public Task StartAsync()
    {
        Prepare();
        LifecycleStep?.Invoke("StartAsync");
        return Runtime.StartAsync();
    }

    public Task CloseAsync(Func<Task>? drainClient = null, Action? removeForegroundHook = null,
        Action? stopInterface = null) => _close ??= CloseCoreAsync(drainClient, removeForegroundHook, stopInterface);

    private async Task CloseCoreAsync(Func<Task>? drainClient, Action? removeForegroundHook, Action? stopInterface)
    {
        LifecycleStep?.Invoke("DrainRefreshAsync");
        await Runtime.DrainRefreshAsync();
        if (drainClient is not null) await drainClient();
        Step("BeginShutdown", Runtime.BeginShutdown);
        _systemEvents?.RemoveForeground();
        removeForegroundHook?.Invoke();
        Step("SaveShutdownState", Runtime.SaveShutdownState);
        Step("StopMonitoring", Runtime.StopMonitoring);
        stopInterface?.Invoke();
        Step("CompleteShutdown", Runtime.CompleteShutdown);
    }

    private void Step(string name, Action action) { LifecycleStep?.Invoke(name); action(); }
    public void Dispose() { _systemEvents?.Dispose(); _server?.Dispose(); Runtime.Dispose(); }
}
