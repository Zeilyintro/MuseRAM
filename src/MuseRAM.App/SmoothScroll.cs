using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MuseRAM.App;

/// <summary>
/// Mouse-wheel scrolling that glides instead of jumping. Each wheel notch moves a target; every
/// rendered frame closes a fixed share of the remaining distance (exponential smoothing), so
/// quick successive notches accumulate into one continuous motion with no restart jolt, in
/// either direction. Applies to ScrollViewers that scroll in pixels; the innermost viewer that
/// can still move takes the wheel, like native scrolling.
/// </summary>
public static class SmoothScroll
{
    /// <summary>
    /// Time constant of the glide: about 95% of the way after three of these (~135 ms). Was 75 ms
    /// (~225 ms), which the user found too floaty once frames were smooth (2026-11-27).
    /// </summary>
    public const double SmoothingMilliseconds = 45;

    private static readonly Dictionary<ScrollViewer, Glide> Active = new();
    private static bool _installed;
    private static bool _hooked;
    private static DateTime _lastWheel = DateTime.MinValue;
    private static TimeSpan _lastFrame;
    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();

    /// <summary>
    /// True while a wheel scroll is still settling. Rows slide under a still cursor then, and
    /// opening a tooltip for each one (a new popup window every time) makes scrolling stutter.
    /// </summary>
    public static bool IsScrolling => Active.Count > 0 || DateTime.UtcNow - _lastWheel < TimeSpan.FromMilliseconds(250);

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnPreviewMouseWheel));
        // Grabbing the scroll bar or clicking stops a glide so the two never fight.
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler((sender, _) => Active.Remove((ScrollViewer)sender)));
    }

    /// <summary>Pixels moved per wheel notch (Windows "lines per notch" × a comfortable line height).</summary>
    public static double StepPerNotch => Math.Max(1, SystemParameters.WheelScrollLines) * 20;

    /// <summary>Where a wheel turn should take the viewer. Exposed for tests.</summary>
    public static double NextTarget(double from, int wheelDelta, double scrollableHeight) =>
        Math.Clamp(from - wheelDelta / 120d * StepPerNotch, 0, Math.Max(0, scrollableHeight));

    /// <summary>
    /// A classic wheel notch is exactly 120 (or a multiple when Windows coalesces quick turns);
    /// anything else comes from a touchpad or a high-resolution wheel. Exposed for tests.
    /// </summary>
    public static bool IsPrecisionDelta(int wheelDelta) => wheelDelta != 0 && wheelDelta % 120 != 0;

    /// <summary>Share of the remaining distance covered in a frame of <paramref name="milliseconds"/>. Exposed for tests.</summary>
    public static double FrameShare(double milliseconds) =>
        1 - Math.Exp(-Math.Max(0, milliseconds) / SmoothingMilliseconds);

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not ScrollViewer viewer) return;
        if (!MotionPolicy.Current.IsEnabled || Keyboard.Modifiers != ModifierKeys.None) return;
        // Tunnelling reaches outer viewers first; let the innermost one that can move handle it.
        if (!ReferenceEquals(InnermostScrollable(e.OriginalSource as DependencyObject, e.Delta), viewer)) return;
        if (ScrollsByItem(viewer)) return;

        _lastWheel = DateTime.UtcNow;
        e.Handled = true;
        if (IsPrecisionDelta(e.Delta))
        {
            // Touchpads and high-resolution wheels send many small deltas that already describe
            // the motion; easing them as well makes the page trail behind the fingers.
            var glidingTarget = Active.TryGetValue(viewer, out var running) ? running.Target : viewer.VerticalOffset;
            Active.Remove(viewer);
            viewer.ScrollToVerticalOffset(NextTarget(glidingTarget, e.Delta, viewer.ScrollableHeight));
            return;
        }
        var from = Active.TryGetValue(viewer, out var glide) ? glide.Target : viewer.VerticalOffset;
        var next = NextTarget(from, e.Delta, viewer.ScrollableHeight);
        if (Math.Abs(next - viewer.VerticalOffset) < 0.5) return;
        if (glide is null)
        {
            glide = new Glide { Position = viewer.VerticalOffset };
            Active[viewer] = glide;
        }
        glide.Target = next;
        if (_hooked) return;
        _hooked = true;
        _lastFrame = TimeSpan.Zero;
        _glideFrames = 0;
        _glideSlowFrames = 0;
        _glideMaxFrameMs = 0;
        _glideStartedAt = TimeSpan.Zero;
        _glideViewerName = viewer.Name;
        CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>True while a wheel glide is animating; periodic page refreshes wait for it.</summary>
    public static bool IsGliding => _hooked;

    /// <summary>Raised when the last active glide ends, so deferred refreshes can catch up.</summary>
    public static event Action? GlideEnded;

    /// <summary>Called once per glide with a one-line frame summary (diagnostics, 2026-12-05).</summary>
    public static Action<string>? GlideFinished { get; set; }
    private static int _glideFrames;
    private static int _glideSlowFrames;
    private static double _glideMaxFrameMs;
    private static TimeSpan _glideStartedAt;
    private static string _glideViewerName = string.Empty;

    private static void OnRendering(object? sender, EventArgs e)
    {
        // Wall-clock time, not RenderingTime: WPF also raises Rendering for render passes without an
        // animation tick, where RenderingTime repeats. Skipping those left the frame unchanged, so
        // nothing was committed and WPF fell back to its 60 Hz timer: a ~16 ms hitch every few
        // frames on a 180 Hz screen (ETW, 2026-12-08). Every pass now moves the glide by the time
        // that really passed.
        var now = Stopwatch.GetElapsedTime(ClockOrigin);
        var elapsed = _lastFrame == TimeSpan.Zero ? 16 : (now - _lastFrame).TotalMilliseconds;
        if (elapsed <= 0) return;
        if (_lastFrame != TimeSpan.Zero)
        {
            _glideFrames++;
            if (elapsed > 25) _glideSlowFrames++;
            if (elapsed > _glideMaxFrameMs) _glideMaxFrameMs = elapsed;
        }
        else _glideStartedAt = now;
        _lastFrame = now;
        var share = FrameShare(Math.Min(elapsed, 50));
        foreach (var (viewer, glide) in Active.ToArray())
        {
            // Someone else moved it (scroll bar, keyboard, code): hand control back.
            if (Math.Abs(viewer.VerticalOffset - glide.Position) > 2 || !viewer.IsVisible)
            {
                Active.Remove(viewer);
                continue;
            }
            var target = Math.Min(glide.Target, viewer.ScrollableHeight);
            var remaining = target - glide.Position;
            glide.Position = Math.Abs(remaining) < 0.5 ? target : glide.Position + remaining * share;
            viewer.ScrollToVerticalOffset(glide.Position);
            if (glide.Position == target) Active.Remove(viewer);
        }
        if (Active.Count > 0) return;
        CompositionTarget.Rendering -= OnRendering;
        _hooked = false;
        GlideEnded?.Invoke();
        var durationMs = (now - _glideStartedAt).TotalMilliseconds;
        if (_glideFrames > 0 && durationMs > 0)
            GlideFinished?.Invoke(
                $"Scroll glide {(_glideViewerName.Length > 0 ? _glideViewerName : "?")}: {_glideFrames} frames in {durationMs:0} ms " +
                $"({_glideFrames * 1000 / durationMs:0} fps), over 25 ms {_glideSlowFrames}, longest {_glideMaxFrameMs:0} ms.");
    }

    private static ScrollViewer? InnermostScrollable(DependencyObject? source, int delta)
    {
        for (var current = source; current is not null; current = Parent(current))
        {
            if (current is not ScrollViewer viewer) continue;
            // A horizontal-only strip (e.g. the stable-anchor summary) owns the wheel itself.
            if (viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled && viewer.ScrollableWidth > 0) return viewer;
            if (viewer.ScrollableHeight <= 0) continue;
            var gliding = Active.TryGetValue(viewer, out var glide);
            var position = gliding ? glide!.Target : viewer.VerticalOffset;
            var canMove = delta > 0 ? position > 0 : position < viewer.ScrollableHeight;
            if (canMove) return viewer;
            // Still sliding towards the edge the wheel points at: keep the notch here. Passing it on
            // let WPF's own wheel handling jump straight to the edge mid-glide (2026-11-27).
            if (gliding && IsGlidingTowards(glide!, viewer, delta)) return viewer;
        }
        return null;
    }

    private static bool IsGlidingTowards(Glide glide, ScrollViewer viewer, int delta) =>
        IsStillGlidingTowardsEdge(glide.Position, glide.Target, viewer.ScrollableHeight, delta);

    /// <summary>
    /// True while a glide has not yet reached the edge that a wheel turn of <paramref name="delta"/>
    /// points at (positive delta scrolls up). Exposed for tests.
    /// </summary>
    public static bool IsStillGlidingTowardsEdge(double position, double target, double scrollableHeight, int delta) =>
        delta > 0
            ? target <= 0 && position > 0.5
            : target >= scrollableHeight && position < scrollableHeight - 0.5;

    private static DependencyObject? Parent(DependencyObject current) =>
        current is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);

    /// <summary>
    /// Item-based lists report offsets in rows; leave those to WPF. The unit belongs to the list
    /// that owns this ScrollViewer (its templated parent), not to inner panels such as a
    /// DataGrid's column header row, which always uses item units.
    /// </summary>
    private static bool ScrollsByItem(ScrollViewer viewer)
    {
        if (!viewer.CanContentScroll) return false;
        if (viewer.TemplatedParent is not ItemsControl owner) return true;
        return VirtualizingPanel.GetScrollUnit(owner) == ScrollUnit.Item;
    }

    private sealed class Glide
    {
        public double Position { get; set; }
        public double Target { get; set; }
    }
}
