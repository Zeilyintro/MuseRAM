using System.Runtime.InteropServices;

namespace MuseRAM.Core;

/// <summary>System-level clean items (what Windows itself holds, not a program's working set). Stored as bits.</summary>
[Flags]
public enum SystemCleanItems
{
    None = 0,
    FileCache = 1,
    LowPriorityStandby = 2,
    Registry = 4,
    CombinePages = 8,
    AllStandby = 16,
    ModifiedPages = 32,
    ModifiedFileCache = 64
}

public enum SystemCleanTrigger { Automatic, ManualOptimization, ScheduledGlobalReclaim, ManualGlobalReclaim }

/// <summary>Whether an item runs now, or the one reason it does not.</summary>
public enum SystemCleanDecision
{
    Run,
    Off,
    Unavailable,
    NothingToClean,
    BelowThreshold,
    /// <summary>Standby cache only: enough memory is still free, so the cache is worth more than the space.</summary>
    EnoughFree,
    CoolingDown,
    /// <summary>Cooling down for longer because the last runs freed little, or it came back at once.</summary>
    LowYield,
    WaitingForPressure,
    /// <summary>Status only: runs with global reclaim alone, the next time that does.</summary>
    OnGlobalReclaim,
    /// <summary>Status only: automatic optimization is switched off, so it runs by hand only.</summary>
    AutomaticOptimizationOff
}

/// <summary>Current sizes in bytes; null when Windows would not report one.</summary>
public readonly record struct SystemCleanReadings(
    long? FileCache,
    long? LowPriorityStandby,
    long? Registry,
    long? Standby,
    long? Modified,
    long? DirtyFileCache,
    long? Free,
    long TotalPhysical)
{
    /// <summary>What the item could act on. Page combining cannot tell beforehand; the registry size is occupancy, not what a clean would free.</summary>
    public long? For(SystemCleanItems item) => item switch
    {
        SystemCleanItems.FileCache => FileCache,
        SystemCleanItems.LowPriorityStandby => LowPriorityStandby,
        SystemCleanItems.Registry => Registry,
        SystemCleanItems.AllStandby => Standby,
        SystemCleanItems.ModifiedPages => Modified,
        SystemCleanItems.ModifiedFileCache => DirtyFileCache,
        _ => null
    };
}

/// <summary>What is remembered about one item: its last run and today's totals.</summary>
public sealed record SystemCleanHistory(SystemCleanItems Item)
{
    public DateTimeOffset? LastRunAt { get; init; }
    public bool LastFailed { get; init; }
    /// <summary>What the last run changed in the item's own figure; null until it is known.</summary>
    public long? LastBytes { get; init; }
    /// <summary>File cache only: how much of that was still gone two minutes later.</summary>
    public long? RetainedBytes { get; init; }
    public int LowYieldStreak { get; init; }
    public DateOnly Day { get; init; }
    public long DayBytes { get; init; }
    public int DayCount { get; init; }
    /// <summary>What the latest runs changed, oldest first; the bars on the health page. Null in records without any.</summary>
    public long[]? Recent { get; init; }

    public SystemCleanHistory Ran(DateTimeOffset now, bool success, long? bytes)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var next = this with
        {
            LastRunAt = now, LastFailed = !success, LastBytes = null, RetainedBytes = null,
            Day = today, DayBytes = Day == today ? DayBytes : 0, DayCount = (Day == today ? DayCount : 0) + 1
        };
        return success && bytes is { } known ? next.Measured(known) : next;
    }

    /// <summary>Fills in the outcome of the last run; it also decides how soon the next one may follow.</summary>
    public SystemCleanHistory Measured(long bytes)
    {
        bytes = Math.Max(0, bytes);
        return this with
        {
            LastBytes = bytes,
            DayBytes = DayBytes + bytes,
            Recent = (Recent ?? []).Append(bytes).TakeLast(SystemCleanPolicy.RecentRuns).ToArray(),
            // The file cache is judged two minutes later, by how much came back.
            LowYieldStreak = Item == SystemCleanItems.FileCache ? LowYieldStreak
                : SystemCleanPolicy.IsLowYield(Item, bytes) ? LowYieldStreak + 1 : 0
        };
    }

    /// <summary>File cache only, two minutes after a run.</summary>
    public SystemCleanHistory Retained(long bytes) =>
        this with { RetainedBytes = bytes, LowYieldStreak = bytes * 2 < LastBytes ? LowYieldStreak + 1 : 0 };
}

