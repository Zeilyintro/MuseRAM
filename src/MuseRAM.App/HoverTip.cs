using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using ToolTip = System.Windows.Controls.ToolTip;

namespace MuseRAM.App;

/// <summary>
/// Makes every tooltip behave like the chart hover cards: it appears shortly after the pointer
/// arrives, sits just below-right of the cursor so it does not cover what is being pointed at,
/// and glides along as the pointer moves instead of staying where it first opened.
/// </summary>
public static class HoverTip
{
    public const int ShowDelayMilliseconds = 160;

    /// <summary>Gap between the cursor and the card, so the hovered text stays visible.</summary>
    public static readonly Vector CursorGap = new(14, 20);

    private static readonly TimeSpan Glide = TimeSpan.FromMilliseconds(140);
    private static readonly ConditionalWeakTable<ToolTip, Follower> Followers = new();
    private static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        try
        {
            ToolTipService.InitialShowDelayProperty.OverrideMetadata(
                typeof(FrameworkElement), new FrameworkPropertyMetadata(ShowDelayMilliseconds));
            ToolTipService.BetweenShowDelayProperty.OverrideMetadata(
                typeof(FrameworkElement), new FrameworkPropertyMetadata(0));
            ToolTipService.ShowDurationProperty.OverrideMetadata(
                typeof(FrameworkElement), new FrameworkPropertyMetadata(int.MaxValue));
        }
        catch (ArgumentException)
        {
            // Metadata was already sealed for this type; the follow behaviour still applies.
        }
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.ToolTipOpeningEvent,
            new ToolTipEventHandler((_, e) => { if (SmoothScroll.IsScrolling) e.Handled = true; }));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent, new RoutedEventHandler(OnOpened));
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.ClosedEvent, new RoutedEventHandler(OnClosed));
    }

    /// <summary>Card position relative to the hovered element. Exposed for tests.</summary>
    public static Point Anchor(Point pointer) => pointer + CursorGap;

    private static void OnOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ToolTip tip || tip.PlacementTarget is not UIElement owner) return;
        // Tooltips that chose their own placement keep it.
        if (tip.ReadLocalValue(ToolTip.PlacementProperty) != DependencyProperty.UnsetValue &&
            tip.Placement != PlacementMode.Mouse) return;

        Followers.Remove(tip);
        var follower = new Follower(tip, owner);
        Followers.Add(tip, follower);
        follower.Start();
    }

    private static void OnClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ToolTip tip && Followers.TryGetValue(tip, out var follower))
        {
            follower.Stop();
            Followers.Remove(tip);
        }
    }

    private sealed class Follower(ToolTip tip, UIElement owner)
    {
        public void Start()
        {
            var anchor = Anchor(Mouse.GetPosition(owner));
            tip.Placement = PlacementMode.Relative;
            tip.PlacementTarget = owner;
            Set(ToolTip.HorizontalOffsetProperty, anchor.X, animate: false);
            Set(ToolTip.VerticalOffsetProperty, anchor.Y, animate: false);
            owner.MouseMove += OnMouseMove;
        }

        public void Stop()
        {
            owner.MouseMove -= OnMouseMove;
            tip.BeginAnimation(ToolTip.HorizontalOffsetProperty, null);
            tip.BeginAnimation(ToolTip.VerticalOffsetProperty, null);
            tip.ClearValue(ToolTip.PlacementProperty);
            tip.ClearValue(ToolTip.HorizontalOffsetProperty);
            tip.ClearValue(ToolTip.VerticalOffsetProperty);
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            var anchor = Anchor(e.GetPosition(owner));
            Set(ToolTip.HorizontalOffsetProperty, anchor.X, animate: true);
            Set(ToolTip.VerticalOffsetProperty, anchor.Y, animate: true);
        }

        private void Set(DependencyProperty property, double value, bool animate)
        {
            if (!animate || !MotionPolicy.Current.IsEnabled)
            {
                tip.BeginAnimation(property, null);
                tip.SetValue(property, value);
                return;
            }
            tip.BeginAnimation(property, new DoubleAnimation(value, Glide)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            }, HandoffBehavior.SnapshotAndReplace);
        }
    }
}
