using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MuseRAM.App;

/// <summary>
/// Entrance for content that replaces other content in place (pages, tab panels, the profile
/// editor): a short fade with a slight rise, so a switch reads as a transition, not a cut.
/// </summary>
public static class Reveal
{
    private static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(220);

    public static void Show(UIElement? element, double rise = 8)
    {
        if (element is null || !MotionPolicy.Current.IsEnabled) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Duration) { EasingFunction = ease });
        if (rise <= 0) return;
        if (element.RenderTransform is not TranslateTransform shift)
        {
            // Only take over an unused transform slot.
            if (!ReferenceEquals(element.RenderTransform, Transform.Identity)) return;
            shift = new TranslateTransform();
            element.RenderTransform = shift;
        }
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(rise, 0, Duration) { EasingFunction = ease });
    }
}
