using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MuseRAM.Core;

public sealed class ProcessSampler
{
    private readonly Dictionary<int, CpuSample> _cpuSamples = new();
    private readonly Dictionary<int, IoSample> _ioSamples = new();
    private readonly Dictionary<int, DateTimeOffset> _lastForegroundTimes = new();
    private readonly Dictionary<int, ProcessIdentity> _processIdentities = new();
    private readonly SystemProcessQuery _systemProcesses = new();
    private readonly List<SystemProcessQuery.Entry> _entries = new();
    private readonly HashSet<int> _listedIds = new();
    private readonly Dictionary<int, CachedText> _names = new();
    private readonly Dictionary<int, CachedText> _paths = new();
    public ProcessCaptureDiagnostics LastCaptureDiagnostics { get; private set; }
    /// <summary>Whole-machine process totals from the last capture, including processes the snapshots leave out.</summary>
    public ProcessCaptureTotals LastCaptureTotals { get; private set; }
    /// <summary>MuseRAM's own private working set from the last capture; the snapshots leave it out.</summary>
    public long LastSelfPrivateWorkingSetBytes { get; private set; }

    /// <summary>
    /// Private working sets of every process (system ones too), and the Memory Compression store
    /// separately: the store holds other processes' compressed pages and is shown as its own part.
    /// It is a child of System (PID 4), so only those few names are read.
    /// </summary>
    private ProcessCaptureTotals Totals()
    {
        long privateWorkingSet = 0;
        long compression = 0;
        long? registry = null;
        foreach (var entry in _entries)
        {
            if (entry.ProcessId == 0) continue;
            if (entry.ParentProcessId == 4)
            {
                var name = _systemProcesses.ReadName(entry);
                if (string.Equals(name, "Memory Compression", StringComparison.OrdinalIgnoreCase))
                {
                    compression += entry.WorkingSetBytes;
                    continue;
                }
                if (string.Equals(name, "Registry", StringComparison.OrdinalIgnoreCase)) registry = entry.WorkingSetBytes;
            }
            privateWorkingSet += Math.Max(0, entry.PrivateWorkingSetBytes);
        }
        return new ProcessCaptureTotals(privateWorkingSet, compression, registry);
    }

