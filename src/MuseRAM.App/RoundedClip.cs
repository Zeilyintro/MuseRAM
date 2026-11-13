using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MuseRAM.App;

/// <summary>
/// Clips a Border's content to its rounded corners. WPF only rounds the border itself, so a
/// header or row background inside a rounded table would otherwise poke out at the corners.
/// </summary>
public static class RoundedClip
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(RoundedClip), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border border) return;
        border.SizeChanged -= Border_OnSizeChanged;
        if ((bool)e.NewValue)
        {
            border.SizeChanged += Border_OnSizeChanged;
            Apply(border);
        }
        else
        {
            border.Clip = null;
        }
    }

    private static void Border_OnSizeChanged(object sender, SizeChangedEventArgs e) => Apply((Border)sender);

    private static void Apply(Border border)
    {
        var radius = border.CornerRadius.TopLeft;
        border.Clip = border.ActualWidth > 0 && border.ActualHeight > 0
            ? new RectangleGeometry(new Rect(0, 0, border.ActualWidth, border.ActualHeight), radius, radius)
            : null;
    }
}
