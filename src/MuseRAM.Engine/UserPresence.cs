using System.Runtime.InteropServices;

namespace MuseRAM.Engine;

public enum AwayOptimizationEvaluation
{
    Disabled,
    Present,
    Presentation,
    MemoryPressure,
    Cooldown,
    DoneThisAway,
    Due
}

public sealed record UserPresenceSnapshot(
    TimeSpan InputIdle,
    bool DisplayRequired,
    bool FullScreenOrPresentation)
{
    public bool IsReliable { get; init; } = true;

    public static UserPresenceSnapshot Unavailable { get; } =
        new(TimeSpan.Zero, true, true) { IsReliable = false };
}

public interface IUserPresence
{
    UserPresenceSnapshot Read();
}

public sealed class UserPresence : IUserPresence
{
    private readonly Func<uint?> _lastInput;
    private readonly Func<uint?> _executionState;
    private readonly Func<int?> _notificationState;
    private readonly Func<uint> _tickCount;

    public UserPresence() : this(
        ReadLastInput,
        ReadExecutionState,
        ReadNotificationState,
        () => unchecked((uint)Environment.TickCount))
    {
    }

    public UserPresence(
        Func<uint?> lastInput,
        Func<uint?> executionState,
        Func<int?> notificationState,
        Func<uint> tickCount)
    {
        _lastInput = lastInput;
        _executionState = executionState;
        _notificationState = notificationState;
        _tickCount = tickCount;
    }

    public UserPresenceSnapshot Read()
    {
        try
        {
            if (_lastInput() is not { } lastInput ||
                _executionState() is not { } executionState ||
                _notificationState() is not { } notificationState)
                return UserPresenceSnapshot.Unavailable;

            return new UserPresenceSnapshot(
                TimeSpan.FromMilliseconds(unchecked(_tickCount() - lastInput)),
                (executionState & 0x2) != 0,
                notificationState is 2 or 3 or 4);
        }
        catch
        {
            // Missing APIs, interop errors and failed queries all prohibit unattended work.
            return UserPresenceSnapshot.Unavailable;
        }
    }

    private static uint? ReadLastInput()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Time : null;
    }

    private static uint? ReadExecutionState() =>
        CallNtPowerInformation(16, IntPtr.Zero, 0, out var state, sizeof(uint)) == 0
            ? state
            : null;

    private static int? ReadNotificationState() =>
        SHQueryUserNotificationState(out var state) == 0 ? state : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(
        int informationLevel, IntPtr input, uint inputSize, out uint state, uint outputSize);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}

public sealed class AwayEpisodeTracker
{
    private bool _isAway;
    public long EpisodeId { get; private set; }
    public bool AlreadyOptimizedThisAway { get; private set; }

    public void Observe(UserPresenceSnapshot presence, int minutes)
    {
        // An unavailable sample cannot prove that the user returned.
        if (!presence.IsReliable) return;
        var isAway = presence.InputIdle >= TimeSpan.FromMinutes(
            LongIdleOptimizationPolicy.NormalizeMinutes(minutes));
        if (!isAway)
        {
            _isAway = false;
            AlreadyOptimizedThisAway = false;
        }
        else if (!_isAway)
        {
            _isAway = true;
            EpisodeId++;
        }
    }

    public void RecordOptimization(long episodeId, int successfulProcessCount)
    {
        if (_isAway && EpisodeId == episodeId && successfulProcessCount > 0)
            AlreadyOptimizedThisAway = true;
    }
}