    public IReadOnlyList<ProcessSnapshot> Capture(
        IReadOnlyDictionary<int, DateTimeOffset>? lastTrimTimes = null,
        IReadOnlyDictionary<int, long>? lastTrimProcessStartTimes = null)
    {
        var captureStarted = Stopwatch.GetTimestamp();
        var sampledAt = DateTimeOffset.UtcNow;
        var sampledTimestamp = Stopwatch.GetTimestamp();
        var foregroundId = GetForegroundProcessId();
        // One system call for every process: names, parents, start and CPU times, working sets
        // and I/O counters. Replaces Process.GetProcesses, the Toolhelp parent snapshot and the
        // per-process OpenProcess calls for start time, CPU and I/O.
        var relationshipStarted = Stopwatch.GetTimestamp();
        if (!_systemProcesses.TryQuery(_entries))
            throw new InvalidOperationException("Unable to capture the system process list.");
        LastCaptureTotals = Totals();
        var relationshipDuration = Stopwatch.GetElapsedTime(relationshipStarted);
        var windowStarted = Stopwatch.GetTimestamp();
        var windowStates = CaptureWindowStates(out var mainWindows);
        var windowDuration = Stopwatch.GetElapsedTime(windowStarted);
        var seenIds = new HashSet<int>();
        _listedIds.Clear();
        var currentProcessId = Environment.ProcessId;
        var snapshots = new List<ProcessSnapshot>(_entries.Count);
        var processLoopStarted = Stopwatch.GetTimestamp();
        var pathDuration = TimeSpan.Zero;
        var cpuDuration = TimeSpan.Zero;
        var ioDuration = TimeSpan.Zero;
        var slowestPathDuration = TimeSpan.Zero;
        var slowestPathProcessId = 0;
        var mainModuleFallbackCount = 0;
        var pathFailureCount = 0;

        foreach (var entry in _entries)
        {
            {
                try
                {
                    var processId = entry.ProcessId;
                    if (processId == currentProcessId)
                    {
                        LastSelfPrivateWorkingSetBytes = Math.Max(0, entry.PrivateWorkingSetBytes);
                        continue;
                    }
                    _listedIds.Add(processId);
                    var startTimeFileTimeUtc = entry.StartTimeFileTimeUtc;
                    var name = CachedName(entry, startTimeFileTimeUtc);
                    if (SystemProcessPolicy.IsAlwaysExcluded(name, null)) continue;
                    var pathStarted = Stopwatch.GetTimestamp();
                    var path = CachedPath(processId, startTimeFileTimeUtc, out var usedMainModuleFallback);
                    var currentPathDuration = Stopwatch.GetElapsedTime(pathStarted);
                    pathDuration += currentPathDuration;
                    if (currentPathDuration > slowestPathDuration)
                    {
                        slowestPathDuration = currentPathDuration;
                        slowestPathProcessId = processId;
                    }
                    if (usedMainModuleFallback) mainModuleFallbackCount++;
                    if (string.IsNullOrWhiteSpace(path)) pathFailureCount++;
                    if (SystemProcessPolicy.IsAlwaysExcluded(name, path))
                    {
                        continue;
                    }
                    seenIds.Add(processId);
                    ObserveProcessIdentity(
                        processId,
                        startTimeFileTimeUtc,
                        name,
                        path);

                    var cpuStarted = Stopwatch.GetTimestamp();
                    var cpu = SampleCpu(processId, sampledTimestamp, entry.TotalProcessorTime);
                    cpuDuration += Stopwatch.GetElapsedTime(cpuStarted);
                    var ioStarted = Stopwatch.GetTimestamp();
                    var io = SampleIo(processId, sampledTimestamp, entry.ReadTransferCount, entry.WriteTransferCount);
                    ioDuration += Stopwatch.GetElapsedTime(ioStarted);
                    var reliable = cpu.IsReliable && io.IsReliable;
                    var isForeground = foregroundId == processId;
                    var windowState = windowStates.GetValueOrDefault(processId);
                    if (isForeground ||
                        (windowState.HasVisibleWindow && !_lastForegroundTimes.ContainsKey(processId)))
                    {
                        _lastForegroundTimes[processId] = sampledAt;
                    }
                    var lastForegroundAt = _lastForegroundTimes.TryGetValue(processId, out var trackedForegroundAt)
                        ? trackedForegroundAt
                        : (DateTimeOffset?)null;
                    var workingSet = entry.WorkingSetBytes;
                    var wasRecentlyTrimmed = ProcessTrimHistoryPolicy.IsRecentlyTrimmed(
                        processId,
                        startTimeFileTimeUtc,
                        lastTrimTimes,
                        lastTrimProcessStartTimes,
                        sampledAt);
                    var idleScore = ProcessColdnessPolicy.Calculate(
                        workingSet,
                        cpu.Value,
                        io.Value,
                        isForeground,
                        windowState.HasVisibleWindow,
                        wasRecentlyTrimmed);

                    snapshots.Add(new ProcessSnapshot(
                        processId,
                        name,
                        path,
                        entry.ParentProcessId,
                        workingSet,
                        cpu.Value,
                        io.Value,
                        isForeground,
                        windowState.HasVisibleWindow,
                        reliable,
                        idleScore,
                        startTimeFileTimeUtc,
                        windowState.HasVisibleWindow ? ReadWindowTitle(mainWindows.GetValueOrDefault(processId)) : null,
                        windowState.HasMinimizedWindow,
                        lastForegroundAt)
                    {
                        PageFaultCount = entry.PageFaultCount,
                        PrivateBytes = entry.PrivateBytes,
                        HandleCount = entry.HandleCount,
                        PrivateWorkingSetBytes = entry.PrivateWorkingSetBytes,
                        IoReadBytesPerSecond = io.ReadBytesPerSecond,
                        IoWriteBytesPerSecond = io.WriteBytesPerSecond,
                        IoSampleIntervalSeconds = io.SampleIntervalSeconds,
                        IoReadTransferCount = io.ReadTransferCount,
                        IoWriteTransferCount = io.WriteTransferCount,
                        IoReadDeltaBytes = io.ReadDeltaBytes,
                        IoWriteDeltaBytes = io.WriteDeltaBytes
                    });
                }
                catch
                {
                    // Processes can exit or become inaccessible while being sampled.
                }
            }
        }

        var processLoopDuration = Stopwatch.GetElapsedTime(processLoopStarted);
        RemoveStaleSamples(seenIds);
        RemoveStaleNamesAndPaths(_listedIds);
        var totalDuration = Stopwatch.GetElapsedTime(captureStarted);
        var measuredDuration = relationshipDuration + windowDuration + pathDuration + cpuDuration + ioDuration;
        LastCaptureDiagnostics = new ProcessCaptureDiagnostics(
            totalDuration.TotalMilliseconds,
            relationshipDuration.TotalMilliseconds,
            windowDuration.TotalMilliseconds,
            pathDuration.TotalMilliseconds,
            slowestPathDuration.TotalMilliseconds,
            slowestPathProcessId,
            mainModuleFallbackCount,
            pathFailureCount,
            cpuDuration.TotalMilliseconds,
            ioDuration.TotalMilliseconds,
            processLoopDuration.TotalMilliseconds,
            Math.Max(0, (totalDuration - measuredDuration).TotalMilliseconds));
        return snapshots.OrderByDescending(snapshot => snapshot.WorkingSetBytes).ToArray();
    }

