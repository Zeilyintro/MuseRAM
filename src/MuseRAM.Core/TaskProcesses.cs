namespace MuseRAM.Core;

public static class TaskProcessPolicy
{
    private static readonly HashSet<string> ShellNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "sh", "dash", "zsh", "cmd", "pwsh", "powershell", "conhost", "wsl", "wslhost"
    };

    public static bool IsTaskProcess(ProcessSnapshot process, IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var processes = families.SelectMany(family => family.Processes)
            .GroupBy(item => item.ProcessId).ToDictionary(group => group.Key, group => group.First());
        var familyById = FamilyById(families);
        return IsTaskProcess(process, processes, familyById);
    }

    internal static Dictionary<int, string> FamilyById(IReadOnlyList<ProcessFamilySnapshot> families) =>
        families.SelectMany(family => family.Processes.Select(process => (process.ProcessId, family.Key)))
            .GroupBy(item => item.ProcessId).ToDictionary(group => group.Key, group => group.First().Key);

    internal static bool IsTaskProcess(
        ProcessSnapshot process,
        IReadOnlyDictionary<int, ProcessSnapshot> processes,
        IReadOnlyDictionary<int, string> familyById)
    {
        if (process.HasVisibleWindow || process.HasMinimizedWindow ||
            !familyById.TryGetValue(process.ProcessId, out var familyKey)) return false;
        var visited = new HashSet<int> { process.ProcessId };
        var current = process;
        for (var depth = 0; depth < 16; depth++)
        {
            if (current.ParentProcessId is not { } parentId || !visited.Add(parentId) ||
                !processes.TryGetValue(parentId, out var parent) || !IsValidParent(parent, current)) break;
            var name = parent.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? parent.Name[..^4] : parent.Name;
            if (!ShellNames.Contains(name) &&
                !SystemProcessPolicy.IsAlwaysExcluded(parent.Name, parent.ExecutablePath) &&
                familyById.TryGetValue(parentId, out var parentFamily) &&
                !string.Equals(familyKey, parentFamily, StringComparison.OrdinalIgnoreCase)) return true;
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

    public void Observe(IReadOnlyList<ProcessFamilySnapshot> families, DateTimeOffset now)
    {
        var processes = families.SelectMany(family => family.Processes)
            .GroupBy(process => process.ProcessId).ToDictionary(group => group.Key, group => group.First());
        foreach (var pair in _lastWorked.ToArray())
            if (!processes.TryGetValue(pair.Key, out var process) ||
                process.StartTimeFileTimeUtc != pair.Value.StartTimeFileTimeUtc)
                _lastWorked.Remove(pair.Key);
        foreach (var process in processes.Values)
        {
            if (process.StartTimeFileTimeUtc is not { } start || !process.HasReliableActivitySample) continue;
            if (process.CpuPercent >= TaskWorkCpuPercent || process.IoBytesPerSecond >= TaskWorkIoBytesPerSecond)
                _lastWorked[process.ProcessId] = new WorkSample(start, now);
        }
    }

    public IReadOnlySet<int> WorkingTaskProcessIds(IReadOnlyList<ProcessFamilySnapshot> families, DateTimeOffset now)
    {
        var processes = families.SelectMany(family => family.Processes)
            .GroupBy(process => process.ProcessId).ToDictionary(group => group.Key, group => group.First());
        var familyById = TaskProcessPolicy.FamilyById(families);
        var workingTrees = new HashSet<int>();
        foreach (var pair in _lastWorked)
        {
            if (now - pair.Value.LastWorkedAt >= TaskIdleGrace ||
                !processes.TryGetValue(pair.Key, out var current) ||
                current.StartTimeFileTimeUtc != pair.Value.StartTimeFileTimeUtc) continue;
            var visited = new HashSet<int>();
            while (visited.Add(current.ProcessId))
            {
                workingTrees.Add(current.ProcessId);
                if (current.ParentProcessId is not { } parentId || !processes.TryGetValue(parentId, out var parent) ||
                    !TaskProcessPolicy.IsValidParent(parent, current)) break;
                current = parent;
            }
        }
        return workingTrees.Where(id => TaskProcessPolicy.IsTaskProcess(processes[id], processes, familyById))
            .ToHashSet();
    }

    private sealed record WorkSample(long StartTimeFileTimeUtc, DateTimeOffset LastWorkedAt);
}
