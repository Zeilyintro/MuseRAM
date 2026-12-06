using System.Windows;
using System.Windows.Threading;
using Size = System.Windows.Size;

namespace MuseRAM.App;

/// <summary>
/// Window size: a first start picks a comfortable size from the screen, later starts reuse the
/// size the user left the window at, and Settings can put it back to the default.
/// </summary>
public static class WindowSizePolicy
{
    /// <summary>Default window size (with the sidebar collapsed), chosen by hand on a real screen.</summary>
    public const double DefaultWidth = 1082;
    public const double DefaultHeight = 779;

    /// <summary>The default size, shrunk to fit small work areas. Never below the window minimum.</summary>
    public static Size Default(Size workArea, double minWidth, double minHeight) =>
        Fit(new Size(DefaultWidth, DefaultHeight), workArea, minWidth, minHeight);

    /// <summary>A saved or default size, shrunk to fit the work area with a small margin.</summary>
    public static Size Fit(Size size, Size workArea, double minWidth, double minHeight) => new(
        Math.Max(minWidth, Math.Min(size.Width, workArea.Width - 40)),
        Math.Max(minHeight, Math.Min(size.Height, workArea.Height - 40)));

    public static bool IsUsable(double? width, double? height) =>
        width is > 0 and < 20000 && height is > 0 and < 20000;
}

public partial class MainWindow
{
    private DispatcherTimer? _windowSizeSaveTimer;

    private void InitializeWindowSize()
    {
        var workArea = new Size(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
        var size = WindowSizePolicy.IsUsable(_settings.WindowWidth, _settings.WindowHeight)
            ? WindowSizePolicy.Fit(new Size(_settings.WindowWidth!.Value, _settings.WindowHeight!.Value), workArea, MinWidth, MinHeight)
            : WindowSizePolicy.Default(workArea, MinWidth, MinHeight);
        Width = size.Width;
        Height = size.Height;

        _windowSizeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _windowSizeSaveTimer.Tick += async (_, _) =>
        {
            _windowSizeSaveTimer.Stop();
            await SaveWindowSizeAsync();
        };
        SizeChanged += (_, _) =>
        {
            // Only a size the user dragged to counts; maximizing or minimizing does not.
            if (!IsLoaded || WindowState != WindowState.Normal) return;
            _windowSizeSaveTimer.Stop();
            _windowSizeSaveTimer.Start();
        };
    }

    private async Task SaveWindowSizeAsync()
    {
        if (WindowState != WindowState.Normal) return;
        var width = Math.Round(ActualWidth);
        var height = Math.Round(ActualHeight);
        if (_settings.WindowWidth == width && _settings.WindowHeight == height && _engineClient?.HasPendingSettingsCommands != true) return;
        await TryUpdateSettingsAsync(settings =>
        {
            settings.WindowWidth = width;
            settings.WindowHeight = height;
        });
    }

    private async void ResetWindowSize_OnClick(object sender, RoutedEventArgs e)
    {
        _windowSizeSaveTimer?.Stop();
        if (!await TryUpdateSettingsAsync(settings =>
            {
                settings.WindowWidth = null;
                settings.WindowHeight = null;
            })) return;
        var area = SystemParameters.WorkArea;
        var size = WindowSizePolicy.Default(new Size(area.Width, area.Height), MinWidth, MinHeight);
        WindowState = WindowState.Normal;
        Width = size.Width;
        Height = size.Height;
        Left = area.Left + (area.Width - size.Width) / 2;
        Top = area.Top + (area.Height - size.Height) / 2;
        // The resize above must not be saved back as a user choice.
        _ = Dispatcher.BeginInvoke(() => _windowSizeSaveTimer?.Stop(), DispatcherPriority.ContextIdle);
        ShowToast(T("WindowSizeReset"), kind: ToastKind.Success);
    }
}
