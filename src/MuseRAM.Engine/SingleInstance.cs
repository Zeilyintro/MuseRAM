using System.Diagnostics;

namespace MuseRAM.App;

public sealed class SingleInstanceGuard : IDisposable
{
    private readonly Mutex _mutex;
    private bool _disposed;

    public SingleInstanceGuard(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Mutex name is required.", nameof(name));
        _mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        IsPrimary = createdNew;
    }

    public bool IsPrimary { get; }

    public static bool HasOlderProcess(
        string processName,
        int currentProcessId,
        DateTime currentProcessStartedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    if (IsOlderProcessCandidate(
                            process.Id,
                            process.StartTime.ToUniversalTime(),
                            currentProcessId,
                            currentProcessStartedAtUtc))
                    {
                        return true;
                    }
                }
                catch
                {
                    // A process can exit while the duplicate-instance check is running.
                }
            }
        }
        return false;
    }

    public static bool IsOlderProcessCandidate(
        int candidateProcessId,
        DateTime candidateStartedAtUtc,
        int currentProcessId,
        DateTime currentProcessStartedAtUtc) =>
        candidateProcessId != currentProcessId &&
        candidateStartedAtUtc < currentProcessStartedAtUtc;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsPrimary)
        {
            try { _mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}

public sealed class SingleInstanceActivation : IDisposable
{
    private readonly EventWaitHandle _event;
    private readonly RegisteredWaitHandle _registration;
    private bool _disposed;

    public SingleInstanceActivation(string name, Action callback)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Event name is required.", nameof(name));
        ArgumentNullException.ThrowIfNull(callback);
        _event = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _event,
            static (state, timedOut) =>
            {
                if (!timedOut) ((Action)state!).Invoke();
            },
            callback,
            Timeout.InfiniteTimeSpan,
            executeOnlyOnce: false);
    }

    public static bool TrySignal(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            using var activationEvent = EventWaitHandle.OpenExisting(name);
            return activationEvent.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _registration.Unregister(null);
        _event.Dispose();
    }
}

