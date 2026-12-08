using System.Text;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MuseRAM.App;

internal enum NativeTrayButton { Left, Right, Middle }
internal enum NativeBalloonIcon : uint { None, Info, Warning, Error }

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct NativeNotifyIconData
{
    internal uint Size;
    internal nint Window;
    internal uint Id, Flags, Callback;
    internal nint Icon;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tip;
    internal uint State, StateMask;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Info;
    internal uint Timeout;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string InfoTitle;
    internal NativeBalloonIcon InfoFlags;
    internal Guid Guid;
    internal nint BalloonIcon;
}

internal interface INativeTrayShell
{
    bool Notify(uint operation, ref NativeNotifyIconData data);
}
internal sealed class NativeTrayShell : INativeTrayShell
{
    public bool Notify(uint operation, ref NativeNotifyIconData data) => Shell_NotifyIcon(operation, ref data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    private static extern bool Shell_NotifyIcon(uint operation, ref NativeNotifyIconData data);
}

internal sealed class NativeTrayIconHost : IDisposable
{
    private readonly NativeMessageLoop _loop;
    private readonly INativeTrayShell _shell;
    private readonly IDiagnosticWriter _log;
    private readonly Func<nint> _loadApplicationIcon;
    private nint _applicationIcon, _dynamicIcon;
    private string _tip = "MuseRAM";
    private int? _percent;
    private bool _doubleClick, _added, _disposed, _failureLogged, _readdLogged;
    internal event Action<NativeTrayButton>? Clicked;
    internal event EventHandler? DoubleClicked;

    internal NativeTrayIconHost(NativeMessageLoop loop, IDiagnosticWriter log,
        INativeTrayShell? shell = null, Func<nint>? loadApplicationIcon = null)
    {
        _loop = loop; _log = log; _shell = shell ?? new NativeTrayShell();
        _loadApplicationIcon = loadApplicationIcon ?? (() => NativeApplicationIcon.Load(loop.Handle));
        _applicationIcon = _loadApplicationIcon();
        try { Update(); _loop.Message += OnMessage; }
        catch { NativeApplicationIcon.Destroy(_applicationIcon); throw; }
    }

    private NativeNotifyIconData Data(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NativeNotifyIconData>(), Window = _loop.Handle, Id = 1,
        Flags = flags, Callback = NativeMessageLoop.TrayMessage,
        Icon = _dynamicIcon != 0 ? _dynamicIcon : _applicationIcon, Tip = _tip,
        Info = string.Empty, InfoTitle = string.Empty
    };
    private void Update()
    {
        var data = Data(1 | 2 | 4);
        if (_added && !_shell.Notify(1u, ref data))
        {
            // MODIFY fails when the shell no longer has the icon (Explorer or a replacement tray
            // restarted and its TaskbarCreated never reached us): add it again. This runs on every
            // memory tick, so the icon comes back within seconds.
            if (_shell.Notify(0u, ref data) && !_readdLogged)
            {
                _readdLogged = true;
                _log.Info("Tray icon was missing from the shell and has been added again.");
            }
            return;
        }
        if (!_added) _lastAddSucceeded = _shell.Notify(0u, ref data);
        // NotifyIcon also remembers an attempted ADD even when Explorer is not ready.
        _added = true;
    }
    private bool _lastAddSucceeded;

    internal void UpdateTrayMemoryIcon(bool enabled, int? percent, string tooltip)
    {
        _tip = tooltip[..Math.Min(63, tooltip.Length)];
        try
        {
            var normalized = enabled && percent.HasValue ? Math.Clamp(percent.Value, 0, 100) : (int?)null;
            if (_percent != normalized)
            {
                var next = normalized.HasValue ? NativeMemoryIcon.CreateIcon(normalized.Value) : 0;
                var previous = _dynamicIcon;
                _dynamicIcon = next;
                _percent = normalized;
                try { Update(); }
                finally { NativeApplicationIcon.Destroy(previous); }
            }
            else Update();
            _failureLogged = false;
        }
        catch (Exception exception)
        {
            var previous = _dynamicIcon;
            _dynamicIcon = 0; _percent = null;
            try { Update(); }
            finally { NativeApplicationIcon.Destroy(previous); }
            if (_failureLogged) return;
            _failureLogged = true;
            _log.Warning("Unable to update the tray memory icon.", exception);
        }
    }

