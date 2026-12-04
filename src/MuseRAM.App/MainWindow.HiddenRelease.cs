using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MuseRAM.App;

// Release what the hidden main window holds for drawing (setting "release interface memory in
// the tray", on by default). On hide the window content is taken off the window and rendering
// switches to software, so WPF and the graphics driver drop the window's render resources; the
// page objects themselves stay, so the page, scroll offsets, selections and unsaved input are kept.
// Before showing, the content goes back and hardware rendering is restored.
// Measured 2026-12-04 (test copy, diagnostics off, 3 open/close cycles over every page):
// tray private working set 45.9 MB -> 34.5 MB (tray start ~30 MB); window appears ~80 ms later,
// with about two frames of an empty dark window before the content.
public partial class MainWindow
{
    private object? _contentReleasedWhileHidden;

    private void ReleaseInterfaceWhileHidden()
    {
        if (!_settings.ReleaseInterfaceWhenHidden || _exitRequested || IsVisible || Content is null) return;
        try
        {
            CloseManagedPopups();
            _contentReleasedWhileHidden = Content;
            Content = null;
            if (PresentationSource.FromVisual(this) is HwndSource source)
                source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Releasing the hidden window's interface was skipped.", exception);
            RestoreReleasedInterface();
        }
    }

    private void RestoreReleasedInterface()
    {
        if (PresentationSource.FromVisual(this) is HwndSource source &&
            source.CompositionTarget.RenderMode != RenderMode.Default)
            source.CompositionTarget.RenderMode = RenderMode.Default;
        if (_contentReleasedWhileHidden is null) return;
        Content = _contentReleasedWhileHidden;
        _contentReleasedWhileHidden = null;
    }
}
