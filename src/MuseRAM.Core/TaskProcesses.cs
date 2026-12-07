namespace MuseRAM.Core;

public static class TaskProcessPolicy
{
    private static readonly HashSet<string> ShellNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "dash", "zsh", "cmd", "pwsh", "powershell", "conhost", "wsl", "wslhost"
    };

    public static bool IsTaskProcess(ProcessSnapshot process, IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var processes = ProcessTable(families);
        return IsTaskProcess(process, processes);
    }

    internal readonly record struct ProcessEntry(ProcessSnapshot Process, string FamilyKey);

    internal static Dictionary<int, ProcessEntry> ProcessTable(IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var processes = new Dictionary<int, ProcessEntry>();
        foreach (var family in families)
            foreach (var process in family.Processes)
                processes.TryAdd(process.ProcessId, new ProcessEntry(process, family.Key));
        return processes;
    }

    internal static bool IsTaskProcess(
        ProcessSnapshot process,
        IReadOnlyDictionary<int, ProcessEntry> processes)
    {
        if (process.HasVisibleWindow || process.HasMinimizedWindow ||
            !processes.TryGetValue(process.ProcessId, out var entry)) return false;
        var familyKey = entry.FamilyKey;
        Span<int> visited = stackalloc int[17];
        visited[0] = process.ProcessId;
        var visitedCount = 1;
        var current = process;
        for (var depth = 0; depth < 16; depth++)
        {
            if (current.ParentProcessId is not { } parentId || visited[..visitedCount].Contains(parentId) ||
                !processes.TryGetValue(parentId, out var parentEntry) || !IsValidParent(parentEntry.Process, current)) break;
            visited[visitedCount++] = parentId;
            var parent = parentEntry.Process;
            var name = parent.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? parent.Name[..^4] : parent.Name;
            if (!ShellNames.Contains(name) &&
                !SystemProcessPolicy.IsAlwaysExcluded(parent.Name, parent.ExecutablePath) &&
                !string.Equals(familyKey, parentEntry.FamilyKey, StringComparison.OrdinalIgnoreCase)) return true;
            current = parent;
        }
        return false;
    }

    internal static bool IsValidParent(ProcessSnapshot parent, ProcessSnapshot child) =>
        parent.StartTimeFileTimeUtc is { } parentStart && child.StartTimeFileTimeUtc is { } childStart &&
        parentStart < childStart;
}

public sealed class TaskActivityTracker
{
    public const double TaskWorkCpuPercent = 1;
    public const double TaskWorkIoBytesPerSecond = 256 * 1024;
    public static readonly TimeSpan TaskIdleGrace = TimeSpan.FromMinutes(10);

    private readonly Dictionary<int, WorkSample> _lastWorked = new();
    private readonly HashSet<int> _seen = new();

    public void Observe(IReadOnlyList<ProcessFamilySnapshot> families, DateTimeOffset now)
    {
        var seen = _seen;
        seen.Clear();
        foreach (var family in families)
        foreach (var process in family.Processes)
        {
            if (!seen.Add(process.ProcessId)) continue;
            if (_lastWorked.TryGetValue(process.ProcessId, out var previous) &&
                process.StartTimeFileTimeUtc != previous.StartTimeFileTimeUtc)
                _lastWorked.Remove(process.ProcessId);
            if (process.StartTimeFileTimeUtc is not { } start || !process.HasReliableActivitySample) continue;
            if (process.CpuPercent >= TaskWorkCpuPercent || process.IoBytesPerSecond >= TaskWorkIoBytesPerSecond)
                _lastWorked[process.ProcessId] = new WorkSample(start, now);
        }
        foreach (var id in _lastWorked.Keys.Where(id => !seen.Contains(id)).ToArray()) _lastWorked.Remove(id);
    }

    public IReadOnlySet<int> WorkingTaskProcessIds(IReadOnlyList<ProcessFamilySnapshot> families, DateTimeOffset now)
    {
        var processes = TaskProcessPolicy.ProcessTable(families);
        var workingTrees = new HashSet<int>();
        foreach (var pair in _lastWorked)
        {
            if (now - pair.Value.LastWorkedAt >= TaskIdleGrace ||
                !processes.TryGetValue(pair.Key, out var entry) ||
                entry.Process.StartTimeFileTimeUtc != pair.Value.StartTimeFileTimeUtc) continue;
            var current = entry.Process;
            // Valid parent start times strictly decrease, so a cycle cannot pass IsValidParent.
            while (true)
            {
                workingTrees.Add(current.ProcessId);
                if (current.ParentProcessId is not { } parentId || !processes.TryGetValue(parentId, out var parent) ||
                    !TaskProcessPolicy.IsValidParent(parent.Process, current)) break;
                current = parent.Process;
            }
        }
        var result = new HashSet<int>();
        foreach (var id in workingTrees)
            if (TaskProcessPolicy.IsTaskProcess(processes[id].Process, processes)) result.Add(id);
        return result;
    }

    private sealed record WorkSample(long StartTimeFileTimeUtc, DateTimeOffset LastWorkedAt);
}
