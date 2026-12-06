using System.Runtime.InteropServices;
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
    private BackgroundMemoryCapController _memoryCaps => _engine.MemoryCaps;
    private WinEventDelegate? _foregroundHookProc;
    private IntPtr _foregroundHook;

    private MemoryCapStore _memoryCapStore => _engine.MemoryCapStore;

    private void InitializeMemoryCaps()
    {
        LiftCapsLeftByPreviousRun();
        _foregroundHookProc = OnForegroundChanged;
        _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero,
            _foregroundHookProc, 0, 0, WinEventOutOfContext);
    }

    /// <summary>One sampling round: decide, apply, lift, persist.</summary>
    private void UpdateMemoryCaps(IReadOnlyList<ProcessSnapshot> processes) => _engine.UpdateMemoryCaps(processes);

    /// <summary>
    /// Every 10 minutes, while anything is capped or happened: what is capped now and what was
    /// applied / lifted since the last summary, so a day of logs shows whether the cap helps.
    /// </summary>
    private void LogMemoryCapSummaryIfDue(IReadOnlyList<ProcessSnapshot> processes) => _engine.LogMemoryCapSummaryIfDue(processes);

    /// <summary>
    /// Single-process components with a formal anchor that maps to exactly that component, not
    /// protected. Foreground, visible-window, activity and "sustained excess" are judged in Core.
    /// </summary>
    private IReadOnlyList<MemoryCapCandidate> MemoryCapCandidates() => _engine.MemoryCapCandidates();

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

    private long? MemoryCapBytes(IReadOnlySet<string> componentKeys) => _engine.MemoryCapBytes(componentKeys);

    private void Report(IReadOnlyList<MemoryCapAction> actions) => _engine.ReportMemoryCapActions(actions);

    private void PersistMemoryCaps() => _engine.PersistMemoryCaps();

    /// <summary>A crash or kill must not leave a cap behind: lift whatever the last run recorded.</summary>
    private void LiftCapsLeftByPreviousRun() => _engine.LiftCapsLeftByPreviousRun();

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
