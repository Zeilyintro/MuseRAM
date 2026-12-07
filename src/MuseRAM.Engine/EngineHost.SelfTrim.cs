using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace MuseRAM.Engine;

public static class SelfMemoryTrim
{
    public static void Run(IDiagnosticWriter diagnosticLog)
    {
        try
        {
            var before = GC.GetTotalMemory(false);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            using var process = Process.GetCurrentProcess();
            var trimmed = EmptyWorkingSet(process.Handle);
            diagnosticLog.Info(
                $"Self trim after hiding: managed {before / 1048576d:0.0} -> {GC.GetTotalMemory(false) / 1048576d:0.0} MB, " +
                $"working set trimmed={trimmed}.");
        }
        catch (Exception exception)
        {
            diagnosticLog.Warning("Self trim after hiding was skipped.", exception);
        }
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);
}