    /// <summary>Names and paths cannot change for a running process; reuse them until the PID is reused.</summary>
    private string CachedName(in SystemProcessQuery.Entry entry, long? startTimeFileTimeUtc)
    {
        if (startTimeFileTimeUtc.HasValue &&
            _names.TryGetValue(entry.ProcessId, out var cached) &&
            cached.StartTimeFileTimeUtc == startTimeFileTimeUtc.Value)
            return cached.Value;
        var name = _systemProcesses.ReadName(entry);
        if (startTimeFileTimeUtc.HasValue) _names[entry.ProcessId] = new(startTimeFileTimeUtc.Value, name);
        else _names.Remove(entry.ProcessId);
        return name;
    }

    private string? CachedPath(int processId, long? startTimeFileTimeUtc, out bool usedMainModuleFallback)
    {
        usedMainModuleFallback = false;
        if (startTimeFileTimeUtc.HasValue &&
            _paths.TryGetValue(processId, out var cached) &&
            cached.StartTimeFileTimeUtc == startTimeFileTimeUtc.Value)
            return cached.Value;
        var path = TryGetPath(processId, out usedMainModuleFallback);
        // Failures are retried on the next capture, as before.
        if (startTimeFileTimeUtc.HasValue && !string.IsNullOrWhiteSpace(path))
            _paths[processId] = new(startTimeFileTimeUtc.Value, path);
        else _paths.Remove(processId);
        return path;
    }

    private void RemoveStaleNamesAndPaths(HashSet<int> listedIds)
    {
        foreach (var id in _names.Keys.Where(id => !listedIds.Contains(id)).ToArray()) _names.Remove(id);
        foreach (var id in _paths.Keys.Where(id => !listedIds.Contains(id)).ToArray()) _paths.Remove(id);
    }

