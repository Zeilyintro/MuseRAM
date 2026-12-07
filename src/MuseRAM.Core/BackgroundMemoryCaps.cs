using System.Runtime.InteropServices;

namespace MuseRAM.Core;

// Background memory cap (experimental, off by default; design agreed 2026-11-19).
//
// A program that keeps holding more than it needs in the background gets a hard working-set
// maximum at "anchor + max(24 MB, 50%)" instead of being trimmed again and again. Pages above
// the cap are pushed out by Windows while the program keeps what it actually uses.
//
// Proof of concept (MuseRAM-DevTools/poc/HardCapPoc, TECHNICAL-NOTES): a cap above the real need
// costs nothing in steady state; a cap below it thrashes (~95x slower); lifting by writing the small
// default limits back is itself a full trim, so lifting always sets a soft maximum above the
// current working set instead; applying a cap that pushes out hundreds of MB at once stutters once,
// so large reductions are made in steps.

public sealed record MemoryCapSettings
{
    public static MemoryCapSettings Default { get; } = new();

    /// <summary>
    /// Headroom above the anchor: the larger of these two. Proportional since 2026-11-22: the first
    /// version used "anchor upper limit + max(64 MB, 25%)", i.e. anchor + 160 MB for small programs,
    /// and never capped anything on the user's machine (single-process programs stay far below that).
    /// </summary>
    public long MinimumHeadroomBytes { get; init; } = 24L * 1024 * 1024;
    public double RelativeHeadroom { get; init; } = 0.5d;
    /// <summary>Reductions larger than this are made in halving steps.</summary>
    public long StepThresholdBytes { get; init; } = 200L * 1024 * 1024;
    /// <summary>How long a background program must stay above its target before it is capped.</summary>
    public TimeSpan SustainedExcess { get; init; } = TimeSpan.FromMinutes(3);
    /// <summary>Fault-storm guard: faults/s above max(multiplier x own baseline, minimum) ...</summary>
    public double FaultGuardMultiplier { get; init; } = 10d;
    public double FaultGuardMinimumPerSecond { get; init; } = 20_000d;
    /// <summary>
    /// ... for this many consecutive samples lifts the cap. While anything is capped the app samples
    /// every 3 s, so a wrongly low cap thrashes for about 6 s at most (end-to-end check: 3 samples
    /// at 1 s each, 32 ms per pass over the hot set, back to normal within 1 s after the lift).
    /// </summary>
    public int FaultGuardSamples { get; init; } = 2;
    /// <summary>
    /// Milder, longer guard for caps that are slightly too tight: faults/s above
    /// max(multiplier x own baseline, minimum) for this many consecutive samples (about 30 s at 3 s).
    /// A proportional cap sits much closer to the anchor, and an anchor learned right after a trim
    /// can be below what the program touches while idle.
    /// </summary>
    public double SustainedFaultMultiplier { get; init; } = 5d;
    public double SustainedFaultMinimumPerSecond { get; init; } = 2_000d;
    public int SustainedFaultSamples { get; init; } = 10;
    /// <summary>After a fault storm the component is not capped again for this long.</summary>
    public TimeSpan IncompatibleFor { get; init; } = TimeSpan.FromHours(6);
    /// <summary>Soft maximum set when lifting: current working set plus this (never the small defaults).</summary>
    public long LiftHeadroomBytes { get; init; } = 64L * 1024 * 1024;
    public double ActiveCpuThresholdPercent { get; init; } = 8d;
    public double ActiveIoThresholdBytesPerSecond { get; init; } = 4d * 1024 * 1024;
}

/// <summary>
/// A component the app considers eligible right now: one process, a formal anchor that maps to
/// exactly this component, not protected, in the background. The controller decides the rest.
/// </summary>
public sealed record MemoryCapCandidate(
    string ComponentKey,
    string DisplayName,
    ProcessSnapshot Process,
    long AnchorBytes);

public enum MemoryCapLiftReason
{
    Foreground,
    VisibleWindow,
    Activity,
    FaultStorm,
    SustainedFaults,
    NoLongerEligible,
    Disabled,
    ProcessGone,
    Exit
}

public enum MemoryCapActionKind
{
    Applied,
    Lowered,
    Lifted,
    Failed
}

public sealed record MemoryCapAction(
    MemoryCapActionKind Kind,
    string ComponentKey,
    string DisplayName,
    int ProcessId,
    long CapBytes,
    long WorkingSetBytes,
    MemoryCapLiftReason? Reason = null);

