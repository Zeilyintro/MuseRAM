namespace MuseRAM.Core;

public enum SustainedReleaseEndReason { NextTrim, Horizon, ProcessesExited, Stopped }

public sealed record SustainedReleaseOutcome(
    string FamilyKey,
    OptimizationRunContext? RunContext,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    SustainedReleaseEndReason EndReason,
    long ReleasedBytes,
    long WorkingSetAfterTrimBytes,
    long? WorkingSetAt120SecondsBytes,
    long EndWorkingSetBytes,
    long MaxWorkingSetBytes,
    long SustainedReleasedBytes,
    long RegrowthBeforeForegroundBytes,
    double? FirstForegroundReturnSeconds,
    int ForegroundSampleCount,
    int SampleCount,
    double? SecondsSinceLastForegroundAtTrim,
    bool HadVisibleWindowAtTrim,
    int ForegroundEntriesLast2HoursAtTrim);

public sealed record SustainedReleaseProcessIdentity(int ProcessId, long? StartTimeFileTimeUtc);

public sealed record SustainedReleasePendingState(
    string FamilyKey,
    OptimizationRunContext? RunContext,
    IReadOnlyList<SustainedReleaseProcessIdentity> Processes,
    DateTimeOffset StartedAt,
    long FamilyBytesBeforeTrim,
    long ReleasedBytes,
    long WorkingSetAfterTrimBytes,
    long LastWorkingSetBytes,
    long MaxWorkingSetBytes,
    double? SecondsSinceLastForegroundAtTrim,
    bool HadVisibleWindowAtTrim,
    int ForegroundEntriesLast2HoursAtTrim);

public sealed class SustainedReleaseTracker
{
    public static readonly TimeSpan Horizon = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RhythmWindow = TimeSpan.FromHours(2);

    private readonly Dictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ForegroundRhythm> _rhythms = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SustainedReleaseOutcome> _completed = new();

    public void Begin(
        ProcessFamilySnapshot family,
        IReadOnlyCollection<int> trimmedProcessIds,
        long workingSetAfterTrimBytes,
        long releasedBytes,
        OptimizationRunContext? runContext,
        DateTimeOffset now,
        long? workingSetBeforeTrimBytesForPrevious = null)
    {
        if (_pending.TryGetValue(family.Key, out var previous))
            Complete(previous, now, SustainedReleaseEndReason.NextTrim, workingSetBeforeTrimBytesForPrevious);
        if (releasedBytes <= 0 || trimmedProcessIds.Count == 0) return;

        var entries = 0;
        if (_rhythms.TryGetValue(family.Key, out var rhythm))
        {
            Prune(rhythm, now);
            entries = rhythm.Entries.Count;
        }
        _pending[family.Key] = new Pending
        {
            FamilyKey = family.Key,
            RunContext = runContext,
            ProcessStartTimes = trimmedProcessIds.Distinct().ToDictionary(id => id,
                id => family.Processes.FirstOrDefault(process => process.ProcessId == id)?.StartTimeFileTimeUtc),
            StartedAt = now,
            FamilyBytesBeforeTrim = family.WorkingSetBytes,
            ReleasedBytes = releasedBytes,
            AfterTrim = Math.Max(0, workingSetAfterTrimBytes),
            Last = Math.Max(0, workingSetAfterTrimBytes),
            Maximum = Math.Max(0, workingSetAfterTrimBytes),
            SecondsSinceLastForeground = family.LastForegroundAt is { } lastForeground
                ? Math.Max(0, (now - lastForeground).TotalSeconds) : null,
            HadVisibleWindow = family.Processes.Any(process => process.HasVisibleWindow),
            ForegroundEntries = entries
        };
    }