    private SampleValue SampleCpu(int processId, long sampledTimestamp, TimeSpan totalProcessorTime)
    {
        if (!_cpuSamples.TryGetValue(processId, out var previous))
        {
            _cpuSamples[processId] = new CpuSample(totalProcessorTime, sampledTimestamp);
            return new SampleValue(0, false);
        }

        var elapsed = Stopwatch.GetElapsedTime(previous.SampledTimestamp, sampledTimestamp);
        _cpuSamples[processId] = new CpuSample(totalProcessorTime, sampledTimestamp);
        if (elapsed <= TimeSpan.FromMilliseconds(100) || totalProcessorTime < previous.TotalProcessorTime)
        {
            return new SampleValue(0, false);
        }

        var value = (totalProcessorTime - previous.TotalProcessorTime).TotalMilliseconds /
            (elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100;
        return new SampleValue(Math.Clamp(value, 0, 100), true);
    }

    internal SampleValue SampleCpu(
        int processId,
        long sampledTimestamp,
        Func<TimeSpan> readTotalProcessorTime)
    {
        if (!TryGetValue(readTotalProcessorTime, out var total))
        {
            return new SampleValue(0, false);
        }
        return SampleCpu(processId, sampledTimestamp, total);
    }

    internal void ObserveProcessIdentity(
        int processId,
        long? startTimeFileTimeUtc,
        string name,
        string? executablePath)
    {
        var current = new ProcessIdentity(startTimeFileTimeUtc, name, executablePath);
        if (_processIdentities.TryGetValue(processId, out var previous) &&
            !ProcessIdentity.IsSame(previous, current))
        {
            _cpuSamples.Remove(processId);
            _ioSamples.Remove(processId);
            _lastForegroundTimes.Remove(processId);
        }
        _processIdentities[processId] = current;
    }

    internal IoActivitySample SampleIo(
        int processId,
        long sampledTimestamp,
        ulong readTransferCount,
        ulong writeTransferCount)
    {
        if (!_ioSamples.TryGetValue(processId, out var previous))
        {
            _ioSamples[processId] = new IoSample(
                readTransferCount,
                writeTransferCount,
                sampledTimestamp);
            return IoActivitySample.UnreliableWithCounters(readTransferCount, writeTransferCount);
        }

        var elapsed = Stopwatch.GetElapsedTime(previous.SampledTimestamp, sampledTimestamp);
        _ioSamples[processId] = new IoSample(
            readTransferCount,
            writeTransferCount,
            sampledTimestamp);
        if (elapsed <= TimeSpan.FromMilliseconds(100) ||
            readTransferCount < previous.ReadTransferCount ||
            writeTransferCount < previous.WriteTransferCount)
        {
            return IoActivitySample.Unreliable;
        }

        var seconds = elapsed.TotalSeconds;
        var readDelta = readTransferCount - previous.ReadTransferCount;
        var writeDelta = writeTransferCount - previous.WriteTransferCount;
        var readRate = readDelta / seconds;
        var writeRate = writeDelta / seconds;
        return new IoActivitySample(
            readRate + writeRate,
            readRate,
            writeRate,
            seconds,
            readTransferCount,
            writeTransferCount,
            readDelta,
            writeDelta,
            true);
    }

    private static int? GetForegroundProcessId()
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == IntPtr.Zero || NativeMethods.GetWindowThreadProcessId(window, out var processId) == 0)
        {
            return null;
        }

