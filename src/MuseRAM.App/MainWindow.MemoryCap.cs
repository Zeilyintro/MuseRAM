using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using MuseRAM.Core;

namespace MuseRAM.App;

// Background memory cap (experimental, off by default). The decisions live in Core
// (BackgroundMemoryCapController); this part feeds it eligible programs each sampling round,
// lifts caps the moment a capped program comes to the foreground, and makes sure no cap outlives
// MuseRAM: caps are recorded in memory-caps.json and lifted on exit and on the next start.
public partial class MainWindow
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private readonly BackgroundMemoryCapController _memoryCaps = new(new WindowsWorkingSetLimiter());
    private WinEventDelegate? _foregroundHookProc;
    private IntPtr _foregroundHook;

    private static string MemoryCapsFile => Path.Combine(AppDataPaths.RootDirectory, "memory-caps.json");

    private void InitializeMemoryCaps()
    {
        LiftCapsLeftByPreviousRun();
        _foregroundHookProc = OnForegroundChanged;
        _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero,
            _foregroundHookProc, 0, 0, WinEventOutOfContext);
    }

    /// <summary>One sampling round: decide, apply, lift, persist.</summary>
    private void UpdateMemoryCaps(IReadOnlyList<ProcessSnapshot> processes)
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
        Report(actions);
        LogMemoryCapSummaryIfDue(processes);
    }

    private static readonly TimeSpan MemoryCapSummaryInterval = TimeSpan.FromMinutes(10);
    private DateTimeOffset _lastMemoryCapSummaryAt = DateTimeOffset.UtcNow;
    private readonly Dictionary<string, int> _memoryCapEventsSinceSummary = new(StringComparer.Ordinal);

    /// <summary>
    /// Every 10 minutes, while anything is capped or happened: what is capped now and what was
    /// applied / lifted since the last summary, so a day of logs shows whether the cap helps.
    /// </summary>
    private void LogMemoryCapSummaryIfDue(IReadOnlyList<ProcessSnapshot> processes)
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

    /// <summary>
    /// Single-process components with a formal anchor that maps to exactly that component, not
    /// protected. Foreground, visible-window, activity and "sustained excess" are judged in Core.
    /// </summary>
    private IReadOnlyList<MemoryCapCandidate> MemoryCapCandidates()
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

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId,
        uint threadId, uint time)
    {
        if (window == IntPtr.Zero) return;
        if (_memoryCaps.CappedProcesses.Count == 0 && _freezes.FrozenApplications.Count == 0) return;
        if (GetWindowThreadProcessId(window, out var processId) == 0 || processId > int.MaxValue) return;
        ThawOnForeground((int)processId);
        var action = _memoryCaps.LiftProcess((int)processId, MemoryCapLiftReason.Foreground);
        if (action is not null) Report(new[] { action });
    }

    private void BackgroundMemoryCapCheckBox_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        var requested = BackgroundMemoryCapCheckBox.IsChecked == true;
        if (!TryUpdateSettings(settings => settings.BackgroundMemoryCapEnabled = requested))
        {
            _syncingControls = true;
            BackgroundMemoryCapCheckBox.IsChecked = _settings.BackgroundMemoryCapEnabled;
            _syncingControls = false;
            return;
        }
        if (!requested) Report(_memoryCaps.LiftAll(MemoryCapLiftReason.Disabled));
        UpdatePreviewRows();
    }

    private void ShutdownMemoryCaps()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        Report(_memoryCaps.LiftAll(MemoryCapLiftReason.Exit));
    }

    private long? MemoryCapBytes(IReadOnlySet<string> componentKeys) => _memoryCaps.CappedProcesses
        .Where(item => componentKeys.Contains(item.ComponentKey))
        .Select(item => (long?)item.CapBytes)
        .FirstOrDefault();

    private void Report(IReadOnlyList<MemoryCapAction> actions)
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

    private void PersistMemoryCaps()
    {
        try
        {
            var capped = _memoryCaps.CappedProcesses
                .Select(item => new PersistedMemoryCap(item.ProcessId, item.StartTimeFileTimeUtc))
                .ToArray();
            if (capped.Length == 0)
            {
                if (File.Exists(MemoryCapsFile)) File.Delete(MemoryCapsFile);
                return;
            }
            File.WriteAllText(MemoryCapsFile, JsonSerializer.Serialize(capped));
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to record background memory caps.", exception);
        }
    }

    /// <summary>A crash or kill must not leave a cap behind: lift whatever the last run recorded.</summary>
    private void LiftCapsLeftByPreviousRun()
    {
        try
        {
            if (!File.Exists(MemoryCapsFile)) return;
            var left = JsonSerializer.Deserialize<PersistedMemoryCap[]>(File.ReadAllText(MemoryCapsFile)) ??
                       Array.Empty<PersistedMemoryCap>();
            var limiter = new WindowsWorkingSetLimiter();
            foreach (var cap in left)
            {
                // False when the process has exited or the PID now belongs to another process.
                var lifted = limiter.TryLift(cap.ProcessId, cap.StartTimeFileTimeUtc, MemoryCapSettings.Default.LiftHeadroomBytes);
                _diagnosticLog.Info($"Memory cap left by the previous run: pid {cap.ProcessId}, lifted={lifted}.");
            }
            File.Delete(MemoryCapsFile);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to lift background memory caps left by the previous run.", exception);
        }
    }

    private sealed record PersistedMemoryCap(int ProcessId, long StartTimeFileTimeUtc);

    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId,
        uint threadId, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