/// <summary>What one item can be tuned by, with its limits and default. The size means "at least this much", for the whole standby cache "free memory below this".</summary>
public readonly record struct SystemCleanRange(int Minimum, int Maximum, int Step, int Default)
{
    public int Clamp(int value) => Math.Clamp(value, Minimum, Maximum);
}

/// <summary>
/// When automatic runs may clean, adjustable on the custom page. Items that only move pages inside
/// memory have low bars; the ones that write to disk or make Windows read files again have high
/// ones, and their shortest intervals keep them from running over and over. Defaults come from
/// tests and a five-day trial on one 16 GB PC (December 2026).
/// </summary>
public sealed record SystemCleanRules
{
    public static SystemCleanRules Default { get; } = new();

    // "set", not "init": generated JSON code would read a missing init-only value as 0.
    public int FileCacheMegabytes { get; set; } = 100;
    public int FileCacheMinutes { get; set; } = 5;
    public int LowPriorityStandbyMegabytes { get; set; } = 32;
    public int LowPriorityStandbyMinutes { get; set; } = 5;
    /// <summary>A day: every trial run freed under 7 MB, so more often gains nothing.</summary>
    public int RegistryMinutes { get; set; } = 24 * 60;
    public int CombinePagesMinutes { get; set; } = 30;
    public int AllStandbyFreeBelowMegabytes { get; set; } = 512;
    public int AllStandbyMinutes { get; set; } = 10;
    public int ModifiedPagesMegabytes { get; set; } = 512;
    public int ModifiedPagesMinutes { get; set; } = 60;
    public int ModifiedFileCacheMinutes { get; set; } = 60;

    /// <summary>Null when size says nothing about the gain.</summary>
    public static SystemCleanRange? MegabytesRange(SystemCleanItems item) => item switch
    {
        SystemCleanItems.FileCache => new(50, 1000, 10, Default.FileCacheMegabytes),
        SystemCleanItems.LowPriorityStandby => new(16, 512, 16, Default.LowPriorityStandbyMegabytes),
        SystemCleanItems.AllStandby => new(128, 4096, 128, Default.AllStandbyFreeBelowMegabytes),
        SystemCleanItems.ModifiedPages => new(128, 4096, 128, Default.ModifiedPagesMegabytes),
        _ => null
    };

    public static SystemCleanRange MinutesRange(SystemCleanItems item) => item switch
    {
        SystemCleanItems.FileCache => new(1, 60, 1, Default.FileCacheMinutes),
        SystemCleanItems.LowPriorityStandby => new(1, 60, 1, Default.LowPriorityStandbyMinutes),
        SystemCleanItems.Registry => new(60, 24 * 60, 60, Default.RegistryMinutes),
        SystemCleanItems.CombinePages => new(10, 240, 10, Default.CombinePagesMinutes),
        SystemCleanItems.AllStandby => new(5, 120, 5, Default.AllStandbyMinutes),
        SystemCleanItems.ModifiedPages => new(15, 360, 15, Default.ModifiedPagesMinutes),
        SystemCleanItems.ModifiedFileCache => new(15, 360, 15, Default.ModifiedFileCacheMinutes),
        _ => throw new ArgumentOutOfRangeException(nameof(item), item, null)
    };

    public int? Megabytes(SystemCleanItems item) => item switch
    {
        SystemCleanItems.FileCache => FileCacheMegabytes,
        SystemCleanItems.LowPriorityStandby => LowPriorityStandbyMegabytes,
        SystemCleanItems.AllStandby => AllStandbyFreeBelowMegabytes,
        SystemCleanItems.ModifiedPages => ModifiedPagesMegabytes,
        _ => null
    };

    public int Minutes(SystemCleanItems item) => item switch
    {
        SystemCleanItems.FileCache => FileCacheMinutes,
        SystemCleanItems.LowPriorityStandby => LowPriorityStandbyMinutes,
        SystemCleanItems.Registry => RegistryMinutes,
        SystemCleanItems.CombinePages => CombinePagesMinutes,
        SystemCleanItems.AllStandby => AllStandbyMinutes,
        SystemCleanItems.ModifiedPages => ModifiedPagesMinutes,
        SystemCleanItems.ModifiedFileCache => ModifiedFileCacheMinutes,
        _ => throw new ArgumentOutOfRangeException(nameof(item), item, null)
    };