        return processId <= int.MaxValue ? (int)processId : null;
    }

    private static IReadOnlyDictionary<int, ProcessWindowState> CaptureWindowStates(
        out Dictionary<int, IntPtr> mainWindows)
    {
        var result = new Dictionary<int, ProcessWindowState>();
        var firstMainWindows = new Dictionary<int, IntPtr>();
        mainWindows = firstMainWindows;
        using var virtualDesktopQuery = VirtualDesktopWindowQuery.TryCreate();
        var captureSucceeded = NativeMethods.EnumWindows((window, _parameter) =>
        {
            var isVisible = NativeMethods.IsWindowVisible(window);
            if (!isVisible) return true;
            // Process.MainWindowHandle rule: the first visible, unowned top-level window in
            // EnumWindows order. Collected here instead of one EnumWindows per titled process.
            if (NativeMethods.GetWindow(window, NativeMethods.GwOwner) == IntPtr.Zero &&
                NativeMethods.GetWindowThreadProcessId(window, out var mainOwnerId) != 0 &&
                mainOwnerId <= int.MaxValue)
                firstMainWindows.TryAdd((int)mainOwnerId, window);
            var isOnCurrentVirtualDesktop =
                virtualDesktopQuery?.IsOnCurrentDesktopOrUnknown(window) ?? true;
            var extendedStyle = NativeMethods.GetWindowLong(window, NativeMethods.GwlExStyle);
            var isToolWindow = (extendedStyle & NativeMethods.WsExToolWindow) != 0;
            var isFullyTransparent = false;
            if ((extendedStyle & NativeMethods.WsExLayered) != 0 &&
                NativeMethods.GetLayeredWindowAttributes(
                    window,
                    out _,
                    out var alpha,
                    out var layeredFlags))
            {
                isFullyTransparent = (layeredFlags & NativeMethods.LwaAlpha) != 0 && alpha == 0;
            }
            var isCloaked = NativeMethods.DwmGetWindowAttribute(
                window,
                NativeMethods.DwmwaCloaked,
                out var cloaked,
                sizeof(int)) == 0 && cloaked != 0;
            var current = ProcessWindowPolicy.Classify(
                isVisible,
                NativeMethods.IsIconic(window),
                isCloaked,
                isToolWindow,
                isFullyTransparent,
                isOnCurrentVirtualDesktop);
            if (!current.HasVisibleWindow && !current.HasMinimizedWindow) return true;
            if (NativeMethods.GetWindowThreadProcessId(window, out var ownerProcessId) == 0 ||
                ownerProcessId > int.MaxValue)
            {
                return false;
            }

            var processId = (int)ownerProcessId;
            result[processId] = ProcessWindowPolicy.Merge(
                result.GetValueOrDefault(processId),
                current);
            return true;
        }, IntPtr.Zero);
        return ProcessWindowPolicy.RequireReliableCapture(captureSucceeded, result);
    }

    private static string? TryGetPath(int processId, out bool usedMainModuleFallback)
    {
        var fallbackUsed = false;
        try
        {
            var path = ResolveProcessPath(processId, () =>
            {
                fallbackUsed = true;
                using var process = Process.GetProcessById(processId);
                return process.MainModule?.FileName;
            });
            usedMainModuleFallback = fallbackUsed;
            return path;
        }
        catch
        {
            usedMainModuleFallback = fallbackUsed;
            return null;
        }
    }

    internal static string? ResolveProcessPath(int processId, Func<string?> primaryPathReader, int initialPathCapacity = 512)
    {
        ArgumentNullException.ThrowIfNull(primaryPathReader);
        var handle = NativeMethods.OpenProcess(
            NativeMethods.ProcessQueryLimitedInformation,
            false,
            processId);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var path = new StringBuilder(initialPathCapacity);
                var size = path.Capacity;
                var success = NativeMethods.QueryFullProcessImageName(handle, 0, path, ref size);
                if (!success && Marshal.GetLastWin32Error() == 122) // ERROR_INSUFFICIENT_BUFFER
                {
                    path.Clear();
                    path.EnsureCapacity(32_768);
                    size = path.Capacity;
                    success = NativeMethods.QueryFullProcessImageName(handle, 0, path, ref size);
                }
                if (success && path.Length > 0)
                    return path.ToString();
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        try { return primaryPathReader(); }
        catch { return null; }
    }

    /// <summary>Process.MainWindowTitle for the window found during enumeration; null when empty.</summary>
    private static string? ReadWindowTitle(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        try
        {
            var length = NativeMethods.GetWindowTextLength(window);
            if (length <= 0) return null;
            var text = new StringBuilder(length + 1);
            NativeMethods.GetWindowText(window, text, text.Capacity);
            var title = text.ToString();
            return string.IsNullOrWhiteSpace(title) ? null : title;
        }
        catch
        {
            return null;
        }
    }

    private void RemoveStaleSamples(IReadOnlySet<int> seenIds)
    {
        foreach (var id in _cpuSamples.Keys.Where(id => !seenIds.Contains(id)).ToArray()) _cpuSamples.Remove(id);
        foreach (var id in _ioSamples.Keys.Where(id => !seenIds.Contains(id)).ToArray()) _ioSamples.Remove(id);
        foreach (var id in _lastForegroundTimes.Keys.Where(id => !seenIds.Contains(id)).ToArray()) _lastForegroundTimes.Remove(id);
        foreach (var id in _processIdentities.Keys.Where(id => !seenIds.Contains(id)).ToArray()) _processIdentities.Remove(id);
    }

    private static bool TryGetValue<T>(Func<T> getValue, out T value)
    {
        try
        {
            value = getValue();
            return true;
        }
        catch
        {
            value = default!;
            return false;
        }
    }

    private readonly record struct CpuSample(TimeSpan TotalProcessorTime, long SampledTimestamp);
    private readonly record struct CachedText(long StartTimeFileTimeUtc, string Value);
    private readonly record struct IoSample(
        ulong ReadTransferCount,
        ulong WriteTransferCount,
        long SampledTimestamp);
    private readonly record struct ProcessIdentity(long? StartTimeFileTimeUtc, string Name, string? ExecutablePath)
    {
        public static bool IsSame(ProcessIdentity left, ProcessIdentity right)
        {
            if (left.StartTimeFileTimeUtc.HasValue || right.StartTimeFileTimeUtc.HasValue)
                return left.StartTimeFileTimeUtc == right.StartTimeFileTimeUtc;
            return string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(left.ExecutablePath, right.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        }
    }
    internal readonly record struct SampleValue(double Value, bool IsReliable);
    internal readonly record struct IoActivitySample(
        double Value,
        double ReadBytesPerSecond,
        double WriteBytesPerSecond,
        double SampleIntervalSeconds,
        ulong ReadTransferCount,
        ulong WriteTransferCount,
        ulong ReadDeltaBytes,
        ulong WriteDeltaBytes,
        bool IsReliable)
    {
        internal static IoActivitySample Unreliable => new(0, 0, 0, 0, 0, 0, 0, 0, false);

        internal static IoActivitySample UnreliableWithCounters(
            ulong readTransferCount,
            ulong writeTransferCount) =>
            new(0, 0, 0, 0, readTransferCount, writeTransferCount, 0, 0, false);
    }
}

