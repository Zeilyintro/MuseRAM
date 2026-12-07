using MuseRAM.Engine.Protocol;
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
    private WinEventDelegate? _foregroundHookProc;
    private IntPtr _foregroundHook;

    private void InitializeMemoryCaps()
    {
        LiftCapsLeftByPreviousRun();
        _foregroundHookProc = OnForegroundChanged;
        _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero,
            _foregroundHookProc, 0, 0, WinEventOutOfContext);
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId,
        uint threadId, uint time)
    {
        if (window == IntPtr.Zero) return;
        if (GetWindowThreadProcessId(window, out var processId) == 0 || processId > int.MaxValue) return;
        _ = _engineClient!.ForegroundProcessChangedAsync((int)processId);
    }

    private async void BackgroundMemoryCapCheckBox_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        var requested = BackgroundMemoryCapCheckBox.IsChecked == true;
        if (!await TryUpdateSettingsAsync(settings => settings.BackgroundMemoryCapEnabled = requested, [.. (!requested ? new SettingsEffect[] { new(SettingsEffectKind.LiftBackgroundMemoryCaps) } : [])]))
        {
            _syncingControls = true;
            BackgroundMemoryCapCheckBox.IsChecked = _settings.BackgroundMemoryCapEnabled;
            _syncingControls = false;
            return;
        }
        RequestProcessRefresh();
    }

    private void ShutdownMemoryCaps()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
    }

    private long? MemoryCapBytes(IReadOnlySet<string> componentKeys) => _processSnapshot.Caps
        .Where(pair => componentKeys.Contains(pair.Key)).Select(pair => (long?)pair.Value).FirstOrDefault();


    /// <summary>A crash or kill must not leave a cap behind: lift whatever the last run recorded.</summary>
    private void LiftCapsLeftByPreviousRun() => _runtime.LiftCapsLeftByPreviousRun();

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