    public SystemCleanRules WithMegabytes(SystemCleanItems item, int value) => item switch
    {
        SystemCleanItems.FileCache => this with { FileCacheMegabytes = value },
        SystemCleanItems.LowPriorityStandby => this with { LowPriorityStandbyMegabytes = value },
        SystemCleanItems.AllStandby => this with { AllStandbyFreeBelowMegabytes = value },
        SystemCleanItems.ModifiedPages => this with { ModifiedPagesMegabytes = value },
        _ => this
    };

    public SystemCleanRules WithMinutes(SystemCleanItems item, int value) => item switch
    {
        SystemCleanItems.FileCache => this with { FileCacheMinutes = value },
        SystemCleanItems.LowPriorityStandby => this with { LowPriorityStandbyMinutes = value },
        SystemCleanItems.Registry => this with { RegistryMinutes = value },
        SystemCleanItems.CombinePages => this with { CombinePagesMinutes = value },
        SystemCleanItems.AllStandby => this with { AllStandbyMinutes = value },
        SystemCleanItems.ModifiedPages => this with { ModifiedPagesMinutes = value },
        SystemCleanItems.ModifiedFileCache => this with { ModifiedFileCacheMinutes = value },
        _ => this
    };

    /// <summary>Settings files and synced values may hold anything.</summary>
    public SystemCleanRules Normalize() => SystemCleanPolicy.Order.Aggregate(this, (rules, item) =>
    {
        var next = rules.WithMinutes(item, MinutesRange(item).Clamp(rules.Minutes(item)));
        return MegabytesRange(item) is { } range ? next.WithMegabytes(item, range.Clamp(next.Megabytes(item)!.Value)) : next;
    });
}

public static class SystemCleanPolicy
{
    private const long Mb = 1024 * 1024;
    public const SystemCleanItems All = (SystemCleanItems)127;
    /// <summary>These write to disk or cost re-reads; the interface warns before turning one on.</summary>
    public const SystemCleanItems Costly = SystemCleanItems.AllStandby | SystemCleanItems.ModifiedPages | SystemCleanItems.ModifiedFileCache;
    /// <summary>No large drawback: on in a new installation, and the interface suggests turning them on.</summary>
    public const SystemCleanItems Recommended = All & ~Costly;
    /// <summary>What optimization may run. Writing out the file cache is left to global reclaim: Windows does it by itself within seconds.</summary>
    public const SystemCleanItems OptimizationAllowed = All & ~SystemCleanItems.ModifiedFileCache;
    public const double AllStandbyMinimumShare = 0.25;
    public const int RecentRuns = 12;

    /// <summary>
    /// Execution order: combine before writing pages out (duplicates need no write), write out
    /// before purging the standby list (written pages land there).
    /// </summary>
    public static IReadOnlyList<SystemCleanItems> Order { get; } = new[]
    {
        SystemCleanItems.Registry, SystemCleanItems.FileCache, SystemCleanItems.CombinePages,
        SystemCleanItems.ModifiedFileCache, SystemCleanItems.ModifiedPages,
        SystemCleanItems.LowPriorityStandby, SystemCleanItems.AllStandby
    };

    /// <summary>Smallest size worth acting on; null when size says nothing about the gain.</summary>
    public static long? MinimumBytes(SystemCleanItems item, SystemCleanRules rules) =>
        item == SystemCleanItems.AllStandby ? null : rules.Megabytes(item) * Mb;

    /// <summary>
    /// Runs that gained little wait longer: page combining doubles its interval up to 4 hours. The
    /// file cache waits two, then three times as long while it keeps filling up again within minutes,
    /// as it does when a program reads files all the time.
    /// </summary>
    public static TimeSpan Interval(SystemCleanItems item, int lowYieldStreak, SystemCleanRules rules)
    {
        var interval = TimeSpan.FromMinutes(rules.Minutes(item));
        if (lowYieldStreak <= 0) return interval;
        return item switch
        {
            SystemCleanItems.CombinePages => TimeSpan.FromTicks(Math.Max(interval.Ticks,
                Math.Min((interval * (1 << Math.Min(lowYieldStreak, 5))).Ticks, TimeSpan.FromHours(4).Ticks))),
            SystemCleanItems.FileCache => interval * Math.Min(3, 1 + lowYieldStreak),
            _ => interval
        };
    }

    public static bool IsLowYield(SystemCleanItems item, long bytes) =>
        item == SystemCleanItems.CombinePages && bytes < 100 * Mb;

