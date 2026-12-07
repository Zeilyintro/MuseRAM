using System.Windows;

namespace MuseRAM.App;

// Tray panel wiring. The panel's controls are declared in MainWindow.xaml (CompactShell) so all
// existing synchronisation code keeps addressing them by name; here they move into their window.
public partial class MainWindow
{
    private TrayFlyout? _trayFlyout;

    private void InitializeTrayFlyout()
    {
        if (CompactShell.Parent is System.Windows.Controls.Panel host) host.Children.Remove(CompactShell);
        CompactShell.Visibility = Visibility.Visible;
        _trayFlyout = new TrayFlyout(CompactShell) { DataContext = _state };
        _trayFlyout.IsVisibleChanged += async (_, _) =>
        {
            UpdateProcessSubscription();
            _ = _engineClient?.SetWindowVisibleAsync(IsVisible || _trayFlyout.IsVisible);
            RefreshSpinnerActivity();
            RefreshInterfaceActivity();
            if (!_trayFlyout.IsVisible)
            {
                if (IsInterfaceRole && !_exitRequested) await _engineClient!.FlyoutHiddenAsync();
                ExitInterfaceIfHidden();
            }
        };
        Closed += (_, _) => _trayFlyout?.Close();
    }

    private void ToggleTrayFlyout() => _trayFlyout?.Toggle();

    private void TrayPanelOpenMainWindow_OnClick(object sender, RoutedEventArgs e)
    {
        // Show the main window before hiding the panel, so visibility never reaches zero.
        if (IsInterfaceRole) _ = _engineClient!.RequestInterfaceOpenAsync();
        else { RestoreFromTray(); _trayFlyout?.HidePanel(); }
    }
}
