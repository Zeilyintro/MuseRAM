using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Point = System.Windows.Point;

namespace MuseRAM.App;

/// <summary>
/// The one entrance every MuseRAM menu and popup uses (user-confirmed 2026-12-05 on the account
/// menu prototype): fade in while rising 6 px from the anchor side and growing from 0.98 to 1,
/// about 170 ms, ease-out. Popups opt in through <see cref="IsEnabledProperty"/> (set by the shared
/// popup styles); context menus get it through a class handler registered once at startup.
/// </summary>
public static class PopMotion
{
    public const double Offset = 6;
    public const double StartScale = 0.98;
    public static readonly TimeSpan FadeDuration = TimeSpan.FromMilliseconds(160);
    public static readonly TimeSpan MoveDuration = TimeSpan.FromMilliseconds(180);

    private static readonly IEasingFunction Ease = CreateEase();
    private static bool _contextMenusRegistered;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(PopMotion), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    /// <summary>Gives every <see cref="ContextMenu"/> in the process the same entrance.</summary>
    public static void RegisterContextMenus()
    {
        if (_contextMenusRegistered) return;
        _contextMenusRegistered = true;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is ContextMenu menu) PlayWhenPlaced(menu, menu.PlacementTarget as FrameworkElement);
            }));
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Popup popup) return;
        popup.Opened -= Popup_OnOpened;
        if ((bool)e.NewValue) popup.Opened += Popup_OnOpened;
    }

    private static void Popup_OnOpened(object? sender, EventArgs e)
    {
        if (sender is Popup { Child: FrameworkElement child } popup)
            PlayWhenPlaced(child, popup.PlacementTarget as FrameworkElement);
    }

    /// <summary>
    /// Hides the element at once (so no frame shows it at rest) and plays the entrance once the
    /// popup window has its final position, which decides the direction it rises from.
    /// </summary>
    private static void PlayWhenPlaced(FrameworkElement element, FrameworkElement? anchor)
    {
        if (!MotionPolicy.Current.IsEnabled)
        {
            Reset(element);
            return;
        }
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 0;
        element.Dispatcher.BeginInvoke(() => Play(element, OpensUpward(element, anchor)), DispatcherPriority.Loaded);
    }

    private static bool OpensUpward(FrameworkElement element, FrameworkElement? anchor)
    {
        if (anchor is null || !anchor.IsVisible || !element.IsVisible) return false;
        try
        {
            return element.PointToScreen(new Point(0, 0)).Y < anchor.PointToScreen(new Point(0, 0)).Y;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Plays the entrance on an element. <paramref name="upward"/> is true when the element sits
    /// above its anchor (it rises into place); otherwise it drops into place.
    /// </summary>
    public static void Play(FrameworkElement element, bool upward)
    {
        if (!MotionPolicy.Current.IsEnabled)
        {
            Reset(element);
            return;
        }
        var (scale, translate) = EnsureTransforms(element);
        element.RenderTransformOrigin = new Point(0.5, upward ? 1 : 0);
        element.BeginAnimation(UIElement.OpacityProperty, Animate(0, 1, FadeDuration));
        if (scale is null || translate is null) return;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Animate(StartScale, 1, MoveDuration));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Animate(StartScale, 1, MoveDuration));
        translate.BeginAnimation(TranslateTransform.YProperty, Animate(upward ? Offset : -Offset, 0, MoveDuration));
    }

    /// <summary>The matching exit for in-window menus: a quick fade, then <paramref name="completed"/>.</summary>
    public static void PlayExit(FrameworkElement element, Action completed)
    {
        if (!MotionPolicy.Current.IsEnabled)
        {
            completed();
            return;
        }
        var fade = Animate(element.Opacity, 0, TimeSpan.FromMilliseconds(120));
        fade.Completed += (_, _) => completed();
        element.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private static void Reset(FrameworkElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;
    }

    // Only takes over the render transform when nothing else uses it; otherwise the entrance is
    // a plain fade so an existing transform is never replaced.
    private static (ScaleTransform? Scale, TranslateTransform? Translate) EnsureTransforms(FrameworkElement element)
    {
        if (element.RenderTransform is TransformGroup { Children.Count: 2 } group &&
            group.Children[0] is ScaleTransform existingScale &&
            group.Children[1] is TranslateTransform existingTranslate &&
            ReferenceEquals(element.GetValue(OwnedTransformProperty), group))
        {
            return (existingScale, existingTranslate);
        }
        if (element.RenderTransform is not null && element.RenderTransform != Transform.Identity &&
            !element.RenderTransform.Value.IsIdentity)
        {
            return (null, null);
        }
        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform();
        var created = new TransformGroup { Children = { scale, translate } };
        element.RenderTransform = created;
        element.SetValue(OwnedTransformProperty, created);
        return (scale, translate);
    }

    private static readonly DependencyProperty OwnedTransformProperty = DependencyProperty.RegisterAttached(
        "OwnedTransform", typeof(TransformGroup), typeof(PopMotion));

    private static DoubleAnimation Animate(double from, double to, TimeSpan duration) =>
        new(from, to, duration) { EasingFunction = Ease };

    private static IEasingFunction CreateEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }
}
