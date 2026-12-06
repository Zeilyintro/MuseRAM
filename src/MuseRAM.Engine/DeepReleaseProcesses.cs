using System.Diagnostics;
using MuseRAM.Core;

namespace MuseRAM.Engine;

internal sealed record DeepReleaseTarget(ProcessSnapshot Process, IReadOnlySet<int> RelatedProcessIds);

// Tests replace this boundary; production reopens and verifies identity before every action.
internal interface IDeepReleaseProcesses
{
    bool Close(DeepReleaseTarget target);
    bool IsRunning(DeepReleaseTarget target);
    void Terminate(DeepReleaseTarget target);
}

internal interface IDeepReleaseProcess : IDisposable
{
    bool HasExited { get; }
    long? StartTimeFileTimeUtc { get; }
    IntPtr MainWindowHandle { get; }
    void CloseMainWindow();
    void Kill();
    void WaitForExit();
}

internal sealed class DeepReleaseProcesses : IDeepReleaseProcesses
{
    internal Func<int, IDeepReleaseProcess> OpenProcess { get; init; } = pid => new SystemProcess(Process.GetProcessById(pid));
    internal Func<int?> ForegroundProcessId { get; init; } = ForegroundProcessProbe.GetProcessId;

    public bool Close(DeepReleaseTarget target)
    {
        try
        {
            using var process = TryOpenSafeDeepReleaseProcess(target);
            if (process is null) return false;
            if (process.MainWindowHandle != IntPtr.Zero) { process.CloseMainWindow(); return false; }
            return true;
        }
        catch { return false; }
    }

    public bool IsRunning(DeepReleaseTarget target)
    {
        try
        {
            using var process = TryOpenSafeDeepReleaseProcess(target);
            return process is not null && !process.HasExited;
        }
        catch { return false; }
    }

    public void Terminate(DeepReleaseTarget target)
    {
        try
        {
            using var process = TryOpenSafeDeepReleaseProcess(target);
            if (process is null) return;
            process.Kill();
            process.WaitForExit();
        }
        catch { }
    }

    private IDeepReleaseProcess? TryOpenSafeDeepReleaseProcess(DeepReleaseTarget target)
    {
        IDeepReleaseProcess? process = null;
        try
        {
            process = OpenProcess(target.Process.ProcessId);
            if (process.HasExited)
            {
                process.Dispose();
                return null;
            }

            long? actualStartTime;
            try { actualStartTime = process.StartTimeFileTimeUtc; }
            catch { actualStartTime = null; }
            var safety = DeepReleaseProcessSafetyPolicy.Evaluate(
                target.Process.StartTimeFileTimeUtc,
                actualStartTime,
                target.RelatedProcessIds,
                ForegroundProcessId());
            if (safety.CanTrim) return process;

            process.Dispose();
            return null;
        }
        catch
        {
            process?.Dispose();
            return null;
        }
    }

    private sealed class SystemProcess(Process process) : IDeepReleaseProcess
    {
        public bool HasExited => process.HasExited;
        public long? StartTimeFileTimeUtc => process.StartTime.ToUniversalTime().ToFileTimeUtc();
        public IntPtr MainWindowHandle => process.MainWindowHandle;
        public void CloseMainWindow() => process.CloseMainWindow();
        public void Kill() => process.Kill(entireProcessTree: false);
        public void WaitForExit() => process.WaitForExit(800);
        public void Dispose() => process.Dispose();
    }
}
