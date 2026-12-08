using System.Diagnostics;
using System.Globalization;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

internal interface IInterfaceProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
}

internal sealed class InterfaceProcessController : IDisposable
{
    private readonly Func<InterfaceOpenRequest?, IInterfaceProcess> _start;
    private readonly Action<InterfaceOpenRequest?> _activate;
    private InterfaceOpenRequest? _pendingMain;
    internal InterfaceProcessController(Func<IInterfaceProcess> start, Action activate)
        : this(_ => start(), _ => activate()) { }
    internal InterfaceProcessController(Func<InterfaceOpenRequest?, IInterfaceProcess> start, Action<InterfaceOpenRequest?> activate)
    { _start = start; _activate = activate; }
    private IInterfaceProcess? _process;
    internal bool Connected { get; set; }
    internal int? ProcessId => _process?.Id;

    internal void Open() => Open(null);

    internal bool Open(InterfaceOpenRequest? request)
    {
        if (_process?.HasExited == true)
        {
            _process.Dispose();
            _process = null;
            Connected = false;
        }
        if (Connected)
        {
            // The engine owns the tray click's foreground right; hand it to the window process so the
            // panel or main window can activate (the panel hides on deactivation and needs focus).
            if (_process is { } running) AllowSetForegroundWindow(running.Id);
            _activate(request);
            return true;
        }
        if (_process is not null)
        {
            if (request is { Flyout: false }) _pendingMain = request;
            return false;
        }
        _process = _start(request);
        return true;
    }

    internal InterfaceOpenRequest? TakePendingMain()
    { var pending = _pendingMain; _pendingMain = null; return pending; }

    internal void ProcessExited()
    {
        _process?.Dispose();
        _process = null;
        _pendingMain = null;
        Connected = false;
    }

    internal static IInterfaceProcess Start(string pipeName, SynchronizationContext context, Action exited, InterfaceOpenRequest? request = null)
    {
        var interfacePath = InterfacePayload.EnsureAvailable();
        if (!DesktopRuntimeCheck.EnsureForInterface(interfacePath))
        {
            // Not started: report it as already exited so the next tray click checks again.
            context.Post(_ => exited(), null);
            return new NotStartedProcess();
        }
        var info = new ProcessStartInfo(interfacePath) { UseShellExecute = false };
        info.ArgumentList.Add("--ui");
        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(pipeName);
        if (request is not null)
        {
            info.ArgumentList.Add("--open-id");
            info.ArgumentList.Add(request.Id.ToString(CultureInfo.InvariantCulture));
            if (request.Flyout) info.ArgumentList.Add("--flyout");
            if (request.Trigger == InterfaceOpenTriggers.Update) info.ArgumentList.Add("--open-update");
            if (request.Anchor is { } anchor)
            {
                info.ArgumentList.Add("--anchor");
                info.ArgumentList.Add($"{anchor.X.ToString(CultureInfo.InvariantCulture)},{anchor.Y.ToString(CultureInfo.InvariantCulture)}");
            }
        }
        var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start MuseRAM interface.");
        process.Exited += (_, _) => context.Post(_ => exited(), null);
        process.EnableRaisingEvents = true;
        return new ProcessHandle(process);
    }

    public void Dispose() => ProcessExited();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private sealed class NotStartedProcess : IInterfaceProcess
    {
        public int Id => 0;
        public bool HasExited => true;
        public void Dispose() { }
    }

    private sealed class ProcessHandle(Process process) : IInterfaceProcess
    {
        public int Id => process.Id;
        public bool HasExited => process.HasExited;
        public void Dispose() => process.Dispose();
    }
}