public sealed record CappedProcess(
    string ComponentKey,
    string DisplayName,
    int ProcessId,
    long StartTimeFileTimeUtc,
    long CapBytes,
    long TargetBytes,
    DateTimeOffset AppliedAt);

public interface IWorkingSetLimiter
{
    /// <summary>Hard maximum; false if the process is gone, was replaced or access is denied.</summary>
    bool TryApply(int processId, long startTimeFileTimeUtc, long maximumBytes);

    /// <summary>Remove the hard maximum without trimming (soft maximum above the current working set).</summary>
    bool TryLift(int processId, long startTimeFileTimeUtc, long headroomBytes);
}

public static class MemoryCapPolicy
{
    public static long TargetBytes(long anchorBytes, MemoryCapSettings settings)
    {
        var anchor = Math.Max(0, anchorBytes);
        var headroom = Math.Max(settings.MinimumHeadroomBytes, (long)Math.Round(anchor * settings.RelativeHeadroom));
        return anchor > long.MaxValue - headroom ? long.MaxValue : anchor + headroom;
    }

    /// <summary>Next cap on the way from <paramref name="from"/> down to <paramref name="target"/>.</summary>
    public static long NextStep(long from, long target, MemoryCapSettings settings)
    {
        if (from <= target) return target;
        var gap = from - target;
        return gap > settings.StepThresholdBytes ? from - gap / 2 : target;
    }

    public static bool IsActive(ProcessSnapshot process, MemoryCapSettings settings) =>
        !process.HasReliableActivitySample ||
        process.CpuPercent >= settings.ActiveCpuThresholdPercent ||
        process.IoBytesPerSecond >= settings.ActiveIoThresholdBytesPerSecond;
}

public sealed class BackgroundMemoryCapController
{
    private readonly IWorkingSetLimiter _limiter;
    private readonly MemoryCapSettings _settings;
    private readonly Dictionary<string, CappedState> _capped = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _excessSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _incompatibleUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, FaultSample> _faults = new();

    public BackgroundMemoryCapController(IWorkingSetLimiter limiter, MemoryCapSettings? settings = null)
    {
        _limiter = limiter;
        _settings = settings ?? MemoryCapSettings.Default;
    }

    public IReadOnlySet<string> CappedComponentKeys =>
        _capped.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<CappedProcess> CappedProcesses => _capped.Values
        .Select(state => state.Info)
        .ToArray();

    public bool IsCapped(int processId) => _capped.Values.Any(state => state.Info.ProcessId == processId);

