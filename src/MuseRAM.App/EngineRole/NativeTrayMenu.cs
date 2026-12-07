using System.ComponentModel;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace MuseRAM.App;

internal sealed record NativeTrayMenuItem(uint Id, string Text, bool Enabled);

internal sealed class NativeTrayMenu : Forms.NativeWindow, IDisposable
{
    internal const uint Open = 1, Optimize = 2, Thaw = 3, Exit = 4;
    internal NativeTrayMenu() => CreateHandle(new Forms.CreateParams { Caption = "MuseRAM engine messages" });

    internal static NativeTrayMenuItem[] Build(string language, int frozenCount, bool ready, bool busy, bool closing)
    {
        var state = EngineRoleHost.MenuState(language, frozenCount);
        var items = new List<NativeTrayMenuItem>
        {
            new(Open, state.Open, true), new(Optimize, state.Optimize, ready && !busy && !closing)
        };
        if (state.ThawVisible) items.Add(new(Thaw, state.Thaw, ready && !closing));
        items.Add(new(Exit, state.Exit, true));
        return items.ToArray();
    }

    internal uint Show(NativeTrayMenuItem[] items, System.Drawing.Point cursor)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) throw new Win32Exception();
        try
        {
            foreach (var item in items)
                if (!AppendMenu(menu, item.Enabled ? 0u : 3u, item.Id, item.Text)) throw new Win32Exception();
            SetForegroundWindow(Handle);
            // TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY. Windows chooses final placement
            // against the work area before painting; no managed popup/reposition pass exists.
            return TrackPopupMenuEx(menu, 0x0002 | 0x0100 | 0x0080, cursor.X, cursor.Y, Handle, IntPtr.Zero);
        }
        finally
        {
            PostMessage(Handle, 0, IntPtr.Zero, IntPtr.Zero);
            DestroyMenu(menu);
        }
    }

    public void Dispose() => DestroyHandle();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
}
