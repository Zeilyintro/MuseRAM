using System.Windows;
using System.Windows.Shell;

namespace MuseRAM.App;

/// <summary>
/// The window draws its own title bar: the page header doubles as the caption (drag, double-click
/// to maximize) and the window buttons sit at its right end. The window keeps its native caption
/// style underneath, so snapping and the minimize / restore animations stay system-driven.
/// Set <see cref="Enabled"/> to false to return to the plain Windows title bar.
/// </summary>
internal static class CustomTitleBar
{
    public const bool Enabled = true;

    /// <summary>Height of the draggable band: the header row (14px top margin + 64px row).</summary>
    public const double CaptionHeight = 78;
}

public partial class MainWindow
{
    private void InitializeCustomTitleBar()
    {
        if (!CustomTitleBar.Enabled)
        {
            CaptionButtons.Visibility = Visibility.Collapsed;
            return;
        }

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = CustomTitleBar.CaptionHeight,
            ResizeBorderThickness = SystemParameters.WindowResizeBorderThickness,
            // A one-pixel glass edge keeps the DWM frame, which gives the window its shadow and
            // Windows 11 rounded corners.
            GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        CaptionButtons.Visibility = Visibility.Visible;
        // WindowChrome makes the window surface transparent for its glass edge, and WPF renders
        // text on a transparent surface without ClearType (grey, soft-looking text). Put the
        // opaque theme colour back after it and whenever it may reapply (composition / state).
        SourceInitialized += (_, _) =>
        {
            Dispatcher.BeginInvoke(ApplyCompositionBackground, System.Windows.Threading.DispatcherPriority.Loaded);
            if (System.Windows.Interop.HwndSource.FromVisual(this) is System.Windows.Interop.HwndSource source)
            {
                source.AddHook((IntPtr _, int message, IntPtr _, IntPtr _, ref bool _) =>
                {
                    if (message == 0x031E) // WM_DWMCOMPOSITIONCHANGED
                        Dispatcher.BeginInvoke(ApplyCompositionBackground, System.Windows.Threading.DispatcherPriority.Loaded);
                    return IntPtr.Zero;
                });
            }
        };
        StateChanged += (_, _) => Dispatcher.BeginInvoke(ApplyCompositionBackground, System.Windows.Threading.DispatcherPriority.Loaded);
        StateChanged += (_, _) => UpdateMaximizedInset();
        UpdateMaximizedInset();
    }

    /// <summary>
    /// A maximized window extends past the screen by its resize border; pad the content by the
    /// same amount so nothing is cut off at the edges.
    /// </summary>
    private void UpdateMaximizedInset()
    {
        var frame = SystemParameters.WindowResizeBorderThickness;
        var inset = WindowState == WindowState.Maximized
            ? new Thickness(frame.Left + 4, frame.Top + 4, frame.Right + 4, frame.Bottom + 4)
            : new Thickness(0);
        WindowRoot.Margin = inset;
    }
}
