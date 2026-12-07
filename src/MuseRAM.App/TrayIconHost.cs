using System.Drawing;
using MuseRAM.Engine;
using Forms = System.Windows.Forms;

namespace MuseRAM.App;

internal sealed class TrayIconHost : IDisposable
{
    private readonly Forms.NotifyIcon _trayIcon;
    private readonly TrayMemoryIconController _trayMemoryIconController = new();
    // Borrowed from MainWindow; the window disposes it after this host.
    private readonly Icon _applicationIcon;
    private readonly IDiagnosticWriter _diagnosticLog;
    private bool _trayMemoryIconFailureLogged;

    public TrayIconHost(Icon applicationIcon, IDiagnosticWriter diagnosticLog)
    {
        _applicationIcon = applicationIcon;
        _diagnosticLog = diagnosticLog;
        _trayIcon = new Forms.NotifyIcon { Text = "MuseRAM", Icon = _applicationIcon, Visible = true };
        _trayIcon.MouseClick += (sender, args) => Clicked?.Invoke(sender, args);
        _trayIcon.DoubleClick += (sender, args) => DoubleClicked?.Invoke(sender, args);
    }

    public event Forms.MouseEventHandler? Clicked;
    public event EventHandler? DoubleClicked;

    public void UpdateTrayMemoryIcon(bool enabled, int? percent, string tooltip)
    {
        try
        {
            _trayMemoryIconController.Apply(
                _trayIcon,
                _applicationIcon,
                enabled,
                percent,
                tooltip);
            _trayMemoryIconFailureLogged = false;
        }
        catch (Exception exception)
        {
            _trayIcon.Icon = _applicationIcon;
            if (_trayMemoryIconFailureLogged) return;
            _trayMemoryIconFailureLogged = true;
            _diagnosticLog.Warning("Unable to update the tray memory icon.", exception);
        }
    }

    public void ShowBalloonTip(int timeout, string title, string message, Forms.ToolTipIcon icon) =>
        _trayIcon.ShowBalloonTip(timeout, title, message, icon);

    public void Dispose()
    {
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayMemoryIconController.Dispose();
    }
}
