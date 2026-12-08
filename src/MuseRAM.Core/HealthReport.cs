using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MuseRAM.Core;

// Memory health report: the sampler's existing captures are folded into one bucket per local
// clock hour (no extra sampling), written once an hour to a small daily file, and turned into a
// report only when someone opens it.

/// <summary>Whole-machine figures for one clock hour.</summary>
public sealed record HealthSystemHour(
    double CoverageSeconds,
    double AverageLoadPercent,
    double PeakLoadPercent,
    double SecondsAbove85,
    double SecondsAbove90,
    double AverageCommitPercent,
    double PeakCommitPercent,
    long TotalPhysicalBytes)
{
    /// <summary>Average memory composition over the hour; null in files written before it was recorded.</summary>
    public HealthCompositionHour? Composition { get; init; }
}

/// <summary>Hourly average of <see cref="MemoryComposition"/> parts, weighted by observed seconds.</summary>
public sealed record HealthCompositionHour(
    double Seconds,
    long Processes,
    long Kernel,
    long Compression,
    long SharedOther,
    long Modified,
    long Standby,
    long Free,
    bool HasLists)
{
    public static HealthCompositionHour? Average(IEnumerable<HealthCompositionHour?> parts)
    {
        var list = parts.Where(part => part is { Seconds: > 0 }).Select(part => part!).ToArray();
        // Hours with the page lists split available memory into standby and free; mixing them
        // with hours that could not would blur both, so use those hours alone when there are any.
        if (list.Any(part => part.HasLists)) list = list.Where(part => part.HasLists).ToArray();
        var seconds = list.Sum(part => part.Seconds);
        if (seconds <= 0) return null;
        long Weighted(Func<HealthCompositionHour, long> value) => (long)(list.Sum(part => (double)value(part) * part.Seconds) / seconds);
        return new HealthCompositionHour(
            seconds,
            Weighted(part => part.Processes),
            Weighted(part => part.Kernel),
            Weighted(part => part.Compression),
            Weighted(part => part.SharedOther),
            Weighted(part => part.Modified),
            Weighted(part => part.Standby),
            Weighted(part => part.Free),
            list.All(part => part.HasLists));
    }
}

/// <summary>
/// One application family for one clock hour. "Main" is the family's largest private-memory
/// process, retained while it remains at least half as large as the current largest process.
/// </summary>
public sealed record HealthAppHour(
    string Key,
    string Name,
    double CoverageSeconds,
    long AverageWorkingSetBytes,
    long PeakWorkingSetBytes,
    long AveragePrivateBytes,
    long PeakPrivateBytes,
    double ForegroundSeconds,
    double BackgroundSeconds,
    double BackgroundCpuPercent,
    double BackgroundIoBytesPerSecond,
    int NewProcessCount,
    long MainStartFileTimeUtc,
    long MainPrivateFirstBytes,
    long MainPrivateLastBytes,
    long MainHandlesFirst,
    long MainHandlesLast,
    long MainHandlesMin)
{
    /// <summary>Average private working set (resident, unshared); 0 in files written before it was recorded.</summary>
    public long AveragePrivateWorkingSetBytes { get; init; }
}

public sealed record HealthHour(
    DateTimeOffset Start,
    HealthSystemHour System,
    IReadOnlyList<HealthAppHour> Apps)
{
    /// <summary>MuseRAM's own memory over the hour; null in files written before it was recorded.</summary>
    public HealthSelfHour? Self { get; init; }
}

/// <summary>
/// MuseRAM's own private working set over one hour (the process is left out of the families),
/// and how long its main window was open, which is what usually lifts it.
/// </summary>
public sealed record HealthSelfHour(
    double CoverageSeconds,
    long AveragePrivateWorkingSetBytes,
    long PeakPrivateWorkingSetBytes,
    long MinimumPrivateWorkingSetBytes,
    double WindowOpenSeconds)
{
    public static HealthSelfHour? Merge(IEnumerable<HealthSelfHour?> parts)
    {
        var list = parts.Where(part => part is { CoverageSeconds: > 0 }).Select(part => part!).ToArray();
        if (list.Length == 0) return null;
        var coverage = list.Sum(part => part.CoverageSeconds);
        return new HealthSelfHour(
            Math.Min(3600, coverage),
            (long)(list.Sum(part => (double)part.AveragePrivateWorkingSetBytes * part.CoverageSeconds) / coverage),
            list.Max(part => part.PeakPrivateWorkingSetBytes),
            list.Min(part => part.MinimumPrivateWorkingSetBytes),
            Math.Min(3600, list.Sum(part => part.WindowOpenSeconds)));
    }
}

public static class HealthRecordingPolicy
{
    /// <summary>One capture never counts for more than this, so sleep or hibernation gaps are not counted as observed time.</summary>
    public static readonly TimeSpan MaximumSampleWeight = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FirstSampleWeight = TimeSpan.FromSeconds(3);
    public const long MinimumRecordedBytes = 50L * 1024 * 1024;
    public const double MinimumRecordedBackgroundCpuPercent = 2;
    public const long MinimumRecordedHandles = 5_000;
    public const int RetentionDays = 7;

    /// <summary>Only families worth looking at are written; the rest would only grow the file.</summary>
    public static bool ShouldRecord(HealthAppHour app) =>
        app.CoverageSeconds > 0 &&
        (app.AveragePrivateBytes >= MinimumRecordedBytes ||
         app.AverageWorkingSetBytes >= MinimumRecordedBytes ||
         app.BackgroundCpuPercent >= MinimumRecordedBackgroundCpuPercent ||
         app.MainHandlesLast >= MinimumRecordedHandles);

    public static DateTimeOffset HourStart(DateTimeOffset localTime) =>
        new(localTime.Year, localTime.Month, localTime.Day, localTime.Hour, 0, 0, localTime.Offset);
}

/// <summary>Folds captures into the current clock hour; hands back the finished hour when the clock moves on.</summary>
public sealed class HealthAccumulator
{
    private readonly Dictionary<string, AppBucket> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(int ProcessId, long Start)> _knownProcesses = new();
    private readonly HashSet<(int ProcessId, long Start)> _seenProcesses = new();
    private SystemBucket _system = new();
    private SelfBucket _self = new();
    private DateTimeOffset? _hourStart;
    private DateTimeOffset? _lastObservedAt;

    public DateTimeOffset? CurrentHourStart => _hourStart;

    /// <summary>Adds one capture. Returns the previous hour when <paramref name="localNow"/> falls in a new one.</summary>
    public HealthHour? Observe(
        DateTimeOffset localNow,
        MemorySnapshot memory,
        IReadOnlyList<ProcessFamilySnapshot> families,
        MemoryComposition? composition = null,
        long selfPrivateWorkingSetBytes = 0,
        bool windowOpen = false)
    {
        var hour = HealthRecordingPolicy.HourStart(localNow);
        HealthHour? completed = null;
        if (_hourStart is { } current && hour != current)
        {
            completed = Build(current);
            Reset();
        }
        _hourStart = hour;

        var weight = _lastObservedAt is { } last
            ? Math.Clamp((localNow - last).TotalSeconds, 0, HealthRecordingPolicy.MaximumSampleWeight.TotalSeconds)
            : HealthRecordingPolicy.FirstSampleWeight.TotalSeconds;
        _lastObservedAt = localNow;
        if (weight <= 0) return completed;

        _system.Add(weight, memory, composition);
        _self.Add(weight, selfPrivateWorkingSetBytes, windowOpen);
        _seenProcesses.Clear();
        foreach (var family in families)
        {
            if (family.Processes.Count == 0) continue;
            if (!_apps.TryGetValue(family.Key, out var bucket))
            {
                bucket = new AppBucket(family.Key);
                _apps[family.Key] = bucket;
            }
            var newProcesses = 0;
            foreach (var process in family.Processes)
            {
                var identity = (process.ProcessId, process.StartTimeFileTimeUtc ?? 0);
                _seenProcesses.Add(identity);
                if (_knownProcesses.Count > 0 && !_knownProcesses.Contains(identity)) newProcesses++;
            }
            bucket.Add(weight, family, newProcesses);
        }
        _knownProcesses.Clear();
        _knownProcesses.UnionWith(_seenProcesses);
        return completed;
    }