    public void Observe(IReadOnlyList<ProcessFamilySnapshot> families, DateTimeOffset now)
    {
        var foregroundKeys = families.Where(family => family.HasForegroundProcess)
            .Select(family => family.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in foregroundKeys)
        {
            if (!_rhythms.TryGetValue(key, out var rhythm))
                _rhythms[key] = rhythm = new ForegroundRhythm();
            if (!rhythm.WasForeground) rhythm.Entries.Enqueue(now);
        }
        foreach (var pair in _rhythms.ToArray())
        {
            pair.Value.WasForeground = foregroundKeys.Contains(pair.Key);
            Prune(pair.Value, now);
            if (pair.Value.Entries.Count == 0 && !pair.Value.WasForeground)
                _rhythms.Remove(pair.Key);
        }

        if (_pending.Count == 0) return;
        var processes = families.SelectMany(family => family.Processes)
            .ToLookup(process => process.ProcessId);
        var familyBytes = families.GroupBy(family => family.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(family => family.WorkingSetBytes), StringComparer.OrdinalIgnoreCase);
        foreach (var pending in _pending.Values.ToArray())
        {
            pending.CurrentFamilyBytes = familyBytes.TryGetValue(pending.FamilyKey, out var bytes) ? bytes : 0;
            var remaining = pending.ProcessStartTimes.SelectMany(identity => processes[identity.Key]
                .Where(process => !identity.Value.HasValue ||
                    process.StartTimeFileTimeUtc == identity.Value)).ToArray();
            if (remaining.Length == 0)
            {
                Complete(pending, now, SustainedReleaseEndReason.ProcessesExited);
                continue;
            }
            var elapsed = now - pending.StartedAt;
            if (foregroundKeys.Contains(pending.FamilyKey))
            {
                if (pending.FirstForegroundReturnSeconds is null)
                {
                    pending.FirstForegroundReturnSeconds = elapsed.TotalSeconds;
                    // The current sample may already include growth caused by foreground use.
                    pending.RegrowthBeforeForeground = Math.Max(0, pending.Last - pending.AfterTrim);
                }
                pending.ForegroundSampleCount++;
            }
            pending.Last = remaining.Sum(process => Math.Max(0, process.WorkingSetBytes));
            pending.Maximum = Math.Max(pending.Maximum, pending.Last);
            pending.SampleCount++;
            if (elapsed >= TimeSpan.FromSeconds(120))
                pending.At120Seconds ??= pending.Last;
            if (elapsed >= Horizon) Complete(pending, now, SustainedReleaseEndReason.Horizon);
        }
    }

    public IReadOnlyList<string> TrackingFamilyKeys() => _pending.Keys.ToArray();

    /// <summary>
    /// While a trim is tracked: whether the family now holds more than it did right before that trim, i.e. it gained
    /// new memory rather than only regrowing what was trimmed. Null when the family is not being tracked.
    /// </summary>
    public bool? HasGrownPastSizeBeforeTrim(string familyKey) =>
        _pending.TryGetValue(familyKey, out var pending)
            ? pending.CurrentFamilyBytes is { } current && current > pending.FamilyBytesBeforeTrim
            : null;

    public double? CurrentRetentionRatio(string familyKey)
    {
        if (!_pending.TryGetValue(familyKey, out var pending)) return null;
        // Last is updated only from samples matching the identities captured at Begin.
        var regrowth = Math.Max(0, pending.Last - pending.AfterTrim);
        return (double)Math.Clamp(pending.ReleasedBytes - regrowth, 0, pending.ReleasedBytes) /
            pending.ReleasedBytes;
    }

    /// <summary>Trims still being tracked, so a restarted engine keeps the regrow-before-retrim hold.</summary>
    public IReadOnlyList<SustainedReleasePendingState> ExportPending() =>
        _pending.Values.Select(pending => new SustainedReleasePendingState(
            pending.FamilyKey, pending.RunContext,
            pending.ProcessStartTimes.Select(pair => new SustainedReleaseProcessIdentity(pair.Key, pair.Value)).ToArray(),
            pending.StartedAt, pending.FamilyBytesBeforeTrim, pending.ReleasedBytes, pending.AfterTrim, pending.Last,
            pending.Maximum, pending.SecondsSinceLastForeground, pending.HadVisibleWindow, pending.ForegroundEntries)).ToArray();

