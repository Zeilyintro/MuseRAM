using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private long _interfaceConnectedAt;
    private long _interfaceWindowCreatedAt;
    private InterfaceStartupTiming? _interfaceStartupTiming;
    private InterfaceConstructionTiming? _interfaceConstructionTiming;
    private bool _changingPresentation;
    private readonly List<Action> _cancelOpenTimings = new();

    internal void SetInterfaceTiming(long connectedAt, long createdAt, InterfaceStartupTiming? startup = null)
    { _interfaceConnectedAt = connectedAt; _interfaceWindowCreatedAt = createdAt; _interfaceStartupTiming = startup; }

    internal void PresentInterface(InterfaceOpenRequest request, bool toggle = false)
    {
        if (request.Trigger == InterfaceOpenTriggers.Update) RequestUpdatePrompt();
        _changingPresentation = true;
        try
        {
            var action = InterfacePresentation.Action(request.Flyout, toggle, _trayFlyout?.IsVisible == true,
                _trayFlyout?.JustHidden == true);
            InterfacePresentation.Present(action, showMain: () =>
            {
                TimeInterfaceFrame(this, request.Id);
                RestoreFromExternalActivation();
            }, showFlyout: () =>
            {
                if (_trayFlyout is null) return;
                TimeInterfaceFrame(_trayFlyout, request.Id);
                _trayFlyout.ShowPanel(request.Anchor);
            }, hideFlyout: () => _trayFlyout?.HidePanel(), cancel: () => CancelInterfaceOpen(request.Id));
        }
        finally
        {
            _changingPresentation = false;
            RefreshInterfaceActivity();
            ExitInterfaceIfHidden();
        }
    }

    private void TimeInterfaceFrame(Window target, long id)
    {
        EventHandler? render = null;
        DependencyPropertyChangedEventHandler? visibility = null;
        var layoutReady = target.IsVisible && target.IsArrangeValid;
        EventHandler? layout = null;
        Action cancel = () =>
        {
            CompositionTarget.Rendering -= render;
            target.LayoutUpdated -= layout;
            target.IsVisibleChanged -= visibility;
        };
        layout = (_, _) => layoutReady = target.IsVisible;
        visibility = (_, _) => { if (!target.IsVisible) { cancel(); _cancelOpenTimings.Remove(cancel); CancelInterfaceOpen(id); } };
        render = (_, _) =>
        {
            if (!target.IsVisible || !layoutReady) return;
            cancel();
            _cancelOpenTimings.Remove(cancel);
            // Rendering runs before submission. Complete on the following dispatcher turn,
            // after WPF has submitted this frame (same proxy as page-switch diagnostics).
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (target.IsVisible && !_exitRequested)
                    _ = _engineClient!.InterfaceOpenedAsync(new(id, _interfaceConnectedAt,
                        _interfaceWindowCreatedAt, Stopwatch.GetTimestamp(), Program.EnteredAt,
                        _interfaceConstructionTiming, _interfaceStartupTiming));
            }, DispatcherPriority.Background);
        };
        _cancelOpenTimings.Add(cancel);
        target.LayoutUpdated += layout;
        target.IsVisibleChanged += visibility;
        CompositionTarget.Rendering += render;
        target.InvalidateVisual();
    }

    private void CancelInterfaceOpen(long id) =>
        _ = _engineClient!.InterfaceOpenedAsync(new(id, 0, 0, 0));

    private void ExitInterfaceIfHidden()
    {
        if (!IsInterfaceRole || _exitRequested) return;
        if (InterfacePresentation.ShouldExit(IsVisible, _trayFlyout?.IsVisible == true, _changingPresentation,
            _settings.KeepInterfaceProcessWhenClosed))
            CloseInterface();
    }

    private bool _interfaceTimersStarted;
    private readonly InterfaceRetention _interfaceRetention = new();

    private void RefreshInterfaceActivity()
    {
        if (!IsInterfaceRole || _exitRequested) return;
        var visible = IsVisible || _trayFlyout?.IsVisible == true;
        _interfaceRetention.Update(visible, _changingPresentation, _settings.KeepInterfaceProcessWhenClosed,
            ScheduleSelfTrim, _selfTrimTimer.Stop);
        if (visible)
        {
            if (!_interfaceTimersStarted) return;
            _memoryTimer.Start();
            _actionCountdownTimer.Start();
            if (_settings.DiagnosticDataCollectionEnabled) StartResponsivenessMonitoring();
        }
        else
        {
            _memoryTimer.Stop();
            _actionCountdownTimer.Stop();
            StopResponsivenessMonitoring();
            if (_healthBadgeStartupTimer?.IsEnabled == true)
            {
                _healthBadgeStartupTimer.Stop();
                _hiddenStale |= HiddenStale.HealthBadge;
            }
        }
    }

    private void HideInterfaceMain()
    {
        Hide();
        ExitInterfaceIfHidden();
    }
}
