using System.Runtime.CompilerServices;

namespace MuseRAM.Engine;

/// <summary>
/// Awaitable handed out by the UI so the engine can yield to rendering without referencing WPF.
/// The engine's own continuation is passed straight to the host's scheduler (for WPF,
/// Dispatcher.Yield(Render)'s awaiter), so it resumes exactly as an inline
/// "await Dispatcher.Yield(DispatcherPriority.Render)" did: no extra Task, no second post at the
/// caller's priority. A default instance completes synchronously (tests, headless engine).
/// </summary>
public readonly struct UiYield
{
    private readonly Action<Action>? _schedule;

    public UiYield(Action<Action> schedule) => _schedule = schedule;

    public Awaiter GetAwaiter() => new(_schedule);

    public readonly struct Awaiter : INotifyCompletion
    {
        private readonly Action<Action>? _schedule;

        internal Awaiter(Action<Action>? schedule) => _schedule = schedule;

        public bool IsCompleted => _schedule is null;

        public void OnCompleted(Action continuation) => _schedule!(continuation);

        public void GetResult()
        {
        }
    }
}
