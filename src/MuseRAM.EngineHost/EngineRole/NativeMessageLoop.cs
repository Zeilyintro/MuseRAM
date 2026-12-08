using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace MuseRAM.App;

// A hidden top-level window: Explorer broadcasts TaskbarCreated only to top-level windows.
// Keep callbacks rooted until both the HWND and its registered class have been destroyed.
internal sealed class NativeMessageLoop : SynchronizationContext, IDisposable
{
    internal const uint WorkMessage = 0x8001, TrayMessage = 0x8002;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private readonly Queue<(SendOrPostCallback Callback, object? State, ExecutionContext? Execution)> _queue = new();
    private readonly object _gate = new();
    private readonly NativeMethods.WindowProcedure _procedure;
    private readonly string _className = "MuseRAM.Engine." + Guid.NewGuid().ToString("N");
    private readonly Dictionary<nuint, NativeMessageTimer> _timers = new();
    private nuint _nextTimer;
    private bool _disposed, _running, _quit;
    internal nint Handle { get; private set; }
    internal uint TaskbarCreated { get; }
    internal event Action<uint, nuint, nint>? Message;
    internal Action<Exception> ExceptionHandler { get; set; } = NativeThreadException.Handle;

    internal NativeMessageLoop()
    {
        _procedure = WindowProc;
        var windowClass = new NativeMethods.WindowClass
        {
            Size = (uint)Marshal.SizeOf<NativeMethods.WindowClass>(),
            Procedure = Marshal.GetFunctionPointerForDelegate(_procedure),
            Instance = NativeMethods.GetModuleHandle(null), ClassName = _className
        };
        if (NativeMethods.RegisterClassEx(ref windowClass) == 0) throw new Win32Exception();
        Handle = NativeMethods.CreateWindowEx(0x80, _className, "MuseRAM engine messages", 0,
            0, 0, 0, 0, 0, 0, windowClass.Instance, 0);
        if (Handle == 0)
        {
            var error = new Win32Exception();
            NativeMethods.UnregisterClass(_className, windowClass.Instance);
            throw error;
        }
        TaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        // The engine runs elevated; without this, UIPI drops TaskbarCreated broadcast by a
        // non-elevated shell (Explorer restarting, or a replacement tray such as MyDock starting),
        // and the icon never comes back. MSGFLT_ALLOW = 1.
        if (TaskbarCreated != 0) _ = NativeMethods.ChangeWindowMessageFilterEx(Handle, TaskbarCreated, 1, 0);
    }

    public override SynchronizationContext CreateCopy() => this;
    public override void Post(SendOrPostCallback callback, object? state)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _queue.Enqueue((callback, state, ExecutionContext.Capture()));
            if (!NativeMethods.PostMessage(Handle, WorkMessage, 0, 0)) throw new Win32Exception();
        }
    }

    public override void Send(SendOrPostCallback callback, object? state)
    {
        if (Environment.CurrentManagedThreadId == _owner) { callback(state); return; }
        using var completed = new ManualResetEventSlim();
        ExceptionDispatchInfo? error = null;
        Post(value =>
        {
            try { callback(value); }
            catch (Exception exception) { error = ExceptionDispatchInfo.Capture(exception); }
            finally { completed.Set(); }
        }, state);
        completed.Wait();
        error?.Throw();
    }

    internal void Drain()
    {
        VerifyThread();
        while (true)
        {
            (SendOrPostCallback Callback, object? State, ExecutionContext? Execution) work;
            lock (_gate)
            {
                if (_queue.Count == 0) return;
                work = _queue.Dequeue();
            }
            try
            {
                if (work.Execution is null)
                {
                    var previous = Current;
                    SetSynchronizationContext(this);
                    try { work.Callback(work.State); }
                    finally { SetSynchronizationContext(previous); }
                }
                else ExecutionContext.Run(work.Execution, _ =>
                {
                    // Flow AsyncLocal/security/culture like Control.BeginInvoke, but never
                    // borrow the posting thread's synchronization context.
                    var previous = Current;
                    SetSynchronizationContext(this);
                    try { work.Callback(work.State); }
                    finally { SetSynchronizationContext(previous); }
                }, null);
            }
            catch (Exception exception) when (!Debugger.IsAttached) { ExceptionHandler(exception); }
        }
    }

    internal void Run()
    {
        VerifyThread();
        _running = true;
        try
        {
            while (!_quit)
            {
                var result = NativeMethods.GetMessage(out var message, 0, 0, 0);
                if (result == -1) throw new Win32Exception();
                if (result == 0) break;
                NativeMethods.TranslateMessage(ref message);
                NativeMethods.DispatchMessage(ref message);
            }
            Drain();
            NativeMethods.PeekMessage(out _, 0, 0x12, 0x12, 1);
        }
        finally { _running = false; }
    }

    internal void ExitThread()
    {
        VerifyThread();
        Drain();
        _quit = true;
        if (_running) NativeMethods.PostQuitMessage(0);
    }

    // Like DoEvents, this also dispatches timers and native tray messages during async shutdown.
    internal void PumpUntil(Task task)
    {
        VerifyThread();
        while (!task.IsCompleted)
        {
            Drain();
            while (NativeMethods.PeekMessage(out var message, 0, 0, 0, 1))
            {
                if (message.Id == 0x12) continue;
                NativeMethods.TranslateMessage(ref message);
                NativeMethods.DispatchMessage(ref message);
            }
            if (!task.IsCompleted) NativeMethods.MsgWaitForMultipleObjectsEx(0, 0, 10, 0x4FF, 4);
        }
        Drain();
        task.GetAwaiter().GetResult();
    }

    internal nuint AddTimer(NativeMessageTimer timer) { VerifyThread(); var id = ++_nextTimer; _timers.Add(id, timer); return id; }
    internal void RemoveTimer(nuint id) { VerifyThread(); _timers.Remove(id); }
    internal void VerifyThread()
    {
        if (Environment.CurrentManagedThreadId != _owner) throw new InvalidOperationException("The engine window belongs to another thread.");
    }

    private nint WindowProc(nint window, uint message, nuint wParam, nint lParam)
    {
        try
        {
            if (message == WorkMessage) { Drain(); return 0; }
            if (message == 0x113 && _timers.TryGetValue(wParam, out var timer)) { timer.OnTick(); return 0; }
            Message?.Invoke(message, wParam, lParam);
        }
        catch (Exception exception) when (!Debugger.IsAttached) { ExceptionHandler(exception); }
        return NativeMethods.DefWindowProc(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        VerifyThread();
        while (true)
        {
            Drain();
            lock (_gate)
            {
                if (_disposed) return;
                if (_queue.Count != 0) continue;
                _disposed = true;
                break;
            }
        }
        foreach (var timer in _timers.Values.ToArray()) timer.Dispose();
        NativeMethods.DestroyWindow(Handle);
        Handle = 0;
        NativeMethods.UnregisterClass(_className, NativeMethods.GetModuleHandle(null));
        GC.KeepAlive(_procedure);
    }
}

