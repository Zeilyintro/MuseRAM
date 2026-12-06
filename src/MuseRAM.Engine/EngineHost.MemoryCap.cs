using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private readonly BackgroundMemoryCapController _memoryCaps = new(new WindowsWorkingSetLimiter());
    private static readonly TimeSpan MemoryCapSummaryInterval = TimeSpan.FromMinutes(10);
    private DateTimeOffset _lastMemoryCapSummaryAt = DateTimeOffset.UtcNow;
    private readonly Dictionary<string, int> _memoryCapEventsSinceSummary = new(StringComparer.Ordinal);
    internal BackgroundMemoryCapController MemoryCaps => _memoryCaps;

    internal void UpdateMemoryCaps(IReadOnlyList<ProcessSnapshot> processes)
    {
        IReadOnlyList<MemoryCapAction> actions;
        try
        {
            var enabled = _settings.BackgroundMemoryCapEnabled;
            actions = _memoryCaps.Update(
                processes,
                enabled ? MemoryCapCandidates() : Array.Empty<MemoryCapCandidate>(),
                enabled,
                DateTimeOffset.UtcNow);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Background memory cap round was skipped.", exception);
            return;
        }
        ReportMemoryCapActions(actions);
        LogMemoryCapSummaryIfDue(processes);
    }

    internal void LogMemoryCapSummaryIfDue(IReadOnlyList<ProcessSnapshot> processes)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastMemoryCapSummaryAt < MemoryCapSummaryInterval) return;
        _lastMemoryCapSummaryAt = now;
        var capped = _memoryCaps.CappedProcesses;
        if (capped.Count == 0 && _memoryCapEventsSinceSummary.Count == 0) return;
        var workingSetById = processes
            .GroupBy(process => process.ProcessId)
            .ToDictionary(group => group.Key, group => group.First().WorkingSetBytes);
        var items = string.Join(", ", capped.Select(item =>
            $"{item.DisplayName} {workingSetById.GetValueOrDefault(item.ProcessId) / 1048576d:0}/{item.CapBytes / 1048576d:0} MB"));
        var events = string.Join(", ", _memoryCapEventsSinceSummary
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key} {pair.Value}"));
        _diagnosticLog.Info(
            $"Memory cap summary: {capped.Count} capped, total cap " +
            $"{capped.Sum(item => item.CapBytes) / 1048576d:0} MB" +
            (items.Length > 0 ? $" [{items}]" : "") +
            $"; since last summary: {(events.Length > 0 ? events : "no changes")}.");
        _memoryCapEventsSinceSummary.Clear();
    }

    internal IReadOnlyList<MemoryCapCandidate> MemoryCapCandidates()
    {
        var anchors = _applicationBackoffTracker.FamilyStableLearningRecords
            .Where(record => record.AnchorGeneration > 0 &&
                             record.AnchorGenerationBaselineBytes > 0 &&
                             record.ComponentKeys.Count == 1)
            .GroupBy(record => record.ComponentKeys[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        if (anchors.Count == 0) return Array.Empty<MemoryCapCandidate>();
        var suppression = _settings.ResolveStableStateSuppressionSettings() ??
                          StableStateSuppressionSettings.For(_settings.ActiveCustomProfile?.BaseProfile ?? _settings.Profile);
        // A fixed anchor the user set in the anchor editor wins over the learned one, as it does
        // for stable suppression (same scope key, same upper bound).
        var fixedAnchors = _settings.StableAnchorSettings
            .Where(anchor => anchor.Mode == StableAnchorMode.Fixed &&
                             anchor.FixedAnchorBytes > 0 &&
                             anchor.FixedAnchorBytes <= suppression.MaximumStableWorkingSetBytes &&
                             !string.IsNullOrWhiteSpace(anchor.ScopeKey))
            .GroupBy(anchor => anchor.ScopeKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().FixedAnchorBytes, StringComparer.OrdinalIgnoreCase);
        var protection = CurrentProtectionRules();
        var context = protection.CreateContext(_families.SelectMany(family => family.Processes).ToArray());
        var candidates = new List<MemoryCapCandidate>();
        foreach (var family in _families)
        {
            if (_freezes.FindFrozen(family) is not null) continue;
            var unprotected = protection.FilterUnprotectedProcesses(family, context);
            if (unprotected is null) continue;
            foreach (var (componentKey, componentProcesses) in ApplicationComponentIdentity.GroupProcesses(unprotected))
            {
                if (componentProcesses.Count() != 1 || !anchors.TryGetValue(componentKey, out var record)) continue;
                var anchor = fixedAnchors.TryGetValue(ApplicationStableScopeIdentity.For(record), out var fixedBytes)
                    ? fixedBytes
                    : StableAnchorLearningPolicy.EffectiveAnchorBytes(record);
                if (anchor is not > 0) continue;
                candidates.Add(new MemoryCapCandidate(
                    componentKey,
                    family.DisplayName,
                    componentProcesses.First(),
                    anchor.Value));
            }
        }
        return candidates;
    }

    internal long? MemoryCapBytes(IReadOnlySet<string> componentKeys) => _memoryCaps.CappedProcesses
        .Where(item => componentKeys.Contains(item.ComponentKey))
        .Select(item => (long?)item.CapBytes)
        .FirstOrDefault();

    internal void ReportMemoryCapActions(IReadOnlyList<MemoryCapAction> actions)
    {
        if (actions.Count == 0) return;
        foreach (var action in actions)
        {
            var eventKey = action.Reason is { } why ? $"{action.Kind}:{why}" : action.Kind.ToString();
            _memoryCapEventsSinceSummary[eventKey] = _memoryCapEventsSinceSummary.GetValueOrDefault(eventKey) + 1;
            _diagnosticLog.Info(
                $"Memory cap {action.Kind}: {action.DisplayName} ({action.ComponentKey}) pid {action.ProcessId}, " +
                $"cap {action.CapBytes / 1048576d:0} MB, working set {action.WorkingSetBytes / 1048576d:0} MB" +
                (action.Reason is { } reason ? $", reason {reason}." : "."));
        }
        PersistMemoryCaps();
    }

    internal void PersistMemoryCaps()
    {
        try
        {
            var capped = _memoryCaps.CappedProcesses
                .Select(item => new PersistedMemoryCap(item.ProcessId, item.StartTimeFileTimeUtc))
                .ToArray();
            _memoryCapStore.Save(capped);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to record background memory caps.", exception);
        }
    }

    internal void LiftCapsLeftByPreviousRun()
    {
        try
        {
            if (!_memoryCapStore.Exists) return;
            var left = _memoryCapStore.Load();
            var limiter = new WindowsWorkingSetLimiter();
            foreach (var cap in left)
            {
                // False when the process has exited or the PID now belongs to another process.
                var lifted = limiter.TryLift(cap.ProcessId, cap.StartTimeFileTimeUtc, MemoryCapSettings.Default.LiftHeadroomBytes);
                _diagnosticLog.Info($"Memory cap left by the previous run: pid {cap.ProcessId}, lifted={lifted}.");
            }
            _memoryCapStore.Delete();
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to lift background memory caps left by the previous run.", exception);
        }
    }
}
