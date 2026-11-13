using System.Windows;
using System.Windows.Media;
using Control = System.Windows.Controls.Control;

namespace MuseRAM.App;

/// <summary>
/// Placeholder shown in place of an empty list: icon, a short title and one line on what to do
/// next. Bind <see cref="Count"/> to the item count of the list; it hides once there are rows.
/// </summary>
public sealed class EmptyState : Control
{
    public static readonly DependencyProperty CountProperty = DependencyProperty.Register(
        nameof(Count), typeof(int), typeof(EmptyState),
        new PropertyMetadata(0, (d, e) => ((EmptyState)d).Visibility = VisibilityFor((int)e.NewValue)));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(EmptyState), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(EmptyState), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(Geometry), typeof(EmptyState), new PropertyMetadata(null));

    static EmptyState()
    {
        FocusableProperty.OverrideMetadata(typeof(EmptyState), new FrameworkPropertyMetadata(false));
        IsHitTestVisibleProperty.OverrideMetadata(typeof(EmptyState), new FrameworkPropertyMetadata(false));
    }

    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }

    /// <summary>Visible only while the list has no rows. Exposed for tests.</summary>
    public static Visibility VisibilityFor(int count) => count > 0 ? Visibility.Collapsed : Visibility.Visible;
}
