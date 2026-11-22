using System.Runtime.InteropServices;

namespace MuseRAM.Core;

/// <summary>
/// One <c>NtQuerySystemInformation(SystemProcessInformation)</c> call per capture into a reused,
/// pinned buffer. It returns, for every process at once, what the sampler used to collect with a
/// <see cref="System.Diagnostics.Process"/> object, a Toolhelp snapshot and four
/// <c>OpenProcess</c> calls per process: name, parent, creation time, CPU time, working set and
/// I/O transfer counts, plus private bytes and handle count. <see cref="System.Diagnostics.Process.GetProcesses()"/> reads the same
/// structure, so the values are the same; this only skips the per-call array, the per-thread
/// objects and the extra handles.
/// </summary>
internal sealed class SystemProcessQuery
{
    private const int SystemProcessInformationClass = 5;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const int MaximumBufferBytes = 64 * 1024 * 1024;
    private byte[] _buffer = GC.AllocateUninitializedArray<byte>(512 * 1024, pinned: true);
    private int _length;

    /// <summary>Fills <paramref name="entries"/> with every process; false if the query failed.</summary>
    internal bool TryQuery(List<Entry> entries)
    {
        entries.Clear();
        while (true)
        {
            var status = NtQuerySystemInformation(
                SystemProcessInformationClass,
                Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0),
                (uint)_buffer.Length,
                out var required);
            if (status == 0)
            {
                _length = (int)Math.Min(required == 0 ? (uint)_buffer.Length : required, (uint)_buffer.Length);
                break;
            }
            if (status != StatusInfoLengthMismatch || _buffer.Length >= MaximumBufferBytes) return false;
            // Processes and threads can appear between the two calls; leave headroom.
            var next = Math.Max(_buffer.Length * 2, (int)Math.Min((long)required + 64 * 1024, MaximumBufferBytes));
            _buffer = GC.AllocateUninitializedArray<byte>(Math.Min(next, MaximumBufferBytes), pinned: true);
        }
        return Parse(_buffer, _length, Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0), entries);
    }

    /// <summary>The image name of an entry from the last query, as <see cref="System.Diagnostics.Process.ProcessName"/> reports it.</summary>
    internal string ReadName(in Entry entry) => ReadName(_buffer, entry);

    internal static string ReadName(byte[] buffer, in Entry entry)
    {
        if (entry.NameLength <= 0)
            return entry.ProcessId switch { 0 => "Idle", 4 => "System", _ => entry.ProcessId.ToString() };
        var chars = MemoryMarshal.Cast<byte, char>(buffer.AsSpan(entry.NameOffset, entry.NameLength));
        return ShortName(chars);
    }

    /// <summary>Same rule as .NET's <c>Process.ProcessName</c>: drop any directory and a trailing ".exe".</summary>
    internal static string ShortName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty) return string.Empty;
        var slash = name.LastIndexOf('\\');
        var start = slash + 1;
        var end = name.Length;
        var period = name.LastIndexOf('.');
        if (period > slash && name[period..].Equals(".exe", StringComparison.OrdinalIgnoreCase)) end = period;
        return name[start..end].ToString();
    }

    /// <summary>Walks the variable-length entries; <paramref name="baseAddress"/> is where the kernel saw the buffer, for the name pointers.</summary>
    internal static bool Parse(byte[] buffer, int length, IntPtr baseAddress, List<Entry> entries)
    {
        var headerSize = Marshal.SizeOf<SystemProcessInformation>();
        var offset = 0;
        while (true)
        {
            if (offset < 0 || offset + headerSize > length) return false;
            var info = MemoryMarshal.Read<SystemProcessInformation>(buffer.AsSpan(offset, headerSize));
            var nameOffset = 0;
            var nameLength = 0;
            if (info.ImageNameLength > 0 && info.ImageNameBuffer != IntPtr.Zero)
            {
                var relative = (long)info.ImageNameBuffer - (long)baseAddress;
                if (relative < 0 || relative + info.ImageNameLength > length) return false;
                nameOffset = (int)relative;
                nameLength = info.ImageNameLength & ~1;
            }
            var processId = (long)info.UniqueProcessId;
            var parentId = (ulong)info.InheritedFromUniqueProcessId;
            if (processId is >= 0 and <= int.MaxValue)
            {
                entries.Add(new Entry(
                    (int)processId,
                    parentId <= int.MaxValue ? (int)parentId : null,
                    info.CreateTime,
                    info.UserTime + info.KernelTime,
                    (long)(ulong)info.WorkingSetSize,
                    info.ReadTransferCount,
                    info.WriteTransferCount,
                    nameOffset,
                    nameLength,
                    info.PageFaultCount,
                    (long)(ulong)info.PrivatePageCount,
                    info.HandleCount,
                    info.WorkingSetPrivateSize));
            }
            if (info.NextEntryOffset == 0) return true;
            offset += (int)info.NextEntryOffset;
        }
    }

    internal readonly record struct Entry(
        int ProcessId,
        int? ParentProcessId,
        long CreateTimeFileTimeUtc,
        long TotalProcessorTime100Ns,
        long WorkingSetBytes,
        ulong ReadTransferCount,
        ulong WriteTransferCount,
        int NameOffset,
        int NameLength,
        uint PageFaultCount = 0,
        long PrivateBytes = 0,
        uint HandleCount = 0,
        long PrivateWorkingSetBytes = 0)
    {
        /// <summary>Null for the idle process and anything the kernel reports without a start time.</summary>
        public long? StartTimeFileTimeUtc => CreateTimeFileTimeUtc > 0 ? CreateTimeFileTimeUtc : null;
        public TimeSpan TotalProcessorTime => TimeSpan.FromTicks(TotalProcessorTime100Ns);
    }

    // SYSTEM_PROCESS_INFORMATION, x64 and x86 via pointer-sized fields; same layout .NET's
    // Process class reads. The UNICODE_STRING is flattened (Length, MaximumLength, Buffer).
    [StructLayout(LayoutKind.Sequential)]
    internal struct SystemProcessInformation
    {
        internal uint NextEntryOffset;
        internal uint NumberOfThreads;
        internal long WorkingSetPrivateSize;
        internal uint HardFaultCount;
        internal uint NumberOfThreadsHighWatermark;
        internal ulong CycleTime;
        internal long CreateTime;
        internal long UserTime;
        internal long KernelTime;
        internal ushort ImageNameLength;
        internal ushort ImageNameMaximumLength;
        internal IntPtr ImageNameBuffer;
        internal int BasePriority;
        internal IntPtr UniqueProcessId;
        internal UIntPtr InheritedFromUniqueProcessId;
        internal uint HandleCount;
        internal uint SessionId;
        internal UIntPtr UniqueProcessKey;
        internal UIntPtr PeakVirtualSize;
        internal UIntPtr VirtualSize;
        internal uint PageFaultCount;
        internal UIntPtr PeakWorkingSetSize;
        internal UIntPtr WorkingSetSize;
        internal UIntPtr QuotaPeakPagedPoolUsage;
        internal UIntPtr QuotaPagedPoolUsage;
        internal UIntPtr QuotaPeakNonPagedPoolUsage;
        internal UIntPtr QuotaNonPagedPoolUsage;
        internal UIntPtr PagefileUsage;
        internal UIntPtr PeakPagefileUsage;
        internal UIntPtr PrivatePageCount;
        internal long ReadOperationCount;
        internal long WriteOperationCount;
        internal long OtherOperationCount;
        internal ulong ReadTransferCount;
        internal ulong WriteTransferCount;
        internal ulong OtherTransferCount;
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        uint systemInformationLength,
        out uint returnLength);
}