    /// <summary>One sampling round. <paramref name="processes"/> is the full process list.</summary>
    public IReadOnlyList<MemoryCapAction> Update(
        IReadOnlyList<ProcessSnapshot> processes,
        IReadOnlyList<MemoryCapCandidate> eligible,
        bool enabled,
        DateTimeOffset now)
    {
        if (!enabled && _capped.Count == 0)
        {
            _excessSince.Clear();
            _faults.Clear();
            return Array.Empty<MemoryCapAction>();
        }
        var actions = new List<MemoryCapAction>();
        if (!enabled)
        {
            actions.AddRange(LiftAll(MemoryCapLiftReason.Disabled));
            _excessSince.Clear();
            _faults.Clear();
            return actions;
        }

        if (_capped.Count == 0 && eligible.Count == 0)
        {
            UpdateFaultRates(processes, now);
            _excessSince.Clear();
            return Array.Empty<MemoryCapAction>();
        }
        var byId = new Dictionary<int, ProcessSnapshot>();
        foreach (var process in processes) byId[process.ProcessId] = process;
        var eligibleByKey = eligible
            .GroupBy(candidate => candidate.ComponentKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var faultRates = UpdateFaultRates(processes, now);

        foreach (var (key, state) in _capped.ToArray())
        {
            var info = state.Info;
            if (!byId.TryGetValue(info.ProcessId, out var process) ||
                process.StartTimeFileTimeUtc != info.StartTimeFileTimeUtc)
            {
                _capped.Remove(key);
                actions.Add(new(MemoryCapActionKind.Lifted, key, info.DisplayName, info.ProcessId, info.CapBytes, 0,
                    MemoryCapLiftReason.ProcessGone));
                continue;
            }

            MemoryCapLiftReason? lift = process.IsForeground ? MemoryCapLiftReason.Foreground
                : process.HasVisibleWindow ? MemoryCapLiftReason.VisibleWindow
                : MemoryCapPolicy.IsActive(process, _settings) ? MemoryCapLiftReason.Activity
                : !eligibleByKey.ContainsKey(key) ? MemoryCapLiftReason.NoLongerEligible
                : null;
            if (lift is null && faultRates.TryGetValue(info.ProcessId, out var rate))
            {
                var guard = Math.Max(state.FaultBaselinePerSecond * _settings.FaultGuardMultiplier,
                    _settings.FaultGuardMinimumPerSecond);
                state.FaultStormSamples = rate > guard ? state.FaultStormSamples + 1 : 0;
                var sustainedGuard = Math.Max(state.FaultBaselinePerSecond * _settings.SustainedFaultMultiplier,
                    _settings.SustainedFaultMinimumPerSecond);
                state.SustainedFaultSamples = rate > sustainedGuard ? state.SustainedFaultSamples + 1 : 0;
                lift = state.FaultStormSamples >= _settings.FaultGuardSamples ? MemoryCapLiftReason.FaultStorm
                    : state.SustainedFaultSamples >= _settings.SustainedFaultSamples ? MemoryCapLiftReason.SustainedFaults
                    : null;
                if (lift is not null) _incompatibleUntil[key] = now + _settings.IncompatibleFor;
            }
            if (lift is { } reason)
            {
                actions.Add(Lift(key, state, reason, process.WorkingSetBytes));
                continue;
            }

            // Still capped: keep stepping down towards the target.
            if (info.CapBytes > info.TargetBytes)
            {
                var next = MemoryCapPolicy.NextStep(info.CapBytes, info.TargetBytes, _settings);
                if (_limiter.TryApply(info.ProcessId, info.StartTimeFileTimeUtc, next))
                {
                    state.Info = info with { CapBytes = next };
                    actions.Add(new(MemoryCapActionKind.Lowered, key, info.DisplayName, info.ProcessId, next,
                        process.WorkingSetBytes));
                }
            }
        }

        foreach (var candidate in eligible)
        {
            var key = candidate.ComponentKey;
            var process = candidate.Process;
            if (_capped.ContainsKey(key)) continue;
            if (_incompatibleUntil.TryGetValue(key, out var until))
            {
                if (until > now) continue;
                _incompatibleUntil.Remove(key);
            }
            var target = MemoryCapPolicy.TargetBytes(candidate.AnchorBytes, _settings);
            var quietBackground = !process.IsForeground && !process.HasVisibleWindow &&
                                  !MemoryCapPolicy.IsActive(process, _settings) &&
                                  process.StartTimeFileTimeUtc.HasValue;
            if (!quietBackground || process.WorkingSetBytes <= target)
            {
                _excessSince.Remove(key);
                continue;
            }
            if (!_excessSince.TryGetValue(key, out var since))
            {
                _excessSince[key] = now;
                continue;
            }
            if (now - since < _settings.SustainedExcess) continue;

            var first = MemoryCapPolicy.NextStep(process.WorkingSetBytes, target, _settings);
            if (!_limiter.TryApply(process.ProcessId, process.StartTimeFileTimeUtc!.Value, first))
            {
                _excessSince.Remove(key);
                actions.Add(new(MemoryCapActionKind.Failed, key, candidate.DisplayName, process.ProcessId, first,
                    process.WorkingSetBytes));
                continue;
            }
            _excessSince.Remove(key);
            _capped[key] = new CappedState(new CappedProcess(
                key,
                candidate.DisplayName,
                process.ProcessId,
                process.StartTimeFileTimeUtc.Value,
                first,
                target,
                now))
            {
                FaultBaselinePerSecond = faultRates.GetValueOrDefault(process.ProcessId)
            };
            actions.Add(new(MemoryCapActionKind.Applied, key, candidate.DisplayName, process.ProcessId, first,
                process.WorkingSetBytes));
        }

        foreach (var key in _excessSince.Keys.Where(key => !eligibleByKey.ContainsKey(key)).ToArray())
            _excessSince.Remove(key);
        return actions;
    }

    /// <summary>Immediate lift for a process, e.g. on a foreground switch between sampling rounds.</summary>
    public MemoryCapAction? LiftProcess(int processId, MemoryCapLiftReason reason)
    {
        var pair = _capped.FirstOrDefault(item => item.Value.Info.ProcessId == processId);
        return pair.Value is null ? null : Lift(pair.Key, pair.Value, reason, 0);
    }

    public IReadOnlyList<MemoryCapAction> LiftAll(MemoryCapLiftReason reason) =>
        _capped.ToArray().Select(pair => Lift(pair.Key, pair.Value, reason, 0)).ToArray();

    private MemoryCapAction Lift(string key, CappedState state, MemoryCapLiftReason reason, long workingSet)
    {
        var info = state.Info;
        _capped.Remove(key);
        var lifted = _limiter.TryLift(info.ProcessId, info.StartTimeFileTimeUtc, _settings.LiftHeadroomBytes);
        return new(lifted ? MemoryCapActionKind.Lifted : MemoryCapActionKind.Failed, key, info.DisplayName,
            info.ProcessId, info.CapBytes, workingSet, reason);
    }

    private readonly Dictionary<int, double> _faultRates = new();
    private readonly HashSet<int> _seenFaultProcesses = new();

    private Dictionary<int, double> UpdateFaultRates(IReadOnlyList<ProcessSnapshot> processes, DateTimeOffset now)
    {
        var rates = _faultRates;
        var seen = _seenFaultProcesses;
        rates.Clear();
        seen.Clear();
        foreach (var process in processes)
        {
            seen.Add(process.ProcessId);
            if (_faults.TryGetValue(process.ProcessId, out var previous) &&
                previous.StartTime == process.StartTimeFileTimeUtc &&
                now > previous.At &&
                process.PageFaultCount >= previous.Count)
            {
                rates[process.ProcessId] = (process.PageFaultCount - previous.Count) / (now - previous.At).TotalSeconds;
            }
            _faults[process.ProcessId] = new FaultSample(process.PageFaultCount, now, process.StartTimeFileTimeUtc);
        }
        foreach (var id in _faults.Keys.Where(id => !seen.Contains(id)).ToArray()) _faults.Remove(id);
        return rates;
    }

    private sealed class CappedState(CappedProcess info)
    {
        public CappedProcess Info { get; set; } = info;
        public double FaultBaselinePerSecond { get; init; }
        public int FaultStormSamples { get; set; }
        public int SustainedFaultSamples { get; set; }
    }

    private readonly record struct FaultSample(uint Count, DateTimeOffset At, long? StartTime);
}

/// <summary>Windows implementation: hard maximum via SetProcessWorkingSetSizeEx, identity checked by creation time.</summary>
public sealed class WindowsWorkingSetLimiter : IWorkingSetLimiter
{
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint HardMaxEnable = 0x4, HardMaxDisable = 0x8, HardMinDisable = 0x2;

