using System.Runtime.InteropServices;

namespace MuseRAM.Core;

/// <summary>
/// MuseRAM's own memory, read cheaply enough to sample every second while the health page is
/// open: one GetProcessMemoryInfo call on the pseudo-handle and the GC's last recorded figures.
/// Process.Refresh and performance counters allocate on every read and would lift the very
/// number being shown.
/// </summary>
public static class SelfMemory
{
    /// <summary>
    /// <paramref name="PrivateWorkingSet"/> is what Task Manager shows in its Memory column.
    /// <paramref name="Reclaimable"/> estimates the part of it the .NET heap has committed but no
    /// longer uses, which it hands back when the system asks; it covers managed memory only, so
    /// it errs low.
    /// </summary>
    public readonly record struct Reading(long PrivateWorkingSet, long Reclaimable);

    public static Reading? Read()
    {
        var counters = new ProcessMemoryCountersEx2 { Size = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>() };
        // PrivateWorkingSetSize needs Windows 10 1809; older systems fail the call with this size.
        if (!GetProcessMemoryInfo(CurrentProcessPseudoHandle, ref counters, counters.Size)) return null;
        var privateWorkingSet = (long)(ulong)counters.PrivateWorkingSetSize;
        if (privateWorkingSet <= 0) return null;
        return new Reading(privateWorkingSet, Reclaimable(GC.GetGCMemoryInfo(), privateWorkingSet));
    }

    /// <summary>Committed by the GC but not holding objects, never more than the working set it is part of.</summary>
    public static long Reclaimable(long committedBytes, long heapSizeBytes, long privateWorkingSet) =>
        Math.Clamp(committedBytes - heapSizeBytes, 0, Math.Max(0, privateWorkingSet));

    private static long Reclaimable(GCMemoryInfo info, long privateWorkingSet) =>
        Reclaimable(info.TotalCommittedBytes, info.HeapSizeBytes, privateWorkingSet);

    private static readonly IntPtr CurrentProcessPseudoHandle = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint Size;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCountersEx2 counters, uint size);
}
