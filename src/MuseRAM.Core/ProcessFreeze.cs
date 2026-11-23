using System.Runtime.InteropServices;

namespace MuseRAM.Core;

// Manual freeze (experimental; agreed 2026-11-22/23, see FREEZE-PLAN.md). No settings switch:
// the right-click menu item plus its confirmation is the user's explicit choice.
//
// The user picks an application in the process list and freezes it: every process of the family
// is suspended and then its working set is emptied. A suspended program cannot touch its memory,
// so the trim does not rebound. Nothing here chooses programs on its own: automatic selection was
// rejected because whether a program may stop (a running task, a voice call, a chat) is the user's
// intent, which cannot be observed.
//
// Thawed when: the user asks (menu or tray), a new process appears in the family (e.g. the user
// starts it again), MuseRAM exits or the session ends. Switching to a
// frozen window does NOT thaw it: the activation waits for the frozen thread and no foreground
// event fires until it runs (FreezePoc 2026-11-23); the foreground thaw is kept only as a fallback. Frozen processes are recorded by the app and resumed on the next start after a crash.

public enum FreezeRefusal
{
    None,
    AlreadyFrozen,
    Protected,
    Foreground,
    VisibleWindow,
    MuseRamProcess,
    SystemProcess,
    MissingIdentity,
    AudioActive,
    SuspendFailed
}

public enum ThawReason
{
    User,
    Foreground,
    NewProcess,
    Exit,
    SessionEnding,
    ProcessGone
}

public sealed record FrozenProcessIdentity(int ProcessId, long StartTimeFileTimeUtc);

public sealed record FrozenApplication(
    string FamilyKey,
    string DisplayName,
    IReadOnlyList<FrozenProcessIdentity> Processes,
    IReadOnlySet<string> ComponentKeys,
    DateTimeOffset FrozenAt,
    long WorkingSetBeforeBytes);

public sealed record FreezeResult(FreezeRefusal Refusal, FrozenApplication? Application = null, int FailedProcessId = 0)
{
    public bool Succeeded => Refusal == FreezeRefusal.None && Application is not null;
}

public sealed record ThawResult(FrozenApplication Application, ThawReason Reason, int ResumeFailures);

public interface IProcessSuspender
{
    /// <summary>False if the process is gone, was replaced (creation time differs) or access is denied.</summary>
    bool TrySuspend(int processId, long startTimeFileTimeUtc);
    bool TryResume(int processId, long startTimeFileTimeUtc);
    /// <summary>Empty the working set; failures are not fatal.</summary>
    bool TryTrim(int processId, long startTimeFileTimeUtc);
}

public sealed class ProcessFreezeController
{
    private readonly IProcessSuspender _suspender;
    private readonly int _selfProcessId;
    private readonly List<FrozenApplication> _frozen = new();

    public ProcessFreezeController(IProcessSuspender suspender, int? selfProcessId = null)
    {
        _suspender = suspender;
        _selfProcessId = selfProcessId ?? Environment.ProcessId;
    }

    public IReadOnlyList<FrozenApplication> FrozenApplications => _frozen.ToArray();

    public IReadOnlySet<string> FrozenComponentKeys =>
        _frozen.SelectMany(app => app.ComponentKeys).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<int> FrozenProcessIds =>
        _frozen.SelectMany(app => app.Processes).Select(process => process.ProcessId).ToHashSet();

    /// <summary>The frozen application that owns a live process of this family, if any.</summary>
    public FrozenApplication? FindFrozen(ProcessFamilySnapshot family)
    {
        var identities = family.Processes
            .Where(process => process.StartTimeFileTimeUtc is not null)
            .Select(process => new FrozenProcessIdentity(process.ProcessId, process.StartTimeFileTimeUtc!.Value))
            .ToHashSet();
        return _frozen.FirstOrDefault(app =>
            string.Equals(app.FamilyKey, family.Key, StringComparison.OrdinalIgnoreCase) ||
            app.Processes.Any(identities.Contains));
    }

    /// <summary>
    /// Check, suspend every process of the family, then trim. If any suspend fails, the ones already
    /// suspended are resumed again: a family is never left half frozen.
    /// </summary>
    public FreezeResult Freeze(
        ProcessFamilySnapshot family,
        bool isProtected,
        IReadOnlySet<int> audioActiveProcessIds,
        DateTimeOffset now)
    {
        var refusal = Check(family, isProtected, audioActiveProcessIds, out var blockingProcessId);
        if (refusal != FreezeRefusal.None) return new FreezeResult(refusal, FailedProcessId: blockingProcessId);

        var identities = family.Processes
            .Select(process => new FrozenProcessIdentity(process.ProcessId, process.StartTimeFileTimeUtc!.Value))
            .ToArray();
        var suspended = new List<FrozenProcessIdentity>();
        foreach (var identity in identities)
        {
            if (_suspender.TrySuspend(identity.ProcessId, identity.StartTimeFileTimeUtc))
            {
                suspended.Add(identity);
                continue;
            }
            foreach (var done in suspended) _suspender.TryResume(done.ProcessId, done.StartTimeFileTimeUtc);
            return new FreezeResult(FreezeRefusal.SuspendFailed, FailedProcessId: identity.ProcessId);
        }
        foreach (var identity in identities) _suspender.TryTrim(identity.ProcessId, identity.StartTimeFileTimeUtc);

        var application = new FrozenApplication(
            family.Key,
            family.DisplayName,
            identities,
            family.Processes
                .Select(process => ApplicationComponentIdentity.ForProcess(family.Key, process))
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            now,
            family.WorkingSetBytes);
        _frozen.Add(application);
        return new FreezeResult(FreezeRefusal.None, application);
    }

