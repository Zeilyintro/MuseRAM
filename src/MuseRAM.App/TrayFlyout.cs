using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Brushes = System.Windows.Media.Brushes;
using MuseRAM.Engine.Protocol;
using Forms = System.Windows.Forms;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace MuseRAM.App;

/// <summary>
/// Small panel that opens above the tray icon (like Windows quick settings) and closes when it
/// loses focus. It replaces the old compact mode, so the main window never has to change size.
/// </summary>
public sealed class TrayFlyout : Window
{
    private const double ShadowMargin = 16;
    private const double ScreenGap = 8;
    private readonly Border _card;
    private readonly TranslateTransform _offset = new();
    private DateTime _hiddenAtUtc = DateTime.MinValue;

    public TrayFlyout(UIElement content)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SetResourceReference(FontFamilyProperty, UiFont.ResourceKey);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(ForegroundProperty, "TextBrush");

        _card = new Border
        {
            Margin = new Thickness(ShadowMargin),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Child = content,
            RenderTransform = _offset,
            Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 8, Direction = 270, Opacity = 0.2, Color = Colors.Black }
        };
        _card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        _card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        Content = _card;
        InputModality.Attach(this);

        Deactivated += (_, _) => HidePanel();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>
    /// True for a short moment after the panel closed itself. A tray click that arrives right
    /// after (the click that stole focus) should not reopen it.
    /// </summary>
    public bool JustHidden => DateTime.UtcNow - _hiddenAtUtc < TimeSpan.FromMilliseconds(300);

    public void Toggle()
    {
        if (IsVisible) HidePanel();
        else if (!JustHidden) ShowPanel();
    }

    public void ShowPanel(TrayAnchor? anchor = null)
    {
        Opacity = 0;
        if (anchor is not null)
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
            SetWindowPos(handle, IntPtr.Zero, anchor.X, anchor.Y, 0, 0, 0x0001 | 0x0004 | 0x0010);
        }
        Show();
        UpdateLayout();
        PlaceNearTray(anchor);
        Activate();
        Opacity = 1;
        if (!MotionPolicy.Current.IsEnabled) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        _offset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    public void HidePanel()
    {
        if (!IsVisible) return;
        _hiddenAtUtc = DateTime.UtcNow;
        if (!MotionPolicy.Current.IsEnabled)
        {
            Hide();
            return;
        }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(110));
        fade.Completed += (_, _) =>
        {
            Hide();
            _card.BeginAnimation(OpacityProperty, null);
        };
        _offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, TimeSpan.FromMilliseconds(110)));
        _card.BeginAnimation(OpacityProperty, fade);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.ComboBox { IsDropDownOpen: true }) return;
        e.Handled = true;
        HidePanel();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    /// <summary>
    /// Anchors the panel to the edge of the work area next to the taskbar, horizontally centred
    /// on the pointer (which is on the tray icon) and kept inside the screen.
    /// </summary>
    private void PlaceNearTray(TrayAnchor? anchor)
    {
        var cursor = anchor is null ? Forms.Cursor.Position : new System.Drawing.Point(anchor.X, anchor.Y);
        var screen = Forms.Screen.FromPoint(cursor);
        var source = PresentationSource.FromVisual(this);
        var fromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var dpi = GetDpiForWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        if (dpi > 0)
        {
            var scale = InterfacePresentation.ToDips(1, 1, dpi, dpi);
            fromDevice = new Matrix(scale.X, 0, 0, scale.Y, 0, 0);
        }
        var point = fromDevice.Transform(new System.Windows.Point(cursor.X, cursor.Y));
        var workTopLeft = fromDevice.Transform(new System.Windows.Point(screen.WorkingArea.Left, screen.WorkingArea.Top));
        var workBottomRight = fromDevice.Transform(new System.Windows.Point(screen.WorkingArea.Right, screen.WorkingArea.Bottom));
        var boundsTopLeft = fromDevice.Transform(new System.Windows.Point(screen.Bounds.Left, screen.Bounds.Top));
        var boundsBottomRight = fromDevice.Transform(new System.Windows.Point(screen.Bounds.Right, screen.Bounds.Bottom));
        var width = ActualWidth;
        var height = ActualHeight;
        // The shadow margin is transparent, so the visible card may sit closer to the edge.
        var inset = ShadowMargin - ScreenGap;

        var placement = TrayPlacement.Compute(
            point.X, point.Y,
            workTopLeft.X, workTopLeft.Y, workBottomRight.X, workBottomRight.Y,
            boundsTopLeft.X, boundsTopLeft.Y, boundsBottomRight.X, boundsBottomRight.Y,
            width, height, inset);
        Left = placement.Left;
        Top = placement.Top;
    }
}

/// <summary>Where the tray panel goes, given the pointer, the work area and the screen.</summary>
public static class TrayPlacement
{
    public static (double Left, double Top) Compute(
        double pointerX, double pointerY,
        double workLeft, double workTop, double workRight, double workBottom,
        double screenLeft, double screenTop, double screenRight, double screenBottom,
        double width, double height, double inset)
    {
        // The taskbar is on the side where the work area is smaller than the screen.
        var taskbarTop = workTop > screenTop + 1;
        var taskbarLeft = workLeft > screenLeft + 1;
        var taskbarRight = workRight < screenRight - 1;

        double left, top;
        if (taskbarLeft || taskbarRight)
        {
            left = taskbarLeft ? workLeft - inset : workRight - width + inset;
            top = pointerY - height / 2;
        }
        else
        {
            left = pointerX - width / 2;
            top = taskbarTop ? workTop - inset : workBottom - height + inset;
        }

        left = Math.Clamp(left, workLeft - inset, Math.Max(workLeft - inset, workRight - width + inset));
        top = Math.Clamp(top, workTop - inset, Math.Max(workTop - inset, workBottom - height + inset));
        return (Math.Round(left), Math.Round(top));
    }
}
