using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MuseRAM.Engine;

internal interface IEngineSystemEvents : IDisposable
{
    void InstallForeground(Action<int> foreground);
    void SubscribeSessionEnding(Action ending);
    void RemoveForeground();
}

// Install/remove on the role owner thread, which must have a native message loop.
internal sealed class EngineSystemEvents(SynchronizationContext context) : IEngineSystemEvents
{
    private delegate void WinEventDelegate(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint threadId, uint time);
    private WinEventDelegate? _callback;
    private IntPtr _hook;
    private SessionEndingEventHandler? _sessionEnding;
    private bool _disposed;

    public void InstallForeground(Action<int> foreground)
    {
        _callback = (_, _, window, _, _, _, _) =>
        {
            if (_disposed || window == IntPtr.Zero) return;
            if (GetWindowThreadProcessId(window, out var pid) == 0 || pid > int.MaxValue) return;
            foreground((int)pid);
        };
        _hook = SetWinEventHook(0x0003, 0x0003, IntPtr.Zero, _callback, 0, 0, 0x0000);
    }

    public void SubscribeSessionEnding(Action ending)
    {
        // SystemEvents can run on its own notification thread. Marshal engine work to its owner.
        _sessionEnding = (_, _) => context.Send(_ => { if (!_disposed) ending(); }, null);
        SystemEvents.SessionEnding += _sessionEnding;
    }

    public void RemoveForeground()
    {
        if (_hook == IntPtr.Zero) return;
        UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveForeground();
        if (_sessionEnding is not null) SystemEvents.SessionEnding -= _sessionEnding;
        _sessionEnding = null;
        _callback = null;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventDelegate callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
}
