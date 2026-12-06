using System.Diagnostics;
using System.Windows.Media;

namespace MuseRAM.App;

// Page-switch timing (2026-12-05): the user feels a hitch when opening Protection and Memory Health.
// One log line per switch splits the wait into the synchronous work in SelectNavigation (including
// the pages' IsVisibleChanged handlers), the first layout pass, and the first rendered frame.
public partial class MainWindow
{
    private int _pageSwitchTimingVersion;

    // Per-sample page refreshes skipped during a wheel glide (2026-12-05: nearly every glide had one
    // 28-67 ms frame, up to 207 ms on Protection, from the 3 s sample landing mid-scroll).
    private bool _sampleRefreshDeferred;

    private void InitializePageTiming()
    {
        AddHandler(System.Windows.UIElement.PreviewMouseWheelEvent,
            new System.Windows.Input.MouseWheelEventHandler((_, _) =>
                Dispatcher.BeginInvoke(() => UpdateProcessSubscription(recordTransitions: false), System.Windows.Threading.DispatcherPriority.Input)),
            handledEventsToo: true);
        SmoothScroll.GlideFinished = line => _diagnosticLog.Info(line);
        SmoothScroll.GlideEnded += () =>
        {
            UpdateProcessSubscription(recordTransitions: _sampleRefreshDeferred);
            if (!_sampleRefreshDeferred) return;
            _sampleRefreshDeferred = false;
            // After the glide's last frame, not inside it.
            Dispatcher.BeginInvoke(() =>
            {
                RefreshProtectedList();
                UpdateVisibleProcessCollections();
            }, System.Windows.Threading.DispatcherPriority.Background);
        };
    }

    private void TimePageSwitch(string pageName, Stopwatch started)
    {
        var version = ++_pageSwitchTimingVersion;
        var handlersMs = started.Elapsed.TotalMilliseconds;
        var layoutMs = -1d;
        EventHandler? onLayout = null;
        EventHandler? onRender = null;
        onLayout = (_, _) =>
        {
            LayoutUpdated -= onLayout;
            layoutMs = started.Elapsed.TotalMilliseconds;
        };
        onRender = (_, _) =>
        {
            if (layoutMs < 0) return;
            CompositionTarget.Rendering -= onRender;
            if (version != _pageSwitchTimingVersion) return;
            _diagnosticLog.Info(
                $"Page switch to {pageName}: handlers {handlersMs:0} ms, layout done {layoutMs:0} ms, " +
                $"first frame {started.Elapsed.TotalMilliseconds:0} ms.");
        };
        LayoutUpdated += onLayout;
        CompositionTarget.Rendering += onRender;
    }
}