    /// <summary>The hour so far, for writing on exit; null when nothing was observed.</summary>
    public HealthHour? Snapshot() => _hourStart is { } hour && _system.CoverageSeconds > 0 ? Build(hour) : null;

    /// <summary>Starts the current hour over after its partial data was written.</summary>
    public void Reset()
    {
        _apps.Clear();
        _system = new SystemBucket();
        _self = new SelfBucket();
    }

    private HealthHour Build(DateTimeOffset hour) => new(
        hour,
        _system.Build(),
        _apps.Values
            .Select(bucket => bucket.Build())
            .Where(HealthRecordingPolicy.ShouldRecord)
            .OrderByDescending(app => app.AveragePrivateBytes)
            .ToArray())
    {
        Self = _self.Build()
    };

    private sealed class SelfBucket
    {
        private double _coverage;
        private double _sum;
        private long _peak;
        private long _minimum = long.MaxValue;
        private double _windowOpen;

        public void Add(double weight, long privateWorkingSet, bool windowOpen)
        {
            if (privateWorkingSet <= 0) return;
            _coverage += weight;
            _sum += privateWorkingSet * weight;
            _peak = Math.Max(_peak, privateWorkingSet);
            _minimum = Math.Min(_minimum, privateWorkingSet);
            if (windowOpen) _windowOpen += weight;
        }

        public HealthSelfHour? Build() => _coverage <= 0
            ? null
            : new HealthSelfHour(Math.Round(_coverage), (long)(_sum / _coverage), _peak, _minimum, Math.Round(_windowOpen));
    }

    private sealed class SystemBucket
    {
        public double CoverageSeconds;
        private double _load;
        private double _peakLoad;
        private double _above85;
        private double _above90;
        private double _commit;
        private double _peakCommit;
        private long _total;
        private double _compositionSeconds;
        private double _processes, _kernel, _compression, _sharedOther, _modified, _standby, _free;
        private bool _hasLists = true;

        public void Add(double weight, MemorySnapshot memory, MemoryComposition? composition)
        {
            if (composition is { } parts)
            {
                _compositionSeconds += weight;
                _processes += parts.Processes * weight;
                _kernel += parts.Kernel * weight;
                _compression += parts.Compression * weight;
                _sharedOther += parts.SharedOther * weight;
                _modified += parts.Modified * weight;
                _standby += parts.Standby * weight;
                _free += parts.Free * weight;
                _hasLists &= parts.HasLists;
            }
            CoverageSeconds += weight;
            _load += memory.LoadPercent * weight;
            _peakLoad = Math.Max(_peakLoad, memory.LoadPercent);
            if (memory.LoadPercent >= 85) _above85 += weight;
            if (memory.LoadPercent >= 90) _above90 += weight;
            var commit = memory.CommitLoadPercent;
            _commit += commit * weight;
            _peakCommit = Math.Max(_peakCommit, commit);
            if (memory.TotalPhysicalBytes > 0) _total = (long)memory.TotalPhysicalBytes;
        }

        public HealthSystemHour Build() => new(
            Math.Round(CoverageSeconds),
            CoverageSeconds > 0 ? _load / CoverageSeconds : 0,
            _peakLoad,
            Math.Round(_above85),
            Math.Round(_above90),
            CoverageSeconds > 0 ? _commit / CoverageSeconds : 0,
            _peakCommit,
            _total)
        {
            Composition = _compositionSeconds <= 0 ? null : new HealthCompositionHour(
                Math.Round(_compositionSeconds),
                (long)(_processes / _compositionSeconds),
                (long)(_kernel / _compositionSeconds),
                (long)(_compression / _compositionSeconds),
                (long)(_sharedOther / _compositionSeconds),
                (long)(_modified / _compositionSeconds),
                (long)(_standby / _compositionSeconds),
                (long)(_free / _compositionSeconds),
                _hasLists)
        };
    }

    private sealed class AppBucket
    {
        private readonly string _key;
        private string _name = string.Empty;
        private double _coverage;
        private double _workingSet;
        private long _peakWorkingSet;
        private double _private;
        private long _peakPrivate;
        private double _foreground;
        private double _background;
        private double _backgroundCpu;
        private double _backgroundIo;
        private int _newProcesses;
        private long _mainStart;
        private int? _mainProcessId;
        private long _mainPrivateFirst;
        private long _mainPrivateLast;
        private long _mainHandlesFirst;
        private long _mainHandlesLast;
        private long _mainHandlesMin = long.MaxValue;
        private double _privateWorkingSet;

        public AppBucket(string key) => _key = key;

        public void Add(double weight, ProcessFamilySnapshot family, int newProcesses)
        {
            _coverage += weight;
            var workingSet = family.WorkingSetBytes;
            var privateBytes = family.Processes.Sum(process => Math.Max(0, process.PrivateBytes));
            _privateWorkingSet += family.Processes.Sum(process => Math.Max(0, process.PrivateWorkingSetBytes)) * (double)weight;
            _workingSet += workingSet * weight;
            _peakWorkingSet = Math.Max(_peakWorkingSet, workingSet);
            _private += privateBytes * weight;
            _peakPrivate = Math.Max(_peakPrivate, privateBytes);
            if (family.HasForegroundProcess)
            {
                _foreground += weight;
            }
            else
            {
                _background += weight;
                _backgroundCpu += family.CpuPercent * weight;
                _backgroundIo += family.IoBytesPerSecond * weight;
            }
            _newProcesses += newProcesses;

            var main = MainProcess(family);
            _name = main?.Name ?? family.DisplayName;
            if (main is null) return;
            var start = main.StartTimeFileTimeUtc ?? 0;
            if (start != _mainStart || main.ProcessId != _mainProcessId)
            {
                // A different subject process (restart) starts the hour's main series over.
                _mainStart = start;
                _mainProcessId = main.ProcessId;
                _mainPrivateFirst = main.PrivateBytes;
                _mainHandlesFirst = main.HandleCount;
                _mainHandlesMin = main.HandleCount;
            }
            _mainPrivateLast = main.PrivateBytes;
            _mainHandlesLast = main.HandleCount;
            _mainHandlesMin = Math.Min(_mainHandlesMin, main.HandleCount);
        }