    internal void ShowBalloonTip(int timeout, string title, string message, NativeBalloonIcon icon)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(timeout);
        if (string.IsNullOrEmpty(message)) throw new ArgumentException("Balloon text must not be empty.", nameof(message));
        if ((uint)icon > 3) throw new InvalidEnumArgumentException(nameof(icon), (int)icon, typeof(NativeBalloonIcon));
        if (!_added) return;
        var data = Data(0x10);
        data.InfoTitle = title[..Math.Min(63, title.Length)];
        data.Info = message[..Math.Min(255, message.Length)];
        data.Timeout = (uint)timeout; data.InfoFlags = icon;
        _shell.Notify(1, ref data);
    }

    internal void OnMessage(uint message, nuint wParam, nint lParam)
    {
        if (_disposed) return;
        if (message == _loop.TaskbarCreated)
        {
            // After an Explorer restart this ADD brings the icon back. When a replacement tray such
            // as MyDock restarts, Explorer still has the icon and refuses the ADD as a duplicate;
            // that is fine, MyDock reads the existing icon back by itself. Never remove first:
            // MyDock then treats it as a new icon and forgets its position.
            _added = false; ReloadApplicationIcon();
            _log.Info($"TaskbarCreated received; tray icon add {(_lastAddSucceeded ? "accepted" : "refused (already present)")}.");
            return;
        }
        if (message is 0x2E0 or 0x7E or 0x1A) { ReloadApplicationIcon(); return; }
        if (message != NativeMessageLoop.TrayMessage || wParam != 1) return;
        var button = (uint)lParam switch
        {
            0x202 or 0x203 => NativeTrayButton.Left,
            0x205 or 0x206 => NativeTrayButton.Right,
            _ => NativeTrayButton.Middle
        };
        if ((uint)lParam is 0x203 or 0x206 or 0x209)
        { DoubleClicked?.Invoke(this, EventArgs.Empty); _doubleClick = true; }
        else if ((uint)lParam is 0x202 or 0x205 or 0x208)
        {
            if (!_doubleClick) Clicked?.Invoke(button);
            _doubleClick = false;
        }
    }
    private void ReloadApplicationIcon()
    {
        var next = _loadApplicationIcon();
        var previous = _applicationIcon;
        _applicationIcon = next;
        try { Update(); }
        finally { NativeApplicationIcon.Destroy(previous); }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loop.Message -= OnMessage;
        try { if (_added) { var data = Data(1 | 2 | 4); _shell.Notify(2, ref data); _added = false; } }
        finally { NativeApplicationIcon.Destroy(_dynamicIcon); NativeApplicationIcon.Destroy(_applicationIcon); _dynamicIcon = _applicationIcon = 0; }
    }
}

internal static class NativeApplicationIcon
{
    internal static nint Load(nint window)
    {
        // Same source as the WinForms build (Icon.ExtractAssociatedIcon): the exe's associated
        // large icon, which the taskbar scales down. Measured 2026-12-07 at 120 DPI: this looks
        // sharper than asking for the 20 px small size, which the resource lacks.
        _ = window;
        var path = Environment.ProcessPath;
        ushort index = 0;
        var icon = string.IsNullOrWhiteSpace(path) ? 0 : ExtractAssociatedIcon(0, new StringBuilder(path, 260), ref index);
        if (icon == 0) icon = CopyIcon(LoadIcon(0, 32512));
        if (icon == 0) throw new Win32Exception();
        return icon;
    }
    internal static void Destroy(nint icon) { if (icon != 0) DestroyIcon(icon); }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "ExtractAssociatedIconW")]
    private static extern nint ExtractAssociatedIcon(nint instance, StringBuilder path, ref ushort index);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll")] private static extern nint CopyIcon(nint icon);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
