namespace MuseRAM.Core;

public sealed class ReleasePacingPolicy
{
    public const double PoorRetentionRatio = 0.5;
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromHours(4);
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromHours(24);
    public const int MaximumFamilies = 256;

    private readonly Dictionary<string, State> _families = new(StringComparer.OrdinalIgnoreCase);

    public int TrackedFamilyCount => _families.Count;

    public void RecordOutcome(SustainedReleaseOutcome outcome)
    {
        if (outcome.EndReason is SustainedReleaseEndReason.ProcessesExited or SustainedReleaseEndReason.Stopped ||
            outcome.ReleasedBytes <= 0) return;
        ForgetExpired(outcome.EndedAt);
        if ((double)outcome.SustainedReleasedBytes / outcome.ReleasedBytes < PoorRetentionRatio)
        {
            _families.TryAdd(outcome.FamilyKey, new State());
            var state = _families[outcome.FamilyKey];
            state.Interval = TimeSpan.FromTicks(Math.Clamp(
                state.Interval.Ticks * 2, MinimumInterval.Ticks, MaximumInterval.Ticks));
            state.BlockedUntil = outcome.EndedAt + state.Interval;
            state.LastOutcomeAt = outcome.EndedAt;
            if (_families.Count > MaximumFamilies)
                _families.Remove(_families.MinBy(pair => pair.Value.BlockedUntil).Key);
        }
        else
        {
            _families.Remove(outcome.FamilyKey);
        }
    }

    public bool IsBlocked(string familyKey, DateTimeOffset now)
    {
        ForgetExpired(now);
        return HasActiveBlock(familyKey, now);
    }

    public IReadOnlySet<string> BlockedFamilyKeys(DateTimeOffset now, SustainedReleaseTracker tracker)
    {
        ForgetExpired(now);
        // While a trim is still tracked, trim the family again only once it holds more than right before that trim:
        // below that it is mostly regrowing what was just trimmed (2026-12-04 replay: 25% vs 48% sustained).
        return _families.Keys.Concat(tracker.TrackingFamilyKeys()).Where(key => HasActiveBlock(key, now) ||
            tracker.HasGrownPastSizeBeforeTrim(key) == false)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Persisted so an engine restart does not reset the backoff (2026-12-08: ~100 restarts in a day of testing
    // let one background family be trimmed every 8 minutes, each trim regrowing 50-65% within two minutes).
    public IReadOnlyList<ReleasePacingState> Export() =>
        _families.Select(pair => new ReleasePacingState(
            pair.Key, pair.Value.Interval, pair.Value.BlockedUntil, pair.Value.LastOutcomeAt)).ToArray();

    public void Import(IEnumerable<ReleasePacingState> states, DateTimeOffset now)
    {
        foreach (var state in states)
        {
            if (string.IsNullOrWhiteSpace(state.FamilyKey) || now - state.LastOutcomeAt > ForgetAfter ||
                state.LastOutcomeAt > now + MaximumInterval) continue;
            _families[state.FamilyKey] = new State
            {
                Interval = TimeSpan.FromTicks(Math.Clamp(state.Interval.Ticks, MinimumInterval.Ticks, MaximumInterval.Ticks)),
                BlockedUntil = state.BlockedUntil > now + MaximumInterval ? now + MaximumInterval : state.BlockedUntil,
                LastOutcomeAt = state.LastOutcomeAt
            };
        }
        while (_families.Count > MaximumFamilies)
            _families.Remove(_families.MinBy(pair => pair.Value.BlockedUntil).Key);
    }

    private bool HasActiveBlock(string familyKey, DateTimeOffset now) =>
        _families.TryGetValue(familyKey, out var state) && state.BlockedUntil > now;

    private void ForgetExpired(DateTimeOffset now)
    {
        foreach (var key in _families.Where(pair => now - pair.Value.LastOutcomeAt > ForgetAfter)
                     .Select(pair => pair.Key).ToArray())
            _families.Remove(key);
    }

    private sealed class State
    {
        public TimeSpan Interval;
        public DateTimeOffset BlockedUntil;
        public DateTimeOffset LastOutcomeAt;
    }
}

public sealed record ReleasePacingState(string FamilyKey, TimeSpan Interval, DateTimeOffset BlockedUntil, DateTimeOffset LastOutcomeAt);