public readonly record struct ProcessCaptureDiagnostics(
    double TotalMilliseconds,
    double RelationshipSnapshotMilliseconds,
    double WindowEnumerationMilliseconds,
    double PathReadMilliseconds,
    double SlowestPathReadMilliseconds,
    int SlowestPathProcessId,
    int MainModuleFallbackCount,
    int PathFailureCount,
    double CpuReadMilliseconds,
    double IoReadMilliseconds,
    double ProcessLoopMilliseconds,
    double OtherMilliseconds);

public static class ProcessTrimHistoryPolicy
{
    public static readonly TimeSpan RetentionWindow = TimeSpan.FromMinutes(10);

    internal static bool IsRecentlyTrimmed(
        int processId,
        long? currentStartTimeFileTimeUtc,
        IReadOnlyDictionary<int, DateTimeOffset>? lastTrimTimes,
        IReadOnlyDictionary<int, long>? lastTrimProcessStartTimes,
        DateTimeOffset now) =>
        currentStartTimeFileTimeUtc.HasValue &&
        lastTrimTimes?.TryGetValue(processId, out var lastTrimTime) == true &&
        lastTrimProcessStartTimes?.TryGetValue(processId, out var lastTrimStartTime) == true &&
        currentStartTimeFileTimeUtc.Value == lastTrimStartTime &&
        now - lastTrimTime < TimeSpan.FromMinutes(2);

    internal static bool IsCoolingDown(
        ProcessSnapshot process,
        IReadOnlyDictionary<int, DateTimeOffset> lastTrimTimes,
        IReadOnlyDictionary<int, long>? lastTrimProcessStartTimes,
        DateTimeOffset now,
        TimeSpan cooldown)
    {
        if (!lastTrimTimes.TryGetValue(process.ProcessId, out var lastTrimTime) ||
            now - lastTrimTime >= cooldown)
        {
            return false;
        }

        if (lastTrimProcessStartTimes is null) return true;
        return process.StartTimeFileTimeUtc.HasValue &&
            lastTrimProcessStartTimes.TryGetValue(process.ProcessId, out var lastTrimStartTime) &&
            process.StartTimeFileTimeUtc.Value == lastTrimStartTime;
    }

    public static bool ShouldDiscard(
        DateTimeOffset trimmedAt,
        long recordedStartTimeFileTimeUtc,
        bool currentProcessObserved,
        long? currentStartTimeFileTimeUtc,
        DateTimeOffset now) =>
        now - trimmedAt >= RetentionWindow ||
        (currentProcessObserved &&
         currentStartTimeFileTimeUtc.HasValue &&
         currentStartTimeFileTimeUtc.Value != recordedStartTimeFileTimeUtc);
}

// Used by the pre-trim safety re-check (MemoryServices), not by every capture.
internal static class ProcessRelationshipSnapshot
{
    internal static IReadOnlyDictionary<int, int?> RequireReliable(
        bool captureSucceeded,
        IReadOnlyDictionary<int, int?> parentProcessIds)
    {
        if (!captureSucceeded)
            throw new InvalidOperationException("Unable to capture a complete process relationship snapshot.");
        return parentProcessIds;
    }

    internal static bool TryCapture(out IReadOnlyDictionary<int, int?> parentProcessIds) =>
        TryCapture(out parentProcessIds, out _);

    /// <summary>Parents plus image names (e.g. "explorer.exe"), for skipping system processes.</summary>
    internal static bool TryCapture(
        out IReadOnlyDictionary<int, int?> parentProcessIds,
        out IReadOnlyDictionary<int, string> processNames)
    {
        var result = new Dictionary<int, int?>();
        var names = new Dictionary<int, string>();
        parentProcessIds = result;
        processNames = names;
        var handle = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.Th32csSnapProcess, 0);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;

