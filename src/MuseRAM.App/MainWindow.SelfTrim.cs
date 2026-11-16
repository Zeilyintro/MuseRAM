using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace MuseRAM.App;

// Once the main window has gone to the tray, give back what the hidden UI no longer needs:
// a compacting GC (the managed heap is small, so the pause is a few milliseconds) and one trim
// of MuseRAM's own working set. Trimmed pages normally stay on the standby list and fault back
// in quickly when the window is shown again. Monitoring and optimization keep running unchanged.
public partial class MainWindow
{
    private static readonly TimeSpan SelfTrimDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SelfTrimStartupDelay = TimeSpan.FromSeconds(20);
    private readonly DispatcherTimer _selfTrimTimer = new(DispatcherPriority.Background);

    private void InitializeSelfTrim()
    {
        _selfTrimTimer.Tick += (_, _) => RunSelfTrim();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) _selfTrimTimer.Stop();
            else ScheduleSelfTrim(SelfTrimDelay);
        };
        // Started straight into the tray: the window was never visible, so trim after startup settles.
        if (_startHidden) ScheduleSelfTrim(SelfTrimStartupDelay);
    }

    private void ScheduleSelfTrim(TimeSpan delay)
    {
        _selfTrimTimer.Stop();
        _selfTrimTimer.Interval = delay;
        _selfTrimTimer.Start();
    }

    private void RunSelfTrim()
    {
        if (IsVisible || _exitRequested)
        {
            _selfTrimTimer.Stop();
            return;
        }
        // Wait while an optimization runs or the tray panel is open; keep checking until it can run
        // (a long optimization must not cost the whole hidden period its trim).
        if (_state.IsBusy || _trayFlyout?.IsVisible == true) return;
        _selfTrimTimer.Stop();
        try
        {
            var before = GC.GetTotalMemory(false);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            using var process = Process.GetCurrentProcess();
            var trimmed = EmptyWorkingSet(process.Handle);
            _diagnosticLog.Info(
                $"Self trim after hiding: managed {before / 1048576d:0.0} -> {GC.GetTotalMemory(false) / 1048576d:0.0} MB, " +
                $"working set trimmed={trimmed}.");
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Self trim after hiding was skipped.", exception);
        }
    }

    /// <summary>
    /// While hidden, collect gen0 right after each process sample. Each sample leaves ~1-2 MB of
    /// garbage; left to the default budget the GC walks through ~15 MB of fresh pages before
    /// collecting, which is most of the rebound after the trim. Measured over 6 minutes hidden:
    /// private working set ~42 -> ~34 MB, GC pause +1.5 ms per minute, managed heap stable.
    /// </summary>
    private void CollectAfterHiddenSample()
    {
        if (IsVisible || _exitRequested) return;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);
}
