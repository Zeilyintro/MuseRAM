using MuseRAM.Core;
namespace MuseRAM.Core.Tests;
public sealed class OriginalBackgroundMemoryCapController
{
    private readonly IWorkingSetLimiter _limiter;
    private readonly MemoryCapSettings _settings;
    private readonly Dictionary<string, CappedState> _capped = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _excessSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _incompatibleUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, FaultSample> _faults = new();

    public OriginalBackgroundMemoryCapController(IWorkingSetLimiter limiter, MemoryCapSettings? settings = null)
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
        var actions = new List<MemoryCapAction>();
        if (!enabled)
        {
            actions.AddRange(LiftAll(MemoryCapLiftReason.Disabled));
            _excessSince.Clear();
            _faults.Clear();
            return actions;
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

    private Dictionary<int, double> UpdateFaultRates(IReadOnlyList<ProcessSnapshot> processes, DateTimeOffset now)
    {
        var rates = new Dictionary<int, double>();
        var seen = new HashSet<int>();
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