    public FreezeRefusal Check(
        ProcessFamilySnapshot family,
        bool isProtected,
        IReadOnlySet<int> audioActiveProcessIds,
        out int blockingProcessId)
    {
        blockingProcessId = 0;
        if (FindFrozen(family) is not null) return FreezeRefusal.AlreadyFrozen;
        if (isProtected) return FreezeRefusal.Protected;
        foreach (var process in family.Processes)
        {
            blockingProcessId = process.ProcessId;
            if (process.ProcessId == _selfProcessId) return FreezeRefusal.MuseRamProcess;
            if (SystemProcessPolicy.IsAlwaysExcluded(process.Name, process.ExecutablePath))
                return FreezeRefusal.SystemProcess;
            if (process.StartTimeFileTimeUtc is null) return FreezeRefusal.MissingIdentity;
            if (process.IsForeground) return FreezeRefusal.Foreground;
            // A frozen window cannot be activated (the switch waits for the program, and no
            // foreground event fires: FreezePoc 2026-11-23), and clicking it shows "not responding".
            // Only minimized or windowless applications are frozen.
            if (process.HasVisibleWindow) return FreezeRefusal.VisibleWindow;
            if (audioActiveProcessIds.Contains(process.ProcessId)) return FreezeRefusal.AudioActive;
        }
        blockingProcessId = 0;
        return family.Processes.Count == 0 ? FreezeRefusal.MissingIdentity : FreezeRefusal.None;
    }

    public ThawResult? Thaw(FrozenApplication application, ThawReason reason)
    {
        if (!_frozen.Remove(application)) return null;
        var failures = application.Processes.Count(process =>
            !_suspender.TryResume(process.ProcessId, process.StartTimeFileTimeUtc));
        return new ThawResult(application, reason, failures);
    }

    public ThawResult? ThawProcess(int processId, ThawReason reason)
    {
        var application = _frozen.FirstOrDefault(app => app.Processes.Any(process => process.ProcessId == processId));
        return application is null ? null : Thaw(application, reason);
    }

    public IReadOnlyList<ThawResult> ThawAll(ThawReason reason) =>
        _frozen.ToArray().Select(app => Thaw(app, reason)).OfType<ThawResult>().ToArray();

    /// <summary>
    /// Each sampling round: a family with a process that was not frozen with it (the user started the
    /// program again, or something else started a part of it) is thawed, because that process may be
    /// waiting on the frozen ones. Applications whose processes have all exited are dropped.
    /// </summary>
    public IReadOnlyList<ThawResult> Reconcile(IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var results = new List<ThawResult>();
        var liveIdentities = families
            .SelectMany(family => family.Processes)
            .Where(process => process.StartTimeFileTimeUtc is not null)
            .Select(process => new FrozenProcessIdentity(process.ProcessId, process.StartTimeFileTimeUtc!.Value))
            .ToHashSet();
        foreach (var application in _frozen.ToArray())
        {
            var alive = application.Processes.Where(liveIdentities.Contains).ToArray();
            if (alive.Length == 0)
            {
                _frozen.Remove(application);
                results.Add(new ThawResult(application, ThawReason.ProcessGone, 0));
                continue;
            }
            var frozenSet = application.Processes.ToHashSet();
            var hasNewProcess = families
                .Where(family => string.Equals(family.Key, application.FamilyKey, StringComparison.OrdinalIgnoreCase) ||
                                 family.Processes.Any(process => process.StartTimeFileTimeUtc is { } start &&
                                     frozenSet.Contains(new FrozenProcessIdentity(process.ProcessId, start))))
                .SelectMany(family => family.Processes)
                .Any(process => process.StartTimeFileTimeUtc is not { } start ||
                                !frozenSet.Contains(new FrozenProcessIdentity(process.ProcessId, start)));
            if (hasNewProcess && Thaw(application, ThawReason.NewProcess) is { } thawed) results.Add(thawed);
        }
        return results;
    }
}

/// <summary>
/// Windows implementation: NtSuspendProcess / NtResumeProcess (the same calls Resource Monitor's
/// "Suspend process" uses), identity checked by creation time. Suspension is a per-thread count, so
/// every suspend is paired with exactly one resume.
/// </summary>
public sealed class WindowsProcessSuspender : IProcessSuspender
{
    private const uint ProcessSuspendResume = 0x0800;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    public bool TrySuspend(int processId, long startTimeFileTimeUtc) =>
        WithProcess(processId, startTimeFileTimeUtc, ProcessSuspendResume, handle => NtSuspendProcess(handle) >= 0);

    public bool TryResume(int processId, long startTimeFileTimeUtc) =>
        WithProcess(processId, startTimeFileTimeUtc, ProcessSuspendResume, handle => NtResumeProcess(handle) >= 0);

    public bool TryTrim(int processId, long startTimeFileTimeUtc) =>
        WithProcess(processId, startTimeFileTimeUtc, ProcessSetQuota | ProcessQueryInformation, EmptyWorkingSet);

    private static bool WithProcess(int processId, long startTimeFileTimeUtc, uint access, Func<IntPtr, bool> action)
    {
        var handle = OpenProcess(access | ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessTimes(handle, out var created, out _, out _, out _) || created != startTimeFileTimeUtc)
                return false; // PID reused by another process
            return action(handle);
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);
}