    /// <summary>When the cooldown ends; null when there is none. A clock set back does not block an item.</summary>
    public static DateTimeOffset? CooldownEnd(SystemCleanHistory history, DateTimeOffset now, SystemCleanRules rules) =>
        history.LastRunAt is { } last && last <= now && last + Interval(history.Item, history.LowYieldStreak, rules) is var end && end > now
            ? end
            : null;

    /// <summary>
    /// Whether pressing the button is itself the decision. Optimizing now is pressed often, so the
    /// costly items keep their size and interval there; global reclaim runs everything turned on.
    /// </summary>
    public static bool RunsAtOnce(SystemCleanItems item, SystemCleanTrigger trigger) =>
        trigger == SystemCleanTrigger.ManualGlobalReclaim ||
        trigger == SystemCleanTrigger.ManualOptimization && !Costly.HasFlag(item);

    public static SystemCleanDecision Decide(
        SystemCleanItems item,
        SystemCleanTrigger trigger,
        SystemCleanReadings readings,
        SystemCleanHistory history,
        bool memoryPressure,
        DateTimeOffset now,
        SystemCleanRules rules)
    {
        if (item != SystemCleanItems.CombinePages && item != SystemCleanItems.Registry)
        {
            if (readings.For(item) is not { } size) return SystemCleanDecision.Unavailable;
            if (size <= 0) return SystemCleanDecision.NothingToClean;
        }
        if (RunsAtOnce(item, trigger)) return SystemCleanDecision.Run;
        if (CooldownEnd(history, now, rules) is not null)
            return history.LowYieldStreak > 0 ? SystemCleanDecision.LowYield : SystemCleanDecision.CoolingDown;
        if (MinimumBytes(item, rules) is { } minimum && readings.For(item) < minimum) return SystemCleanDecision.BelowThreshold;
        if (item == SystemCleanItems.AllStandby)
        {
            if (readings.Free is not { } free) return SystemCleanDecision.Unavailable;
            if (free >= rules.AllStandbyFreeBelowMegabytes * Mb) return SystemCleanDecision.EnoughFree;
            if (readings.Standby < readings.TotalPhysical * AllStandbyMinimumShare) return SystemCleanDecision.BelowThreshold;
        }
        // Duplicate pages build up whether or not memory is tight, and combining costs no disk access.
        if (trigger == SystemCleanTrigger.Automatic && !memoryPressure && item != SystemCleanItems.CombinePages)
            return SystemCleanDecision.WaitingForPressure;
        return SystemCleanDecision.Run;
    }
}

/// <summary>Bytes: the change in the item's own figure; null when it only shows later (registry).</summary>
public readonly record struct SystemCleanResult(SystemCleanItems Item, bool Success, long? Bytes, string? Error = null);

public interface ISystemCleaner
{
    /// <summary>Two cheap queries; the registry size comes from the process capture.</summary>
    SystemCleanReadings Read(long totalPhysicalBytes, long? registryBytes);
    /// <summary>Blocking; page combining takes a second or two.</summary>
    SystemCleanResult Clean(SystemCleanItems item);
}

/// <summary>
/// The same Windows interfaces Mem Reduct uses. Most are undocumented, so every item fails on its
/// own and is reported as failed rather than assumed to have worked. Windows also answers
/// "success" when it freed nothing, hence the before/after figures.
/// </summary>
public sealed class SystemCleaner : ISystemCleaner
{
    private const int PerformanceClass = 2;
    private const int FileCacheClass = 21;
    private const int MemoryListClass = 80;
    private const int CombineClass = 130;
    private const int RegistryClass = 155;
    private const int CommandFlushModified = 3;
    private const int CommandPurgeStandby = 4;
    private const int CommandPurgeLowPriorityStandby = 5;
    private const int DirtyFilePagesOffset = 0x138;

    private readonly MemoryCompositionReader _lists = new();
    private bool? _quotaEnabled;

    public SystemCleanReadings Read(long totalPhysicalBytes, long? registryBytes)
    {
        var lists = _lists.ReadLists();
        return new SystemCleanReadings(
            ReadFileCache(), lists?.LowPriorityStandbyBytes, registryBytes, lists?.StandbyBytes,
            lists?.ModifiedBytes, ReadDirtyFileCache(), lists?.FreeBytes, totalPhysicalBytes);
    }