        public HealthAppHour Build() => new(
            _key,
            _name,
            Math.Round(_coverage),
            _coverage > 0 ? (long)(_workingSet / _coverage) : 0,
            _peakWorkingSet,
            _coverage > 0 ? (long)(_private / _coverage) : 0,
            _peakPrivate,
            Math.Round(_foreground),
            Math.Round(_background),
            _background > 0 ? Math.Round(_backgroundCpu / _background, 2) : 0,
            _background > 0 ? Math.Round(_backgroundIo / _background) : 0,
            _newProcesses,
            _mainStart,
            _mainPrivateFirst,
            _mainPrivateLast,
            _mainHandlesFirst,
            _mainHandlesLast,
            _mainHandlesMin == long.MaxValue ? 0 : _mainHandlesMin)
        {
            AveragePrivateWorkingSetBytes = _coverage > 0 ? (long)(_privateWorkingSet / _coverage) : 0
        };

        private ProcessSnapshot? MainProcess(ProcessFamilySnapshot family)
        {
            ProcessSnapshot? main = null;
            ProcessSnapshot? tracked = null;
            foreach (var process in family.Processes)
            {
                if (process.ProcessId == _mainProcessId && (process.StartTimeFileTimeUtc ?? 0) == _mainStart)
                    tracked = process;
                if (main is null ||
                    process.PrivateBytes > main.PrivateBytes ||
                    (process.PrivateBytes == main.PrivateBytes && process.ProcessId < main.ProcessId))
                {
                    main = process;
                }
            }
            if (tracked is not null && main is not null && tracked.PrivateBytes >= main.PrivateBytes / 2d)
                return tracked;
            return main;
        }
    }
}

/// <summary>Daily files under <c>health\</c>: <c>yyyy-MM-dd.json</c>, one compact line per hour, kept for 7 days.</summary>
public sealed class HealthDataStore
{
    public const int CurrentSchemaVersion = 1;
    private readonly string _directory;

    public HealthDataStore(string directory) => _directory = directory;

    public string Directory => _directory;

    public string FileFor(DateTimeOffset hourStart) =>
        Path.Combine(_directory, hourStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");

    /// <summary>Appends one hour to its day's file (atomic replace). A partial hour written on exit is merged on read.</summary>
    public void Append(HealthHour hour)
    {
        System.IO.Directory.CreateDirectory(_directory);
        var path = FileFor(hour.Start);
        var lines = new List<string>();
        if (File.Exists(path))
        {
            lines.AddRange(File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)));
        }
        if (lines.Count == 0) lines.Add($"{{\"v\":{CurrentSchemaVersion}}}");
        lines.Add(Serialize(hour));
        var temporary = path + ".tmp";
        File.WriteAllLines(temporary, lines, new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    /// <summary>Hours from the last <paramref name="days"/> days, same-hour pieces merged, oldest first. Unreadable lines are skipped.</summary>
    public IReadOnlyList<HealthHour> Load(DateTimeOffset localNow, int days = HealthRecordingPolicy.RetentionDays)
    {
        var hours = new List<HealthHour>();
        if (!System.IO.Directory.Exists(_directory)) return hours;
        var since = HealthRecordingPolicy.HourStart(localNow).AddDays(-days);
        for (var day = 0; day <= days; day++)
        {
            var path = FileFor(localNow.AddDays(-day));
            if (!File.Exists(path)) continue;
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var line in lines)
            {
                if (TryDeserialize(line, out var hour) && hour.Start >= since && hour.Start <= localNow)
                    hours.Add(hour);
            }
        }
        return Merge(hours);
    }

