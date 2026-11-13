using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using ListBox = System.Windows.Controls.ListBox;

namespace MuseRAM.App;

/// <summary>
/// Selection highlight for short lists that slides from the old row to the new one, like the
/// sidebar. The ListBox template provides a Canvas named "GlideLayer" behind the items; rows
/// themselves keep a transparent background when selected.
/// </summary>
public static class ListGlide
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(220);

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(ListGlide), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list || !(bool)e.NewValue) return;
        list.SelectionChanged += (_, _) => Queue(list, animate: true);
        list.Loaded += (_, _) => Queue(list, animate: false);
        list.SizeChanged += (_, _) => Queue(list, animate: false);
    }

    // Rows may not exist yet when the selection changes (the list was just refilled).
    private static void Queue(ListBox list, bool animate) =>
        list.Dispatcher.BeginInvoke(() => Place(list, animate), System.Windows.Threading.DispatcherPriority.Loaded);

    private static void Place(ListBox list, bool animate)
    {
        if (list.Template?.FindName("GlideLayer", list) is not Canvas layer ||
            list.Template.FindName("GlideIndicator", list) is not FrameworkElement indicator) return;
        if (list.SelectedItem is null ||
            list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) is not FrameworkElement row ||
            row.ActualHeight <= 0)
        {
            indicator.Visibility = Visibility.Collapsed;
            return;
        }

        var origin = row.TranslatePoint(new System.Windows.Point(0, 0), layer);
        var wasHidden = indicator.Visibility != Visibility.Visible;
        indicator.Visibility = Visibility.Visible;
        indicator.Width = row.ActualWidth;
        if (!animate || wasHidden || !MotionPolicy.Current.IsEnabled)
        {
            indicator.BeginAnimation(Canvas.TopProperty, null);
            indicator.BeginAnimation(FrameworkElement.HeightProperty, null);
            Canvas.SetLeft(indicator, origin.X);
            Canvas.SetTop(indicator, origin.Y);
            indicator.Height = row.ActualHeight;
            return;
        }
        Canvas.SetLeft(indicator, origin.X);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        indicator.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(origin.Y, Duration) { EasingFunction = ease },
            HandoffBehavior.SnapshotAndReplace);
        indicator.BeginAnimation(FrameworkElement.HeightProperty, new DoubleAnimation(row.ActualHeight, Duration) { EasingFunction = ease },
            HandoffBehavior.SnapshotAndReplace);
    }
}