        try
        {
            var entry = new NativeMethods.ProcessEntry
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.ProcessEntry>(),
                ExeFile = string.Empty
            };
            if (!NativeMethods.Process32First(handle, ref entry)) return false;
            do
            {
                if (entry.ProcessId <= int.MaxValue)
                {
                    result[(int)entry.ProcessId] = entry.ParentProcessId <= int.MaxValue
                        ? (int)entry.ParentProcessId
                        : null;
                    names[(int)entry.ProcessId] = entry.ExeFile ?? string.Empty;
                }
            } while (NativeMethods.Process32Next(handle, ref entry));

            return Marshal.GetLastWin32Error() == NativeMethods.ErrorNoMoreFiles;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }
}

public readonly record struct ProcessWindowState(bool HasVisibleWindow, bool HasMinimizedWindow);

public static class ProcessWindowPolicy
{
    internal static IReadOnlyDictionary<int, ProcessWindowState> RequireReliableCapture(
        bool captureSucceeded,
        IReadOnlyDictionary<int, ProcessWindowState> windowStates)
    {
        if (!captureSucceeded)
            throw new InvalidOperationException("Unable to capture a complete top-level window snapshot.");
        return windowStates;
    }

    public static ProcessWindowState Classify(
        bool isVisible,
        bool isMinimized,
        bool isCloaked = false,
        bool isToolWindow = false,
        bool isFullyTransparent = false,
        bool isOnCurrentVirtualDesktop = true)
    {
        if (!isVisible || !isOnCurrentVirtualDesktop || isCloaked || isToolWindow || isFullyTransparent)
            return default;
        return new(!isMinimized, isMinimized);
    }

    public static ProcessWindowState Merge(ProcessWindowState current, ProcessWindowState next) =>
        new(
            current.HasVisibleWindow || next.HasVisibleWindow,
            current.HasMinimizedWindow || next.HasMinimizedWindow);
}

public static class ProcessColdnessPolicy
{
    public static double Calculate(
        long workingSet,
        double cpu,
        double io,
        bool isForeground,
        bool hasVisibleWindow,
        bool wasRecentlyTrimmed)
    {
        var score = ProcessIdleConfidencePolicy.CalculateRaw(cpu, io, isForeground, hasVisibleWindow);

        if (workingSet >= 512L.MiB()) score += 20;
        else if (workingSet >= 256L.MiB()) score += 10;
        if (wasRecentlyTrimmed) score -= 20;

        return Math.Clamp(score, 0, 100);
    }
}

public static class ProcessIdleConfidencePolicy
{
    private const double MaximumPositiveRawScore = 87;

    public static double Calculate(
        double cpu,
        double io,
        bool isForeground,
        bool hasVisibleWindow) => Math.Clamp(
            CalculateRaw(cpu, io, isForeground, hasVisibleWindow) / MaximumPositiveRawScore * 100d,
            0,
            100);

    internal static double CalculateRaw(
        double cpu,
        double io,
        bool isForeground,
        bool hasVisibleWindow)
    {
        var score = 0d;
        if (!isForeground) score += 35;
        if (!hasVisibleWindow) score += 15;

        if (cpu <= 0.5) score += 25;
        else if (cpu <= 2) score += 15;
        else if (cpu > 8) score -= 20;

        if (io <= 32d * 1024) score += 12;
        else if (io <= 256d * 1024) score += 6;
        else if (io >= 2d * 1024 * 1024) score -= 18;

        return score;
    }
}

public static class ExperimentalIdleScorePolicy
{
    public static double Calculate(ProcessFamilySnapshot family, TimeSpan idleFor)
    {
        var reliable = family.Processes
            .Where(process => process.HasReliableActivitySample)
            .ToArray();
        if (reliable.Length == 0) return 0;

        var score = 0d;
        if (!family.HasForegroundProcess) score += 10;
        if (!family.HasVisibleWindow) score += 5;

        var maximumCpu = reliable.Max(process => Math.Max(0, process.CpuPercent));
        score += maximumCpu switch
        {
            <= 0.5 => 25,
            <= 2 => 15,
            <= 8 => 5,
            _ => -20
        };

        var maximumIo = reliable.Max(process => Math.Max(0, process.IoBytesPerSecond));
        score += maximumIo switch
        {
            <= 32d * 1024 => 20,
            <= 256d * 1024 => 12,
            < 2d * 1024 * 1024 => 4,
            _ => -15
        };

        score += idleFor.TotalMinutes switch
        {
            >= 30 => 25,
            >= 15 => 18,
            >= 5 => 10,
            >= 1 => 5,
            _ => 0
        };

        score += family.WorkingSetBytes switch
        {
            >= 512L * 1024 * 1024 => 15,
            >= 256L * 1024 * 1024 => 8,
            _ => 0
        };

        return Math.Clamp(score, 0, 100);
    }
}