internal sealed class NativeMessageTimer : IDisposable
{
    private readonly NativeMessageLoop _loop;
    private nuint _id;
    private int _interval;
    public bool Enabled { get; private set; }
    public int Interval
    {
        get => _interval;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _loop.VerifyThread();
            if (_interval == value) return;
            _interval = value;
            if (Enabled) { Stop(); Start(); }
        }
    }
    internal NativeMessageTimer(NativeMessageLoop loop, int interval)
    { _loop = loop; Interval = interval; }
    internal event EventHandler? Tick;
    public void Start()
    {
        _loop.VerifyThread();
        if (Enabled) return;
        _id = _loop.AddTimer(this);
        if (NativeMethods.SetTimer(_loop.Handle, _id, (uint)_interval, 0) == 0)
        { _loop.RemoveTimer(_id); _id = 0; throw new Win32Exception(); }
        Enabled = true;
    }
    public void Stop()
    {
        _loop.VerifyThread();
        if (!Enabled) return;
        NativeMethods.KillTimer(_loop.Handle, _id);
        _loop.RemoveTimer(_id);
        _id = 0;
        Enabled = false;
    }
    internal void OnTick() { if (Enabled) Tick?.Invoke(this, EventArgs.Empty); }
    public void Dispose() => Stop();
}

internal static class NativeEngineEnvironment
{
    internal static void SetDpiAwareness()
    {
        // Same OS branches and unsupported-V2 fallback as WinForms ScaleHelper.
        // An already configured process can reject the call; WinForms also leaves it unchanged.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
            NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.IsValidDpiAwarenessContext(-4) ? -4 : -2);
        else if (OperatingSystem.IsWindowsVersionAtLeast(6, 3)) NativeMethods.SetProcessDpiAwareness(2);
        else NativeMethods.SetProcessDPIAware();
    }
}

internal static class NativeMethods
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct WindowClass
    {
        internal uint Size, Style;
        internal nint Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? MenuName, ClassName;
        internal nint SmallIcon;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] internal struct WindowMessage
    { internal nint Window; internal uint Id; internal nuint WParam; internal nint LParam; internal uint Time; internal Point Point; internal uint Private; }
    // LibraryImport requires AllowUnsafeBlocks in the application project. That project is
    // outside this change's allowed files; these blittable Win32 declarations can migrate directly.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")] internal static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW", SetLastError = true)] internal static extern ushort RegisterClassEx(ref WindowClass value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "UnregisterClassW")] internal static extern bool UnregisterClass(string name, nint instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW", SetLastError = true)] internal static extern nint CreateWindowEx(uint extended, string name, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] internal static extern nint DefWindowProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] internal static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)] internal static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)] internal static extern int GetMessage(out WindowMessage message, nint window, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW")] internal static extern bool PeekMessage(out WindowMessage message, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] internal static extern bool TranslateMessage(ref WindowMessage message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] internal static extern nint DispatchMessage(ref WindowMessage message);
    [DllImport("user32.dll")] internal static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] internal static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles, uint timeout, uint wakeMask, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")] internal static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool ChangeWindowMessageFilterEx(nint window, uint message, uint action, nint changeInfo);
    [DllImport("user32.dll", SetLastError = true)] internal static extern nuint SetTimer(nint window, nuint id, uint interval, nint callback);
    [DllImport("user32.dll")] internal static extern bool KillTimer(nint window, nuint id);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] internal static extern bool SetProcessDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] internal static extern bool IsValidDpiAwarenessContext(nint context);
    [DllImport("shcore.dll")] internal static extern int SetProcessDpiAwareness(int awareness);
    [DllImport("user32.dll")] internal static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")] internal static extern int MessageBox(nint owner, string text, string title, uint flags);
}