    public bool TryApply(int processId, long startTimeFileTimeUtc, long maximumBytes) =>
        WithProcess(processId, startTimeFileTimeUtc, handle =>
            GetProcessWorkingSetSizeEx(handle, out var minimum, out _, out _) &&
            SetProcessWorkingSetSizeEx(handle, minimum, (nint)Math.Max(maximumBytes, 16L * 1024 * 1024),
                HardMaxEnable | HardMinDisable));

    public bool TryLift(int processId, long startTimeFileTimeUtc, long headroomBytes) =>
        WithProcess(processId, startTimeFileTimeUtc, handle =>
        {
            if (!GetProcessWorkingSetSizeEx(handle, out var minimum, out _, out _)) return false;
            var counters = new MemoryCounters { Size = (uint)Marshal.SizeOf<MemoryCounters>() };
            var workingSet = GetProcessMemoryInfo(handle, ref counters, counters.Size)
                ? (long)counters.WorkingSetSize
                : 0;
            // Never write the small defaults back: that trims the whole working set.
            return SetProcessWorkingSetSizeEx(handle, minimum, (nint)(workingSet + Math.Max(0, headroomBytes)),
                HardMaxDisable | HardMinDisable);
        });

    private static bool WithProcess(int processId, long startTimeFileTimeUtc, Func<IntPtr, bool> action)
    {
        var handle = OpenProcess(ProcessSetQuota | ProcessQueryInformation | ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessTimes(handle, out var created, out _, out _, out _) || created != startTimeFileTimeUtc)
                return false; // PID reused by another process
            return action(handle);
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        internal uint Size;
        internal uint PageFaultCount;
        internal UIntPtr PeakWorkingSetSize;
        internal UIntPtr WorkingSetSize;
        internal UIntPtr QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessWorkingSetSizeEx(IntPtr process, out nint minimum, out nint maximum, out uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr process, nint minimum, nint maximum, uint flags);
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref MemoryCounters counters, uint size);
}
