using System.Diagnostics;

namespace MuseRAM.App;

internal interface IInterfaceProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
}

internal sealed class InterfaceProcessController(Func<IInterfaceProcess> start, Action activate) : IDisposable
{
    private IInterfaceProcess? _process;
    internal bool Connected { get; set; }
    internal int? ProcessId => _process?.Id;

    internal void Open()
    {
        if (_process?.HasExited == true)
        {
            _process.Dispose();
            _process = null;
            Connected = false;
        }
        if (Connected) { activate(); return; }
        if (_process is not null) return;
        _process = start();
    }

    internal void ProcessExited()
    {
        _process?.Dispose();
        _process = null;
        Connected = false;
    }

    internal static IInterfaceProcess Start(string pipeName, SynchronizationContext context, Action exited)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        info.ArgumentList.Add("--ui");
        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(pipeName);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start MuseRAM interface.");
        process.Exited += (_, _) => context.Post(_ => exited(), null);
        process.EnableRaisingEvents = true;
        return new ProcessHandle(process);
    }

    public void Dispose() => ProcessExited();

    private sealed class ProcessHandle(Process process) : IInterfaceProcess
    {
        public int Id => process.Id;
        public bool HasExited => process.HasExited;
        public void Dispose() => process.Dispose();
    }
}
