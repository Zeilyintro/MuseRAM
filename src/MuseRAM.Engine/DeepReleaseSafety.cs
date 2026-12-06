using System.Runtime.InteropServices;

namespace MuseRAM.Engine;

internal static class EnhancedSafetyBehavior
{
    public static TimeSpan DeepReleaseGracePeriod(bool enabled) =>
        enabled ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(900);

    public static bool RequiresForceTerminationConfirmation(bool enabled) => enabled;
}

internal static class ForegroundProcessProbe
{
    public static int? GetProcessId()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero ||
            GetWindowThreadProcessId(window, out var processId) == 0 ||
            processId > int.MaxValue)
        {
            return null;
        }

        return (int)processId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}

