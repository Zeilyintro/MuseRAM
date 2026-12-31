using System.Runtime.InteropServices;

namespace MuseRAM.Core;

/// <summary>Whole-machine process totals from one process capture.</summary>
public readonly record struct ProcessCaptureTotals(long PrivateWorkingSetBytes, long CompressionStoreBytes, long? RegistryBytes = null);

/// <summary>
/// Where physical memory is, in parts that add up to the total:
/// in use — processes' private pages, kernel pools, the compression store, and everything else
/// in use (shared DLLs and mapped files, drivers, page tables: the remainder); then the modified
/// list (waiting to be written), the standby list (cache, reclaimable) and free/zeroed pages.
/// Without the page lists (no privilege), <see cref="HasLists"/> is false and
/// <see cref="Free"/> holds all available memory.
/// </summary>
public sealed record MemoryComposition(
    long Total,
    long Processes,
    long Kernel,
    long Compression,
    long SharedOther,
    long Modified,
    long Standby,
    long Free,
    bool HasLists)
{
    public static MemoryComposition Compose(
        long total,
        long available,
        ProcessCaptureTotals processes,
        long kernelBytes,
        MemoryListCounts? lists)
    {
        long modified = 0, standby = 0, free;
        if (lists is { } counts)
        {
            modified = counts.ModifiedBytes;
            standby = counts.StandbyBytes;
            free = counts.FreeBytes;
        }
        else
        {
            free = available;
        }
        var inUse = Math.Max(0, total - modified - standby - free);
        // Measured parts never exceed what is in use; the remainder is shared and everything else.
        var compression = Math.Min(Math.Max(0, processes.CompressionStoreBytes), inUse);
        var privatePages = Math.Min(Math.Max(0, processes.PrivateWorkingSetBytes), inUse - compression);
        var kernel = Math.Min(Math.Max(0, kernelBytes), inUse - compression - privatePages);
        var sharedOther = inUse - compression - privatePages - kernel;
        return new MemoryComposition(total, privatePages, kernel, compression, sharedOther, modified, standby, free, lists is not null);
    }
}

/// <summary>Page list sizes from <c>SystemMemoryListInformation</c>, in bytes.</summary>
public readonly record struct MemoryListCounts(long ModifiedBytes, long StandbyBytes, long FreeBytes, long LowPriorityStandbyBytes = 0);

/// <summary>
/// Reads the page lists (standby, modified, free/zeroed) the way RAMMap does, and the kernel pool
/// sizes. The list query needs SeProfileSingleProcessPrivilege, which an elevated process can
/// enable; MuseRAM runs elevated. One cheap call each, no per-process work.
/// </summary>
public sealed class MemoryCompositionReader
{
    private const int SystemMemoryListInformationClass = 80;
    private bool? _privilegeEnabled;

    public MemoryListCounts? ReadLists()
    {
        _privilegeEnabled ??= TryEnablePrivilege("SeProfileSingleProcessPrivilege");
        if (_privilegeEnabled != true) return null;
        var size = Marshal.SizeOf<SystemMemoryListInformation>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQuerySystemInformation(SystemMemoryListInformationClass, buffer, (uint)size, out _) != 0) return null;
            var info = Marshal.PtrToStructure<SystemMemoryListInformation>(buffer);
            long page = Environment.SystemPageSize;
            long standby = 0;
            for (var priority = 0; priority < 8; priority++) standby += (long)(ulong)info.PageCountByPriority[priority];
            return new MemoryListCounts(
                (long)((ulong)info.ModifiedPageCount + (ulong)info.ModifiedNoWritePageCount) * page,
                standby * page,
                (long)((ulong)info.ZeroPageCount + (ulong)info.FreePageCount) * page,
                (long)(ulong)info.PageCountByPriority[0] * page);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Paged plus non-paged pool, in bytes; 0 when unavailable.</summary>
    public long ReadKernelBytes()
    {
        var info = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        if (!GetPerformanceInfo(ref info, info.Size)) return 0;
        return (long)((ulong)info.KernelPaged + (ulong)info.KernelNonpaged) * (long)(ulong)info.PageSize;
    }

    public MemoryComposition? Read(MemorySnapshot memory, ProcessCaptureTotals totals)
    {
        if (memory.TotalPhysicalBytes == 0) return null;
        try
        {
            return MemoryComposition.Compose(
                (long)memory.TotalPhysicalBytes,
                (long)memory.AvailablePhysicalBytes,
                totals,
                ReadKernelBytes(),
                ReadLists());
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        {
            return null;
        }
    }

    internal static bool TryEnablePrivilege(string name)
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token)) return false;
            try
            {
                if (!LookupPrivilegeValue(null, name, out var luid)) return false;
                var privileges = new TokenPrivileges { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
                if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero)) return false;
                // Succeeds without granting when the account lacks the privilege.
                return Marshal.GetLastWin32Error() == 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemMemoryListInformation
    {
        public UIntPtr ZeroPageCount;
        public UIntPtr FreePageCount;
        public UIntPtr ModifiedPageCount;
        public UIntPtr ModifiedNoWritePageCount;
        public UIntPtr BadPageCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public UIntPtr[] PageCountByPriority;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public UIntPtr[] RepurposedPagesByPriority;
        public UIntPtr ModifiedPageCountPageFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public UIntPtr CommitTotal;
        public UIntPtr CommitLimit;
        public UIntPtr CommitPeak;
        public UIntPtr PhysicalTotal;
        public UIntPtr PhysicalAvailable;
        public UIntPtr SystemCache;
        public UIntPtr KernelTotal;
        public UIntPtr KernelPaged;
        public UIntPtr KernelNonpaged;
        public UIntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    // TOKEN_PRIVILEGES with one LUID_AND_ATTRIBUTES: the LUID is two DWORDs, 4-byte aligned, so
    // the struct must be packed to 4 (a plain long would add padding and the privilege would
    // silently not be enabled).
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, uint length, out uint returnLength);

    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo", SetLastError = true)]
    private static extern bool GetPerformanceInfo(ref PerformanceInformation information, uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, uint length, IntPtr previous, IntPtr returnLength);
}
