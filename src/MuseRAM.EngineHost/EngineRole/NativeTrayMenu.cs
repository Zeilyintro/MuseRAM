using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MuseRAM.App;

internal sealed record NativeTrayMenuItem(uint Id, string Text, bool Enabled);

internal sealed class NativeTrayMenu : IDisposable
{
    internal const uint Open = 1, Optimize = 2, Thaw = 3, Exit = 4, Update = 5;
    private readonly nint Handle;
    private readonly INativeTrayMenuApi _api;
    internal NativeTrayMenu(nint handle, INativeTrayMenuApi? api = null)
    { Handle = handle; _api = api ?? new NativeTrayMenuApi(); }

    /// <param name="updateVersion">Newer version found by the automatic check; adds a first item that opens the update dialog.</param>
    internal static NativeTrayMenuItem[] Build(string language, int frozenCount, bool ready, bool busy, bool closing,
        string? updateVersion = null)
    {
        var state = EngineRoleHost.MenuState(language, frozenCount);
        var items = new List<NativeTrayMenuItem>();
        if (updateVersion is not null && !closing)
            items.Add(new(Update, string.Format(UiTextCatalog.For(UiLanguageCatalog.FromCode(language))["TrayUpdateAvailableFormat"], updateVersion), true));
        items.Add(new(Open, state.Open, true));
        items.Add(new(Optimize, state.Optimize, ready && !busy && !closing));
        if (state.ThawVisible) items.Add(new(Thaw, state.Thaw, ready && !closing));
        items.Add(new(Exit, state.Exit, true));
        return items.ToArray();
    }

    internal uint Show(NativeTrayMenuItem[] items, NativeMethods.Point cursor)
    {
        var menu = _api.Create();
        if (menu == IntPtr.Zero) throw new Win32Exception();
        try
        {
            foreach (var item in items)
                if (!_api.Append(menu, item.Enabled ? 0u : 3u, item.Id, item.Text)) throw new Win32Exception();
            _api.Foreground(Handle);
            // TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY. Windows chooses final placement
            // against the work area before painting; no managed popup/reposition pass exists.
            return _api.Track(menu, 0x0002 | 0x0100 | 0x0080, cursor.X, cursor.Y, Handle);
        }
        finally
        {
            _api.PostNull(Handle);
            _api.Destroy(menu);
        }
    }

    public void Dispose() { }
}

internal interface INativeTrayMenuApi
{
    nint Create();
    bool Append(nint menu, uint flags, nuint id, string text);
    bool Foreground(nint window);
    uint Track(nint menu, uint flags, int x, int y, nint owner);
    bool PostNull(nint window);
    bool Destroy(nint menu);
}

internal sealed class NativeTrayMenuApi : INativeTrayMenuApi
{
    public nint Create() => CreatePopupMenu();
    public bool Append(nint menu, uint flags, nuint id, string text) => AppendMenu(menu, flags, id, text);
    public bool Foreground(nint window) => SetForegroundWindow(window);
    public uint Track(nint menu, uint flags, int x, int y, nint owner) => TrackPopupMenuEx(menu, flags, x, y, owner, 0);
    public bool PostNull(nint window) => PostMessage(window, 0, 0, 0);
    public bool Destroy(nint menu) => DestroyMenu(menu);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
}