    /// <summary>Deletes day files older than the retention window; returns how many were removed.</summary>
    public int Prune(DateTimeOffset localNow, int days = HealthRecordingPolicy.RetentionDays)
    {
        if (!System.IO.Directory.Exists(_directory)) return 0;
        var oldest = DateOnly.FromDateTime(localNow.Date).AddDays(-days);
        var removed = 0;
        foreach (var path in System.IO.Directory.EnumerateFiles(_directory, "????-??-??.json"))
        {
            if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date >= oldest)
                continue;
            try { File.Delete(path); removed++; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>Removes every day file (the "clear data" action).</summary>
    public void Clear()
    {
        if (!System.IO.Directory.Exists(_directory)) return;
        foreach (var path in System.IO.Directory.EnumerateFiles(_directory, "????-??-??.json*"))
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static IReadOnlyList<HealthHour> Merge(IEnumerable<HealthHour> hours) => hours
        .GroupBy(hour => hour.Start)
        .Select(group => group.Count() == 1 ? group.First() : MergeHour(group.ToArray()))
        .OrderBy(hour => hour.Start)
        .ToArray();

    private static HealthHour MergeHour(IReadOnlyList<HealthHour> parts)
    {
        var coverage = parts.Sum(part => part.System.CoverageSeconds);
        double Weighted(Func<HealthSystemHour, double> value) => coverage <= 0
            ? 0
            : parts.Sum(part => value(part.System) * part.System.CoverageSeconds) / coverage;
        var system = new HealthSystemHour(
            Math.Min(3600, coverage),
            Weighted(s => s.AverageLoadPercent),
            parts.Max(part => part.System.PeakLoadPercent),
            parts.Sum(part => part.System.SecondsAbove85),
            parts.Sum(part => part.System.SecondsAbove90),
            Weighted(s => s.AverageCommitPercent),
            parts.Max(part => part.System.PeakCommitPercent),
            parts.Max(part => part.System.TotalPhysicalBytes))
        {
            Composition = HealthCompositionHour.Average(parts.Select(part => part.System.Composition))
        };
        var apps = parts
            .SelectMany(part => part.Apps)
            .GroupBy(app => app.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => MergeApp(group.ToArray()))
            .ToArray();
        return new HealthHour(parts[0].Start, system, apps)
        {
            Self = HealthSelfHour.Merge(parts.Select(part => part.Self))
        };
    }

    private static HealthAppHour MergeApp(IReadOnlyList<HealthAppHour> parts)
    {
        if (parts.Count == 1) return parts[0];
        var coverage = parts.Sum(part => part.CoverageSeconds);
        var background = parts.Sum(part => part.BackgroundSeconds);
        long Weighted(Func<HealthAppHour, long> value) => coverage <= 0
            ? 0
            : (long)(parts.Sum(part => (double)value(part) * part.CoverageSeconds) / coverage);
        double BackgroundWeighted(Func<HealthAppHour, double> value) => background <= 0
            ? 0
            : parts.Sum(part => value(part) * part.BackgroundSeconds) / background;
        var first = parts[0];
        var last = parts[^1];
        var sameMain = parts.All(part => part.MainStartFileTimeUtc == last.MainStartFileTimeUtc);
        return new HealthAppHour(
            last.Key,
            last.Name,
            coverage,
            Weighted(part => part.AverageWorkingSetBytes),
            parts.Max(part => part.PeakWorkingSetBytes),
            Weighted(part => part.AveragePrivateBytes),
            parts.Max(part => part.PeakPrivateBytes),
            parts.Sum(part => part.ForegroundSeconds),
            background,
            BackgroundWeighted(part => part.BackgroundCpuPercent),
            BackgroundWeighted(part => part.BackgroundIoBytesPerSecond),
            parts.Sum(part => part.NewProcessCount),
            last.MainStartFileTimeUtc,
            sameMain ? first.MainPrivateFirstBytes : last.MainPrivateFirstBytes,
            last.MainPrivateLastBytes,
            sameMain ? first.MainHandlesFirst : last.MainHandlesFirst,
            last.MainHandlesLast,
            sameMain ? parts.Min(part => part.MainHandlesMin) : last.MainHandlesMin)
        {
            AveragePrivateWorkingSetBytes = Weighted(part => part.AveragePrivateWorkingSetBytes)
        };
    }

    // Compact line: {"t":"2026-11-19T20:00:00+08:00","s":[...8 numbers],"a":[["key","name",...16 numbers],...],"m":[...5 numbers]}
    internal static string Serialize(HealthHour hour)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("t", hour.Start.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
            writer.WriteStartArray("s");
            var s = hour.System;
            writer.WriteNumberValue(s.CoverageSeconds);
            writer.WriteNumberValue(Math.Round(s.AverageLoadPercent, 1));
            writer.WriteNumberValue(Math.Round(s.PeakLoadPercent, 1));
            writer.WriteNumberValue(s.SecondsAbove85);
            writer.WriteNumberValue(s.SecondsAbove90);
            writer.WriteNumberValue(Math.Round(s.AverageCommitPercent, 1));
            writer.WriteNumberValue(Math.Round(s.PeakCommitPercent, 1));
            writer.WriteNumberValue(s.TotalPhysicalBytes);
            if (s.Composition is { } composition)
            {
                writer.WriteNumberValue(composition.Seconds);
                writer.WriteNumberValue(composition.Processes);
                writer.WriteNumberValue(composition.Kernel);
                writer.WriteNumberValue(composition.Compression);
                writer.WriteNumberValue(composition.SharedOther);
                writer.WriteNumberValue(composition.Modified);
                writer.WriteNumberValue(composition.Standby);
                writer.WriteNumberValue(composition.Free);
                writer.WriteNumberValue(composition.HasLists ? 1 : 0);
            }
            writer.WriteEndArray();
            writer.WriteStartArray("a");
            foreach (var a in hour.Apps)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(a.Key);
                writer.WriteStringValue(a.Name);
                writer.WriteNumberValue(a.CoverageSeconds);
                writer.WriteNumberValue(a.AverageWorkingSetBytes);
                writer.WriteNumberValue(a.PeakWorkingSetBytes);
                writer.WriteNumberValue(a.AveragePrivateBytes);
                writer.WriteNumberValue(a.PeakPrivateBytes);
                writer.WriteNumberValue(a.ForegroundSeconds);
                writer.WriteNumberValue(a.BackgroundSeconds);
                writer.WriteNumberValue(a.BackgroundCpuPercent);
                writer.WriteNumberValue(a.BackgroundIoBytesPerSecond);
                writer.WriteNumberValue(a.NewProcessCount);
                writer.WriteNumberValue(a.MainStartFileTimeUtc);
                writer.WriteNumberValue(a.MainPrivateFirstBytes);
                writer.WriteNumberValue(a.MainPrivateLastBytes);
                writer.WriteNumberValue(a.MainHandlesFirst);
                writer.WriteNumberValue(a.MainHandlesLast);
                writer.WriteNumberValue(a.MainHandlesMin);
                writer.WriteNumberValue(a.AveragePrivateWorkingSetBytes);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
            if (hour.Self is { } self)
            {
                writer.WriteStartArray("m");
                writer.WriteNumberValue(self.CoverageSeconds);
                writer.WriteNumberValue(self.AveragePrivateWorkingSetBytes);
                writer.WriteNumberValue(self.PeakPrivateWorkingSetBytes);
                writer.WriteNumberValue(self.MinimumPrivateWorkingSetBytes);
                writer.WriteNumberValue(self.WindowOpenSeconds);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static bool TryDeserialize(string line, out HealthHour hour)
    {
        hour = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("t", out var time) ||
                !DateTimeOffset.TryParse(time.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
                !root.TryGetProperty("s", out var s) || s.GetArrayLength() < 8 ||
                !root.TryGetProperty("a", out var a))
                return false;
            var system = new HealthSystemHour(
                s[0].GetDouble(), s[1].GetDouble(), s[2].GetDouble(), s[3].GetDouble(),
                s[4].GetDouble(), s[5].GetDouble(), s[6].GetDouble(), s[7].GetInt64())
            {
                Composition = s.GetArrayLength() >= 17
                    ? new HealthCompositionHour(s[8].GetDouble(), s[9].GetInt64(), s[10].GetInt64(), s[11].GetInt64(),
                        s[12].GetInt64(), s[13].GetInt64(), s[14].GetInt64(), s[15].GetInt64(), s[16].GetInt32() != 0)
                    : null
            };
            var apps = new List<HealthAppHour>();
            foreach (var item in a.EnumerateArray())
            {
                if (item.GetArrayLength() < 18) continue;
                apps.Add(new HealthAppHour(
                    item[0].GetString() ?? string.Empty,
                    item[1].GetString() ?? string.Empty,
                    item[2].GetDouble(),
                    item[3].GetInt64(),
                    item[4].GetInt64(),
                    item[5].GetInt64(),
                    item[6].GetInt64(),
                    item[7].GetDouble(),
                    item[8].GetDouble(),
                    item[9].GetDouble(),
                    item[10].GetDouble(),
                    item[11].GetInt32(),
                    item[12].GetInt64(),
                    item[13].GetInt64(),
                    item[14].GetInt64(),
                    item[15].GetInt64(),
                    item[16].GetInt64(),
                    item[17].GetInt64())
                {
                    AveragePrivateWorkingSetBytes = item.GetArrayLength() >= 19 ? item[18].GetInt64() : 0
                });
            }
            HealthSelfHour? selfHour = null;
            if (root.TryGetProperty("m", out var m) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() >= 5)
                selfHour = new HealthSelfHour(m[0].GetDouble(), m[1].GetInt64(), m[2].GetInt64(), m[3].GetInt64(), m[4].GetDouble());
            hour = new HealthHour(start, system, apps) { Self = selfHour };
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }
}

public enum HealthAnomalyKind
{
    GrowingMemory,
    BusyInBackground,
    GrowingHandles,
    LargerThanUsual
}

public sealed record HealthAnomaly(
    HealthAnomalyKind Kind,
    string Key,
    string Name,
    DateTimeOffset From,
    DateTimeOffset To,
    long StartValue,
    long EndValue,
    double Hours,
    double Rate,
    IReadOnlyList<double> Series)
{
    public bool IsOngoing { get; init; }
}

public sealed record HealthTopApp(
    string Key,
    string Name,
    long AveragePrivateBytes,
    long AverageWorkingSetBytes,
    long PeakPrivateBytes,
    double ForegroundShare,
    IReadOnlyList<double> Series)
{
    /// <summary>Average private working set over the observed time (resident, unshared), for the composition bar.</summary>
    public long AveragePrivateWorkingSetBytes { get; init; }
}

public sealed record HealthReport(
    DateTimeOffset GeneratedAt,
    int RangeHours,
    int DaysWithData,
    double CoveredHours,
    double AverageLoadPercent,
    double PeakLoadPercent,
    double PeakCommitPercent,
    double MinutesAbove85PerDay,
    double MinutesAbove90PerDay,
    int? BusiestHourOfDay,
    IReadOnlyList<HealthHeatDay> Heat,
    IReadOnlyList<HealthTopApp> TopApps,
    IReadOnlyList<HealthAnomaly> Anomalies)
{
    public bool HasData => CoveredHours > 0;
    /// <summary>Minutes at 85% or more on each day of the range, oldest first.</summary>
    public IReadOnlyList<HealthDailyTight> DailyTight { get; init; } = Array.Empty<HealthDailyTight>();
    /// <summary>Minutes at 85% or more in each of the range's clock hours, oldest first (24 values for 24 hours).</summary>
    public IReadOnlyList<double> HourlyTightMinutes { get; init; } = Array.Empty<double>();
    /// <summary>Total time at 85% or more in the range, in hours.</summary>
    public double HoursAbove85 { get; init; }
    /// <summary>Start of the hour that reached <see cref="PeakLoadPercent"/>; null without data.</summary>
    public DateTimeOffset? PeakLoadAt { get; init; }
    /// <summary>Hourly private memory of the top consumers, stacked, plus everything else recorded.</summary>
    public HealthTrend Trend { get; init; } = HealthTrend.Empty;
    /// <summary>Average memory composition over the range; null when no hour recorded it.</summary>
    public HealthCompositionHour? AverageComposition { get; init; }
    /// <summary>MuseRAM's own memory per hour, aligned with <see cref="Trend"/>; null when no hour recorded it.</summary>
    public HealthSelfTrend? Self { get; init; }
}

/// <summary>
/// MuseRAM's own private working set per hour of the range (null where not recorded), with the
/// range's average, median, lowest and highest, and the latest recorded hour.
/// </summary>
public sealed record HealthSelfTrend(
    IReadOnlyList<DateTimeOffset> Hours,
    IReadOnlyList<HealthSelfHour?> Values,
    long Average,
    long Median,
    long Minimum,
    long Peak,
    long Latest,
    double WindowOpenSeconds)
{
    /// <summary>
    /// Average over the hours the window stayed closed throughout: what MuseRAM costs from the
    /// tray, which a live reading taken with the window open can never show. Null without such hours.
    /// </summary>
    public long? TrayAverage { get; init; }

    /// <summary>
    /// <see cref="TrayAverage"/> over hours starting at or after <paramref name="since"/> only (the
    /// user started the record over); null when no such hour stayed in the tray.
    /// </summary>
    public long? TrayAverageSince(DateTimeOffset? since) => since is not { } from
        ? TrayAverage
        : HealthReportBuilder.TrayAverage(Hours.Zip(Values)
            .Where(pair => pair.First >= from && pair.Second is not null)
            .Select(pair => pair.Second!)
            .ToArray());
}

/// <summary>One hour of the heat grid: what the hover card shows.</summary>
public sealed record HealthHeatCell(
    double AverageLoadPercent,
    double PeakLoadPercent,
    double AverageCommitPercent,
    double PeakCommitPercent,
    string? TopAppName,
    long TopAppPrivateBytes)
{
    /// <summary>Family key of <see cref="TopAppName"/>, so the page can tell same-named programs apart.</summary>
    public string? TopAppKey { get; init; }
}

/// <summary>
/// One row of the heat grid. Every day of the range has a row, recorded or not; a null cell
/// was not observed long enough. Hours from <see cref="FirstFutureHour"/> on have not happened yet.
/// </summary>
public sealed record HealthHeatDay(DateOnly Date, IReadOnlyList<HealthHeatCell?> Cells, int FirstFutureHour = 24)
{
    public IReadOnlyList<double?> HourlyLoad => Cells.Select(cell => cell?.AverageLoadPercent).ToArray();
}

public sealed record HealthDailyTight(DateOnly Date, double MinutesAbove85, double CoveredHours);

/// <summary>One series of <see cref="HealthTrend"/>: average private bytes per hour; null where the hour was not recorded.</summary>
public sealed record HealthTrendSeries(string Key, string Name, bool IsOther, IReadOnlyList<double?> Values)
{
    /// <summary>
    /// For "other" only: per hour (aligned with <see cref="Values"/>), the largest programs it
    /// holds, then how many more there are and their total; null where the hour has no value.
    /// </summary>
    public IReadOnlyList<HealthTrendBreakdown?> Breakdown { get; init; } = Array.Empty<HealthTrendBreakdown?>();
}

/// <summary>What one hour of the "other" series holds: the largest programs, and the rest summed.</summary>
public sealed record HealthTrendBreakdown(
    IReadOnlyList<(string Key, string Name, double Bytes)> Largest,
    int RestCount,
    double RestBytes);

/// <summary>Hour starts of the range (oldest first) and the series drawn over them.</summary>
public sealed record HealthTrend(IReadOnlyList<DateTimeOffset> Hours, IReadOnlyList<HealthTrendSeries> Series)
{
    public static readonly HealthTrend Empty = new(Array.Empty<DateTimeOffset>(), Array.Empty<HealthTrendSeries>());
}

public static class HealthReportBuilder
{
    public const double MinimumHourCoverageSeconds = 1800;
    public const long GrowthMinimumBytes = 300L * 1024 * 1024;
    public const double GrowthMinimumRatio = 0.5;
    public const int GrowthMinimumHours = 5;
    public const double BusyCpuPercent = 5;
    public const double BusyIoBytesPerSecond = 1024 * 1024;
    public const int BusyMinimumHours = 2;
    public const long HandleMinimum = 10_000;
    public const double HandleGrowthRatio = 0.5;
    public const int HandleMinimumHours = 6;
    public const int UsualMinimumDays = 3;
    public const double UsualRatio = 2;
    public const long UsualMinimumExtraBytes = 300L * 1024 * 1024;
    public const int TopAppCount = 5;
    public const int TrendSeriesLimit = 7;
    public const int TrendHourRankLimit = 3;
    public const int TrendMinimumRankedHours = 2;
    /// <summary>Programs named in the hover card of "other" for one hour; the rest are summed.</summary>
    public const int TrendBreakdownCount = 5;
    public const long TopAppMinimumBytes = 10L * 1024 * 1024;

    public static HealthReport Build(IReadOnlyList<HealthHour> allHours, DateTimeOffset localNow, int rangeHours)
    {
        var since = HealthRecordingPolicy.HourStart(localNow).AddHours(-(rangeHours - 1));
        var hours = allHours.Where(hour => hour.Start >= since && hour.Start <= localNow)
            .OrderBy(hour => hour.Start).ToArray();
        var covered = hours.Sum(hour => hour.System.CoverageSeconds);
        var days = hours.Where(hour => hour.System.CoverageSeconds > 0)
            .Select(hour => DateOnly.FromDateTime(hour.Start.Date)).Distinct().Count();
        double Weighted(Func<HealthSystemHour, double> value) => covered <= 0
            ? 0
            : hours.Sum(hour => value(hour.System) * hour.System.CoverageSeconds) / covered;
        // Per observed day (24 observed hours), so a machine that was off half the week is not
        // judged as calm; under one observed day it is simply the total.
        var observedDays = Math.Max(1, covered / 86400d);
        var minutes85 = hours.Sum(hour => hour.System.SecondsAbove85) / 60d / observedDays;
        var minutes90 = hours.Sum(hour => hour.System.SecondsAbove90) / 60d / observedDays;

        var topApps = TopApps(hours);
        var peak = hours.Where(hour => hour.System.CoverageSeconds > 0)
            .OrderByDescending(hour => hour.System.PeakLoadPercent).FirstOrDefault();
        return new HealthReport(
            localNow,
            rangeHours,
            days,
            covered / 3600d,
            Weighted(s => s.AverageLoadPercent),
            hours.Length == 0 ? 0 : hours.Max(hour => hour.System.PeakLoadPercent),
            hours.Length == 0 ? 0 : hours.Max(hour => hour.System.PeakCommitPercent),
            minutes85,
            minutes90,
            BusiestHourOfDay(hours),
            Heat(hours, since, localNow, rangeHours),
            topApps,
            Anomalies(allHours, hours, localNow))
        {
            HoursAbove85 = hours.Sum(hour => hour.System.SecondsAbove85) / 3600d,
            PeakLoadAt = peak?.Start,
            Trend = Trend(hours, since, rangeHours, topApps),
            AverageComposition = HealthCompositionHour.Average(hours.Select(hour => hour.System.Composition)),
            Self = SelfTrend(hours, since, rangeHours),
            DailyTight = Days(since, localNow, rangeHours)
                .Select(date =>
                {
                    var day = hours.Where(hour => DateOnly.FromDateTime(hour.Start.Date) == date).ToArray();
                    return new HealthDailyTight(
                        date,
                        day.Sum(hour => hour.System.SecondsAbove85) / 60d,
                        day.Sum(hour => hour.System.CoverageSeconds) / 3600d);
                })
                .ToArray(),
            HourlyTightMinutes = Enumerable.Range(0, rangeHours)
                .Select(offset => since.AddHours(offset))
                .Select(start => hours.Where(hour => hour.Start == start).Sum(hour => hour.System.SecondsAbove85) / 60d)
                .ToArray()
        };
    }

    /// <summary>
    /// The top consumers' average private memory per hour, plus "other" (every other recorded
    /// family). Private memory can be summed across processes, so the stack is meaningful.
    /// </summary>
    internal static HealthTrend Trend(IReadOnlyList<HealthHour> hours, DateTimeOffset since, int rangeHours, IReadOnlyList<HealthTopApp> topApps)
    {
        var starts = Enumerable.Range(0, rangeHours).Select(offset => since.AddHours(offset)).ToArray();
        var byStart = hours.ToDictionary(hour => hour.Start);
        var namedApps = topApps.Select(app => (app.Key, app.Name)).ToList();
        var namedKeys = namedApps.Select(app => app.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rankedHours = hours
            .SelectMany(hour => hour.Apps.OrderByDescending(app => app.AveragePrivateBytes).Take(TrendHourRankLimit))
            .GroupBy(app => app.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var additions = hours
            .SelectMany(hour => hour.Apps.Select(app => (hour.Start, App: app)))
            .GroupBy(item => item.App.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => !namedKeys.Contains(group.Key) && rankedHours.GetValueOrDefault(group.Key) >= TrendMinimumRankedHours)
            .OrderByDescending(group => rankedHours[group.Key])
            // The whole-range coverage divisor is the same for all apps, as in TopApps.
            .ThenByDescending(group => group.Sum(item => (double)item.App.AveragePrivateBytes * item.App.CoverageSeconds))
            .Take(Math.Max(0, TrendSeriesLimit - namedApps.Count))
            .Select(group => (Key: group.Key, Name: group.OrderBy(item => item.Start).Last().App.Name));
        namedApps.AddRange(additions);
        namedKeys.UnionWith(namedApps.Select(app => app.Key));
        // An app that was not running (or not recorded) in an hour has no value there, not zero,
        // so its line breaks instead of dropping to the baseline.
        double? Value(DateTimeOffset start, Func<HealthAppHour, bool> include)
        {
            if (!byStart.TryGetValue(start, out var hour) || hour.System.CoverageSeconds <= 0) return null;
            var apps = hour.Apps.Where(include).ToArray();
            return apps.Length == 0 ? null : apps.Sum(entry => (double)entry.AveragePrivateBytes);
        }
        var series = namedApps
            .Select(app => new HealthTrendSeries(app.Key, app.Name, false, starts
                .Select(start => Value(start, entry => string.Equals(entry.Key, app.Key, StringComparison.OrdinalIgnoreCase)))
                .ToArray()))
            .ToList();
        if (namedApps.Count > 0)
        {
            series.Add(new HealthTrendSeries(string.Empty, string.Empty, true, starts
                .Select(start => Value(start, entry => !namedKeys.Contains(entry.Key)))
                .ToArray())
            {
                Breakdown = starts.Select(start => OtherBreakdown(start)).ToArray()
            });
        }
        return new HealthTrend(starts, series);

        HealthTrendBreakdown? OtherBreakdown(DateTimeOffset start)
        {
            if (!byStart.TryGetValue(start, out var hour) || hour.System.CoverageSeconds <= 0) return null;
            var others = hour.Apps
                .Where(entry => !namedKeys.Contains(entry.Key))
                .OrderByDescending(entry => entry.AveragePrivateBytes)
                .ToArray();
            if (others.Length == 0) return null;
            var largest = others.Take(TrendBreakdownCount).ToArray();
            var rest = others.Skip(TrendBreakdownCount).ToArray();
            return new HealthTrendBreakdown(
                largest.Select(entry => (entry.Key, entry.Name, (double)entry.AveragePrivateBytes)).ToArray(),
                rest.Length,
                rest.Sum(entry => (double)entry.AveragePrivateBytes));
        }
    }

    internal static HealthSelfTrend? SelfTrend(IReadOnlyList<HealthHour> hours, DateTimeOffset since, int rangeHours)
    {
        var starts = Enumerable.Range(0, rangeHours).Select(offset => since.AddHours(offset)).ToArray();
        var byStart = hours.Where(hour => hour.Self is { CoverageSeconds: > 0 })
            .GroupBy(hour => hour.Start)
            .ToDictionary(group => group.Key, group => group.First().Self!);
        if (byStart.Count == 0) return null;
        var values = starts.Select(start => byStart.GetValueOrDefault(start)).ToArray();
        var recorded = values.Where(value => value is not null).Select(value => value!).ToArray();
        var coverage = recorded.Sum(value => value.CoverageSeconds);
        var averages = recorded.Select(value => value.AveragePrivateWorkingSetBytes).Order().ToArray();
        var median = averages.Length % 2 == 1
            ? averages[averages.Length / 2]
            : (averages[averages.Length / 2 - 1] + averages[averages.Length / 2]) / 2;
        return new HealthSelfTrend(
            starts,
            values,
            (long)(recorded.Sum(value => (double)value.AveragePrivateWorkingSetBytes * value.CoverageSeconds) / coverage),
            median,
            recorded.Min(value => value.MinimumPrivateWorkingSetBytes),
            recorded.Max(value => value.PeakPrivateWorkingSetBytes),
            recorded[^1].AveragePrivateWorkingSetBytes,
            recorded.Sum(value => value.WindowOpenSeconds))
        {
            TrayAverage = TrayAverage(recorded)
        };
    }

    internal static long? TrayAverage(IReadOnlyList<HealthSelfHour> hours)
    {
        var tray = hours.Where(hour => hour.WindowOpenSeconds <= 0).ToArray();
        var coverage = tray.Sum(hour => hour.CoverageSeconds);
        return coverage <= 0
            ? null
            : (long)(tray.Sum(hour => (double)hour.AveragePrivateWorkingSetBytes * hour.CoverageSeconds) / coverage);
    }

    /// <summary>One app's hourly averages over the range, for its detail view; null where it was not recorded.</summary>
    public static (IReadOnlyList<DateTimeOffset> Hours, IReadOnlyList<double?> Private, IReadOnlyList<double?> WorkingSet) AppSeries(
        IReadOnlyList<HealthHour> allHours, DateTimeOffset localNow, int rangeHours, string key)
    {
        var since = HealthRecordingPolicy.HourStart(localNow).AddHours(-(rangeHours - 1));
        var starts = Enumerable.Range(0, rangeHours).Select(offset => since.AddHours(offset)).ToArray();
        var byStart = allHours.Where(hour => hour.Start >= since).ToDictionary(hour => hour.Start);
        HealthAppHour? App(DateTimeOffset start) => byStart.TryGetValue(start, out var hour)
            ? hour.Apps.FirstOrDefault(app => string.Equals(app.Key, key, StringComparison.OrdinalIgnoreCase))
            : null;
        return (starts,
            starts.Select(start => App(start) is { } app ? (double?)app.AveragePrivateBytes : null).ToArray(),
            starts.Select(start => App(start) is { } app ? (double?)app.AverageWorkingSetBytes : null).ToArray());
    }

    /// <summary>Calendar days shown for a range: whole days for multi-day ranges (7 rows for 7 days), every touched day for 24 hours.</summary>
    internal static IEnumerable<DateOnly> Days(DateTimeOffset since, DateTimeOffset localNow, int rangeHours)
    {
        var last = DateOnly.FromDateTime(localNow.Date);
        var first = rangeHours >= 48 ? last.AddDays(-(rangeHours / 24 - 1)) : DateOnly.FromDateTime(since.Date);
        for (var date = first; date <= last; date = date.AddDays(1))
            yield return date;
    }

    /// <summary>The clock hour whose observed time most often sat at 85% or more; null when it never did.</summary>
    internal static int? BusiestHourOfDay(IReadOnlyList<HealthHour> hours)
    {
        var byHour = hours
            .Where(hour => hour.System.SecondsAbove85 > 0)
            .GroupBy(hour => hour.Start.Hour)
            .Select(group => (Hour: group.Key, Seconds: group.Sum(hour => hour.System.SecondsAbove85)))
            .OrderByDescending(item => item.Seconds)
            .ToArray();
        return byHour.Length == 0 ? null : byHour[0].Hour;
    }

    /// <summary>A row for every day of the range, so unrecorded days still show as empty squares.</summary>
    private static IReadOnlyList<HealthHeatDay> Heat(IReadOnlyList<HealthHour> hours, DateTimeOffset since, DateTimeOffset localNow, int rangeHours)
    {
        var byDay = hours
            .GroupBy(hour => DateOnly.FromDateTime(hour.Start.Date))
            .ToDictionary(group => group.Key, group => group.ToArray());
        var today = DateOnly.FromDateTime(localNow.Date);
        return Days(since, localNow, rangeHours)
            .Select(date =>
            {
                var cells = new HealthHeatCell?[24];
                foreach (var hour in byDay.GetValueOrDefault(date) ?? Array.Empty<HealthHour>())
                {
                    if (hour.System.CoverageSeconds < MinimumHourCoverageSeconds) continue;
                    var top = hour.Apps.OrderByDescending(app => app.AveragePrivateBytes).FirstOrDefault();
                    cells[hour.Start.Hour] = new HealthHeatCell(
                        hour.System.AverageLoadPercent,
                        hour.System.PeakLoadPercent,
                        hour.System.AverageCommitPercent,
                        hour.System.PeakCommitPercent,
                        top?.Name,
                        top?.AveragePrivateBytes ?? 0)
                    {
                        TopAppKey = top?.Key
                    };
                }
                return new HealthHeatDay(date, cells, date == today ? localNow.Hour + 1 : 24);
            })
            .ToArray();
    }

    private static IReadOnlyList<HealthTopApp> TopApps(IReadOnlyList<HealthHour> hours)
    {
        var covered = hours.Sum(hour => hour.System.CoverageSeconds);
        if (covered <= 0) return Array.Empty<HealthTopApp>();
        return hours
            .SelectMany(hour => hour.Apps.Select(app => (hour.Start, App: app)))
            .GroupBy(item => item.App.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var items = group.OrderBy(item => item.Start).ToArray();
                // Averaged over the whole observed time: an app open for one hour does not outrank one that is always there.
                var privateSum = items.Sum(item => (double)item.App.AveragePrivateBytes * item.App.CoverageSeconds);
                var workingSetSum = items.Sum(item => (double)item.App.AverageWorkingSetBytes * item.App.CoverageSeconds);
                var appCoverage = items.Sum(item => item.App.CoverageSeconds);
                var foreground = items.Sum(item => item.App.ForegroundSeconds);
                return new HealthTopApp(
                    group.Key,
                    items[^1].App.Name,
                    (long)(privateSum / covered),
                    (long)(workingSetSum / covered),
                    items.Max(item => item.App.PeakPrivateBytes),
                    appCoverage <= 0 ? 0 : foreground / appCoverage,
                    items.Select(item => (double)item.App.AveragePrivateBytes).ToArray())
                {
                    AveragePrivateWorkingSetBytes = (long)(items.Sum(item => (double)item.App.AveragePrivateWorkingSetBytes * item.App.CoverageSeconds) / covered)
                };
            })
            // An app seen only briefly averages out near zero over the range; it is not a top consumer.
            .Where(app => app.AveragePrivateBytes >= TopAppMinimumBytes)
            .OrderByDescending(app => app.AveragePrivateBytes)
            .Take(TopAppCount)
            .ToArray();
    }

    private static IReadOnlyList<HealthAnomaly> Anomalies(
        IReadOnlyList<HealthHour> allHours,
        IReadOnlyList<HealthHour> rangeHours,
        DateTimeOffset localNow)
    {
        var anomalies = new List<HealthAnomaly>();
        var series = rangeHours
            .SelectMany(hour => hour.Apps
                .Where(app => app.CoverageSeconds >= MinimumHourCoverageSeconds)
                .Select(app => (hour.Start, App: app)))
            .GroupBy(item => item.App.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var group in series)
        {
            var items = group.OrderBy(item => item.Start).ToArray();
            if (GrowingMemory(items) is { } growing) anomalies.Add(growing);
            if (BusyInBackground(items) is { } busy) anomalies.Add(busy);
            if (GrowingHandles(items) is { } handles) anomalies.Add(handles);
        }
        anomalies.AddRange(LargerThanUsual(allHours, localNow));
        var latestAppHours = allHours
            .Where(hour => hour.Start <= localNow)
            .SelectMany(hour => hour.Apps.Select(app => (app.Key, hour.Start)))
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(item => item.Start), StringComparer.OrdinalIgnoreCase);
        return anomalies
            .Select(anomaly => anomaly with
            {
                IsOngoing = IsOngoing(anomaly, latestAppHours[anomaly.Key], localNow)
            })
            .OrderByDescending(anomaly => anomaly.IsOngoing)
            .ThenByDescending(anomaly => anomaly.IsOngoing ? DateTimeOffset.MinValue : anomaly.To)
            .ThenBy(anomaly => anomaly.Kind)
            .ThenByDescending(anomaly => anomaly.EndValue - anomaly.StartValue)
            .ToArray();
    }

    private static bool IsOngoing(HealthAnomaly anomaly, DateTimeOffset latestAppHour, DateTimeOffset localNow) =>
        anomaly.To == latestAppHour.AddHours(1) && localNow - anomaly.To <= TimeSpan.FromHours(2);

    /// <summary>Runs of the same known main process, newest first, retaining the existing gap rule.</summary>
    private static IEnumerable<(DateTimeOffset Start, HealthAppHour App)[]> MainRunsNewestFirst((DateTimeOffset Start, HealthAppHour App)[] items)
    {
        var end = items.Length;
        while (end > 0)
        {
            var first = end - 1;
            var main = items[first].App.MainStartFileTimeUtc;
            while (first > 0 &&
                   items[first - 1].App.MainStartFileTimeUtc == main &&
                   items[first].Start - items[first - 1].Start <= TimeSpan.FromHours(2))
            {
                first--;
            }
            if (main != 0) yield return items[first..end];
            end = first;
        }
    }

    internal static HealthAnomaly? GrowingMemory((DateTimeOffset Start, HealthAppHour App)[] items) =>
        MainRunsNewestFirst(items).Select(GrowingMemoryInRun).FirstOrDefault(anomaly => anomaly is not null);

    private static HealthAnomaly? GrowingMemoryInRun((DateTimeOffset Start, HealthAppHour App)[] run)
    {
        if (run.Length < GrowthMinimumHours) return null;
        var start = run[0].App.MainPrivateFirstBytes;
        var end = run[^1].App.MainPrivateLastBytes;
        if (start <= 0 || end <= start) return null;
        var growth = end - start;
        if (growth < Math.Max(GrowthMinimumBytes, (long)(start * GrowthMinimumRatio))) return null;
        var recent = run[^GrowthMinimumHours..];
        var rising = recent.Count(item => item.App.MainPrivateLastBytes > item.App.MainPrivateFirstBytes);
        if (rising < GrowthMinimumHours - 1) return null;
        // Opening tabs or documents while using an app also grows it; only growth that happens
        // while it sits in the background is reported.
        var backgroundGrowth = run
            .Where(item => item.App.BackgroundSeconds >= item.App.ForegroundSeconds)
            .Sum(item => Math.Max(0, item.App.MainPrivateLastBytes - item.App.MainPrivateFirstBytes));
        var totalGrowth = run.Sum(item => Math.Max(0, item.App.MainPrivateLastBytes - item.App.MainPrivateFirstBytes));
        if (totalGrowth <= 0 || backgroundGrowth < totalGrowth * 0.5) return null;
        var hours = (run[^1].Start - run[0].Start).TotalHours + 1;
        return new HealthAnomaly(
            HealthAnomalyKind.GrowingMemory,
            run[^1].App.Key,
            run[^1].App.Name,
            run[0].Start,
            run[^1].Start.AddHours(1),
            start,
            end,
            hours,
            growth / hours,
            run.Select(item => (double)item.App.MainPrivateLastBytes).ToArray());
    }

    internal static HealthAnomaly? BusyInBackground((DateTimeOffset Start, HealthAppHour App)[] items)
    {
        static bool Busy(HealthAppHour app) =>
            app.BackgroundSeconds >= MinimumHourCoverageSeconds &&
            (app.BackgroundCpuPercent >= BusyCpuPercent || app.BackgroundIoBytesPerSecond >= BusyIoBytesPerSecond);
        var best = (From: -1, Length: 0);
        var current = (From: -1, Length: 0);
        for (var index = 0; index < items.Length; index++)
        {
            var consecutive = index > 0 && items[index].Start - items[index - 1].Start == TimeSpan.FromHours(1);
            if (!Busy(items[index].App))
            {
                current = (-1, 0);
                continue;
            }
            current = current.Length > 0 && consecutive ? (current.From, current.Length + 1) : (index, 1);
            if (current.Length >= BusyMinimumHours) best = current;
        }
        if (best.Length < BusyMinimumHours) return null;
        var streak = items[best.From..(best.From + best.Length)];
        var cpu = streak.Average(item => item.App.BackgroundCpuPercent);
        var io = streak.Average(item => item.App.BackgroundIoBytesPerSecond);
        return new HealthAnomaly(
            HealthAnomalyKind.BusyInBackground,
            streak[^1].App.Key,
            streak[^1].App.Name,
            streak[0].Start,
            streak[^1].Start.AddHours(1),
            (long)Math.Round(io),
            (long)Math.Round(io),
            best.Length,
            cpu,
            items.Select(item => item.App.BackgroundCpuPercent).ToArray());
    }

    internal static HealthAnomaly? GrowingHandles((DateTimeOffset Start, HealthAppHour App)[] items) =>
        MainRunsNewestFirst(items).Select(GrowingHandlesInRun).FirstOrDefault(anomaly => anomaly is not null);

    private static HealthAnomaly? GrowingHandlesInRun((DateTimeOffset Start, HealthAppHour App)[] run)
    {
        if (run.Length < HandleMinimumHours) return null;
        var window = run[^HandleMinimumHours..];
        var start = window[0].App.MainHandlesFirst;
        var end = window[^1].App.MainHandlesLast;
        if (start <= 0 || end < HandleMinimum || end < start * (1 + HandleGrowthRatio)) return null;
        // A real leak never gives much back; an app that frees a large share is just busy.
        if (window.Any(item => item.App.MainHandlesMin < item.App.MainHandlesFirst * 0.9)) return null;
        return new HealthAnomaly(
            HealthAnomalyKind.GrowingHandles,
            window[^1].App.Key,
            window[^1].App.Name,
            window[0].Start,
            window[^1].Start.AddHours(1),
            start,
            end,
            window.Length,
            (end - start) / (double)window.Length,
            run.Select(item => (double)item.App.MainHandlesLast).ToArray());
    }

    /// <summary>The latest hour against the app's own median hour on earlier days.</summary>
    internal static IEnumerable<HealthAnomaly> LargerThanUsual(IReadOnlyList<HealthHour> allHours, DateTimeOffset localNow)
    {
        var latestAllowed = HealthRecordingPolicy.HourStart(localNow).AddHours(-1);
        var today = DateOnly.FromDateTime(localNow.Date);
        var byApp = allHours
            .SelectMany(hour => hour.Apps
                .Where(app => app.CoverageSeconds >= MinimumHourCoverageSeconds / 2)
                .Select(app => (hour.Start, App: app)))
            .GroupBy(item => item.App.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var group in byApp)
        {
            var items = group.OrderBy(item => item.Start).ToArray();
            var latest = items[^1];
            if (latest.Start < latestAllowed) continue;
            var earlier = items.Where(item => DateOnly.FromDateTime(item.Start.Date) < today).ToArray();
            if (earlier.Select(item => DateOnly.FromDateTime(item.Start.Date)).Distinct().Count() < UsualMinimumDays) continue;
            var values = earlier.Select(item => item.App.AveragePrivateBytes).OrderBy(value => value).ToArray();
            var median = values[values.Length / 2];
            var current = latest.App.AveragePrivateBytes;
            if (median <= 0 || current < median * UsualRatio || current - median < UsualMinimumExtraBytes) continue;
            yield return new HealthAnomaly(
                HealthAnomalyKind.LargerThanUsual,
                latest.App.Key,
                latest.App.Name,
                latest.Start,
                latest.Start.AddHours(1),
                median,
                current,
                1,
                current / (double)median,
                items.TakeLast(48).Select(item => (double)item.App.AveragePrivateBytes).ToArray());
        }
    }

    /// <summary>
    /// "Consider more memory or a larger page file": only when memory is often tight, commit nears
    /// its limit, and trimming keeps little — the case MuseRAM cannot fix.
    /// </summary>
    public static bool SuggestsMoreMemory(HealthReport report, double retainedRatio) =>
        report.CoveredHours >= 24 &&
        report.MinutesAbove85PerDay >= 60 &&
        report.PeakCommitPercent >= 85 &&
        retainedRatio < 0.5;
}
