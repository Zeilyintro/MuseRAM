using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Point = System.Windows.Point;

namespace MuseRAM.App;

/// <summary>
/// Moves a tab group's selection pill under the selected tab, sliding between tabs the same
/// way the profile selector does. The pill sits behind the tabs in the same host panel.
/// </summary>
public static class SegmentIndicator
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(200);

    private static readonly DependencyProperty TargetProperty = DependencyProperty.RegisterAttached(
        "Target", typeof(FrameworkElement), typeof(SegmentIndicator), new PropertyMetadata(null));

    public static void MoveTo(FrameworkElement indicator, FrameworkElement target, bool animate)
    {
        var previous = (FrameworkElement?)indicator.GetValue(TargetProperty);
        indicator.SetValue(TargetProperty, target);
        if (previous is null && indicator.Parent is FrameworkElement host)
        {
            // Tab widths change with the language; keep the pill under its tab.
            host.SizeChanged += (_, _) => Place(indicator, animate: false);
        }

        if (!target.IsLoaded || target.ActualWidth <= 0)
        {
            void OnLoaded(object? sender, RoutedEventArgs e)
            {
                target.Loaded -= OnLoaded;
                Place(indicator, animate: false);
            }
            target.Loaded += OnLoaded;
            return;
        }
        Place(indicator, animate && previous is not null && indicator.IsVisible);
    }

    private static void Place(FrameworkElement indicator, bool animate)
    {
        if (indicator.GetValue(TargetProperty) is not FrameworkElement target ||
            indicator.Parent is not UIElement host ||
            target.ActualWidth <= 0) return;
        var left = target.TranslatePoint(new Point(0, 0), host).X;
        var width = target.ActualWidth;
        if (indicator.RenderTransform is not TranslateTransform shift)
        {
            shift = new TranslateTransform();
            indicator.RenderTransform = shift;
        }

        if (animate && MotionPolicy.Current.IsEnabled)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            shift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(left, Duration) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
            indicator.BeginAnimation(FrameworkElement.WidthProperty,
                new DoubleAnimation(width, Duration) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
            return;
        }
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        indicator.BeginAnimation(FrameworkElement.WidthProperty, null);
        shift.X = left;
        indicator.Width = width;
    }
}
