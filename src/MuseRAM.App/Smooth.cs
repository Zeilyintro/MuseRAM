using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Control = System.Windows.Controls.Control;
using Panel = System.Windows.Controls.Panel;

namespace MuseRAM.App;

/// <summary>
/// Background that fades between values instead of switching instantly. Templates set
/// <c>local:Smooth.Background</c> (base value and trigger setters alike) in place of
/// <c>Background</c>; the element then paints with its own brush whose colour is animated
/// to each new target. Theme changes repaint immediately so a theme crossfade drives it.
/// </summary>
public static class Smooth
{
    public static readonly TimeSpan Duration = TimeSpan.FromMilliseconds(170);

    public static readonly DependencyProperty BackgroundProperty = DependencyProperty.RegisterAttached(
        "Background", typeof(Brush), typeof(Smooth), new PropertyMetadata(null, OnBackgroundChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(SmoothState), typeof(Smooth), new PropertyMetadata(null));

    public static Brush? GetBackground(DependencyObject element) => (Brush?)element.GetValue(BackgroundProperty);

    public static void SetBackground(DependencyObject element, Brush? value) => element.SetValue(BackgroundProperty, value);

    /// <summary>Start colour for a fade; transparent ends keep the other end's hue so nothing flashes grey.</summary>
    public static (Color From, Color To) FadeEnds(Color from, Color to)
    {
        if (from.A == 0) from = Color.FromArgb(0, to.R, to.G, to.B);
        if (to.A == 0) to = Color.FromArgb(0, from.R, from.G, from.B);
        return (from, to);
    }

    private static void OnBackgroundChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var target = TargetProperty(d);
        if (target is null) return;
        var state = (SmoothState?)d.GetValue(StateProperty);
        if (state is null)
        {
            state = new SmoothState();
            d.SetValue(StateProperty, state);
        }

        state.Watch(e.NewValue as Brush, d, target);
        Repaint(d, target, state, animate: true);
    }

    private static void Repaint(DependencyObject d, DependencyProperty target, SmoothState state, bool animate)
    {
        var source = state.Source;
        if (source is not SolidColorBrush solid)
        {
            // Gradients and "no background" cannot be blended; show them as they are.
            state.Display?.BeginAnimation(SolidColorBrush.ColorProperty, null);
            state.Display = null;
            d.SetValue(target, source);
            return;
        }

        var to = solid.Color;
        if (state.Display is null || !ReferenceEquals(d.GetValue(target), state.Display))
        {
            var start = d.GetValue(target) is SolidColorBrush current ? current.Color : Color.FromArgb(0, to.R, to.G, to.B);
            state.Display = new SolidColorBrush(start);
            d.SetValue(target, state.Display);
        }

        var display = state.Display;
        // Only fade what can be seen; data-driven colour changes in a hidden window jump.
        var loaded = d is FrameworkElement { IsLoaded: true, IsVisible: true };
        if (!animate || !loaded || !MotionPolicy.Current.IsEnabled)
        {
            display.BeginAnimation(SolidColorBrush.ColorProperty, null);
            display.Color = to;
            return;
        }

        var (from, end) = FadeEnds(display.Color, to);
        display.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(from, end, Duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private static DependencyProperty? TargetProperty(DependencyObject d) => d switch
    {
        Border => Border.BackgroundProperty,
        Panel => Panel.BackgroundProperty,
        Control => Control.BackgroundProperty,
        TextBlock => TextBlock.BackgroundProperty,
        _ => null
    };

    private sealed class SmoothState
    {
        private WeakRepaint? _listener;

        public Brush? Source { get; private set; }
        public SolidColorBrush? Display { get; set; }

        /// <summary>Follows in-place colour changes of shared theme brushes.</summary>
        public void Watch(Brush? source, DependencyObject element, DependencyProperty target)
        {
            _listener?.Detach();
            _listener = null;
            Source = source;
            if (source is { IsFrozen: false })
                _listener = new WeakRepaint(source, element, target, this);
        }
    }

    /// <summary>
    /// Theme brushes live for the whole session, so they must not keep discarded list rows
    /// alive; the listener only holds the element weakly and drops itself once it is gone.
    /// </summary>
    private sealed class WeakRepaint
    {
        private readonly Brush _source;
        private readonly WeakReference<DependencyObject> _element;
        private readonly DependencyProperty _target;
        private readonly WeakReference<SmoothState> _state;

        public WeakRepaint(Brush source, DependencyObject element, DependencyProperty target, SmoothState state)
        {
            _source = source;
            _element = new WeakReference<DependencyObject>(element);
            _target = target;
            _state = new WeakReference<SmoothState>(state);
            _source.Changed += OnChanged;
        }

        public void Detach() => _source.Changed -= OnChanged;

        private void OnChanged(object? sender, EventArgs e)
        {
            if (!_element.TryGetTarget(out var element) || !_state.TryGetTarget(out var state))
            {
                Detach();
                return;
            }
            Repaint(element, _target, state, animate: false);
        }
    }
}