    public SystemCleanResult Clean(SystemCleanItems item)
    {
        try
        {
            return item switch
            {
                SystemCleanItems.FileCache => Measure(item, ReadFileCache, EmptyFileCache),
                SystemCleanItems.LowPriorityStandby => Measure(item, () => _lists.ReadLists()?.LowPriorityStandbyBytes, () => MemoryListCommand(CommandPurgeLowPriorityStandby)),
                SystemCleanItems.AllStandby => Measure(item, () => _lists.ReadLists()?.StandbyBytes, () => MemoryListCommand(CommandPurgeStandby)),
                SystemCleanItems.ModifiedPages => Measure(item, () => _lists.ReadLists()?.ModifiedBytes, () => MemoryListCommand(CommandFlushModified)),
                SystemCleanItems.ModifiedFileCache => Measure(item, ReadDirtyFileCache, FlushVolumes),
                SystemCleanItems.Registry => new SystemCleanResult(item, ReconcileRegistry() is var error && error is null, null, error),
                SystemCleanItems.CombinePages => CombinePages(),
                _ => new SystemCleanResult(item, false, null, "unknown item")
            };
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or ExternalException or IOException or UnauthorizedAccessException)
        {
            return new SystemCleanResult(item, false, null, exception.Message);
        }
    }

    private static SystemCleanResult Measure(SystemCleanItems item, Func<long?> read, Func<string?> run)
    {
        var before = read();
        var error = run();
        var after = read();
        return new SystemCleanResult(item, error is null,
            error is null && before is { } from && after is { } to ? Math.Max(0, from - to) : null, error);
    }

    private static string? Status(uint status) => status == 0 ? null : $"0x{status:X8}";

    private unsafe string? MemoryListCommand(int command)
    {
        // Reading the lists enables the privilege the commands need.
        if (_lists.ReadLists() is null) return "privilege unavailable";
        return Status(NtSetSystemInformation(MemoryListClass, &command, sizeof(int)));
    }

    private unsafe SystemCleanResult CombinePages()
    {
        if (_lists.ReadLists() is null) return new(SystemCleanItems.CombinePages, false, null, "privilege unavailable");
        var information = new CombineInformation();
        var error = Status(NtSetSystemInformation(CombineClass, &information, (uint)sizeof(CombineInformation)));
        return new(SystemCleanItems.CombinePages, error is null,
            error is null ? (long)information.PagesCombined * Environment.SystemPageSize : null, error);
    }

    private static unsafe string? ReconcileRegistry() => Status(NtSetSystemInformation(RegistryClass, null, 0));

    private string? EmptyFileCache()
    {
        _quotaEnabled ??= MemoryCompositionReader.TryEnablePrivilege("SeIncreaseQuotaPrivilege");
        if (_quotaEnabled != true) return "privilege unavailable";
        // (-1, -1) empties the cache's working set once and leaves its size limits alone.
        return SetSystemFileCacheSize(-1, -1, 0) ? null : $"win32 {Marshal.GetLastWin32Error()}";
    }

    private static string? FlushVolumes()
    {
        string? error = "no volume";
        var flushed = false;
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed) continue;
            var handle = CreateFile($@"\\.\{drive.Name[0]}:", 0x40000000 /* GENERIC_WRITE */, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle == new IntPtr(-1)) { error = $"win32 {Marshal.GetLastWin32Error()}"; continue; }
            if (FlushFileBuffers(handle)) flushed = true;
            else error = $"win32 {Marshal.GetLastWin32Error()}";
            CloseHandle(handle);
        }
        return flushed ? null : error;
    }

    private static unsafe long? ReadFileCache()
    {
        var information = stackalloc ulong[8];
        return NtQuerySystemInformation(FileCacheClass, information, 64, out _) == 0 ? (long)information[0] : null;
    }

    private static unsafe long? ReadDirtyFileCache()
    {
        // CcTotalDirtyPages, present since Windows 10; older systems return a shorter block.
        var information = stackalloc byte[1024];
        return NtQuerySystemInformation(PerformanceClass, information, 1024, out var length) == 0 && length >= DirtyFilePagesOffset + sizeof(ulong)
            ? (long)*(ulong*)(information + DirtyFilePagesOffset) * Environment.SystemPageSize
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CombineInformation
    {
        public IntPtr Handle;
        public UIntPtr PagesCombined;
    }

    [DllImport("ntdll.dll")]
    private static extern unsafe uint NtQuerySystemInformation(int informationClass, void* information, uint length, out uint returnLength);

    [DllImport("ntdll.dll")]
    private static extern unsafe uint NtSetSystemInformation(int informationClass, void* information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetSystemFileCacheSize(IntPtr minimum, IntPtr maximum, int flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