public static class LocalIdleScoreShadowPolicy
{
    public static double Calculate(ProcessFamilySnapshot family, TimeSpan idleFor)
    {
        var reliable = family.Processes
            .Where(process => process.HasReliableActivitySample)
            .ToArray();
        if (reliable.Length == 0) return 0;

        var totalWeight = reliable.Sum(process => Math.Max(1, process.WorkingSetBytes));
        if (totalWeight <= 0) return 0;

        var score = reliable.Sum(process =>
        {
            var formalWorkingSetBonus = process.WorkingSetBytes >= 512L.MiB()
                ? 20d
                : process.WorkingSetBytes >= 256L.MiB()
                    ? 10d
                    : 0d;
            var localWorkingSetBonus = process.WorkingSetBytes >= 512L.MiB()
                ? 17.5d
                : process.WorkingSetBytes >= 256L.MiB()
                    ? 8.5d
                    : 0d;
            var formalCpuBonus = FormalCpuBonus(process.CpuPercent);
            var formalIoBonus = FormalIoBonus(process.IoBytesPerSecond);
            var localProcessScore = process.IdleScore - formalWorkingSetBonus + localWorkingSetBonus -
                                    formalCpuBonus - formalIoBonus +
                                    SmoothCpuBonus(process.CpuPercent) + SmoothIoBonus(process.IoBytesPerSecond);
            return Math.Clamp(localProcessScore, 0, 100) * Math.Max(1, process.WorkingSetBytes);
        }) / totalWeight;

        var idleMinutes = Math.Max(0, idleFor.TotalMinutes);
        var idleBonus = idleMinutes < 15
            ? 0d
            : idleMinutes < 30
                ? Interpolate(idleMinutes, 15, 30, 2.5, 3.5)
                : idleMinutes < 60
                    ? Interpolate(idleMinutes, 30, 60, 3.5, 5)
                    : 5d;
        return Math.Clamp(score + idleBonus, 0, 100);
    }

    private static double FormalCpuBonus(double cpu) => Math.Max(0, cpu) switch
    {
        <= 0.5 => 25,
        <= 2 => 15,
        > 8 => -20,
        _ => 0
    };

    private static double SmoothCpuBonus(double cpu)
    {
        cpu = Math.Max(0, cpu);
        if (cpu <= 0.5) return Interpolate(cpu, 0, 0.5, 25, 22);
        if (cpu <= 2) return Interpolate(cpu, 0.5, 2, 22, 13);
        if (cpu <= 8) return Interpolate(cpu, 2, 8, 13, 0);
        return Interpolate(Math.Min(cpu, 12), 8, 12, 0, -20);
    }

    private static double FormalIoBonus(double io) => Math.Max(0, io) switch
    {
        <= 32d * 1024 => 12,
        <= 256d * 1024 => 6,
        >= 2d * 1024 * 1024 => -18,
        _ => 0
    };

    private static double SmoothIoBonus(double io)
    {
        io = Math.Max(0, io);
        if (io <= 32d * 1024) return Interpolate(io, 0, 32d * 1024, 12, 11);
        if (io <= 256d * 1024) return Interpolate(io, 32d * 1024, 256d * 1024, 11, 6);
        if (io <= 2d * 1024 * 1024) return Interpolate(io, 256d * 1024, 2d * 1024 * 1024, 6, 0);
        return Interpolate(Math.Min(io, 4d * 1024 * 1024), 2d * 1024 * 1024, 4d * 1024 * 1024, 0, -18);
    }

    private static double Interpolate(double value, double low, double high, double lowValue, double highValue)
    {
        if (high <= low) return lowValue;
        var fraction = Math.Clamp((value - low) / (high - low), 0, 1);
        return lowValue + (highValue - lowValue) * fraction;
    }
}