    /// <summary>
    /// Resumes trims saved by <see cref="ExportPending"/>. Ones already past the horizon are dropped: their end
    /// size was never seen. Resumed trims count as not grown past their pre-trim size until the next sample.
    /// </summary>
    public void RestorePending(IEnumerable<SustainedReleasePendingState> states, DateTimeOffset now)
    {
        foreach (var state in states)
        {
            if (string.IsNullOrWhiteSpace(state.FamilyKey) || state.ReleasedBytes <= 0 || state.Processes.Count == 0 ||
                state.StartedAt > now || now - state.StartedAt >= Horizon || _pending.ContainsKey(state.FamilyKey)) continue;
            var processes = new Dictionary<int, long?>();
            foreach (var process in state.Processes) processes.TryAdd(process.ProcessId, process.StartTimeFileTimeUtc);
            _pending[state.FamilyKey] = new Pending
            {
                FamilyKey = state.FamilyKey,
                RunContext = state.RunContext,
                ProcessStartTimes = processes,
                StartedAt = state.StartedAt,
                FamilyBytesBeforeTrim = state.FamilyBytesBeforeTrim,
                ReleasedBytes = state.ReleasedBytes,
                AfterTrim = Math.Max(0, state.WorkingSetAfterTrimBytes),
                Last = Math.Max(0, state.LastWorkingSetBytes),
                Maximum = Math.Max(Math.Max(0, state.MaxWorkingSetBytes), Math.Max(0, state.LastWorkingSetBytes)),
                SecondsSinceLastForeground = state.SecondsSinceLastForegroundAtTrim,
                HadVisibleWindow = state.HadVisibleWindowAtTrim,
                ForegroundEntries = state.ForegroundEntriesLast2HoursAtTrim
            };
        }
    }

    public void Stop(DateTimeOffset now)
    {
        foreach (var pending in _pending.Values.ToArray())
            Complete(pending, now, SustainedReleaseEndReason.Stopped);
        _rhythms.Clear();
    }

    public IReadOnlyList<SustainedReleaseOutcome> DrainCompleted()
    {
        var completed = _completed.ToArray();
        _completed.Clear();
        return completed;
    }

    private static void Prune(ForegroundRhythm rhythm, DateTimeOffset now)
    {
        while (rhythm.Entries.Count > 0 &&
               (rhythm.Entries.Peek() <= now - RhythmWindow || rhythm.Entries.Count > 64))
            rhythm.Entries.Dequeue();
    }

    private void Complete(Pending pending, DateTimeOffset now, SustainedReleaseEndReason reason, long? end = null)
    {
        var endWorkingSet = Math.Max(0, end ?? pending.Last);
        var regrowth = Math.Max(0, endWorkingSet - pending.AfterTrim);
        _completed.Add(new SustainedReleaseOutcome(
            pending.FamilyKey, pending.RunContext, pending.StartedAt, now, reason,
            pending.ReleasedBytes, pending.AfterTrim, pending.At120Seconds, endWorkingSet,
            Math.Max(pending.Maximum, endWorkingSet),
            Math.Clamp(pending.ReleasedBytes - regrowth, 0, pending.ReleasedBytes),
            pending.RegrowthBeforeForeground ?? regrowth, pending.FirstForegroundReturnSeconds,
            pending.ForegroundSampleCount, pending.SampleCount, pending.SecondsSinceLastForeground,
            pending.HadVisibleWindow, pending.ForegroundEntries));
        _pending.Remove(pending.FamilyKey);
    }

    private sealed class ForegroundRhythm
    {
        public bool WasForeground;
        public Queue<DateTimeOffset> Entries { get; } = new();
    }

    private sealed class Pending
    {
        public required string FamilyKey;
        public OptimizationRunContext? RunContext;
        public required Dictionary<int, long?> ProcessStartTimes;
        public DateTimeOffset StartedAt;
        public long FamilyBytesBeforeTrim;
        public long? CurrentFamilyBytes;
        public long ReleasedBytes;
        public long AfterTrim;
        public long Last;
        public long Maximum;
        public long? At120Seconds;
        public long? RegrowthBeforeForeground;
        public double? FirstForegroundReturnSeconds;
        public int ForegroundSampleCount;
        public int SampleCount;
        public double? SecondsSinceLastForeground;
        public bool HadVisibleWindow;
        public int ForegroundEntries;
    }
}
