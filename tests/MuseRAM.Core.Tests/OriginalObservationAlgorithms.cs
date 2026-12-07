using MuseRAM.Core;
namespace MuseRAM.Core.Tests;

internal static class OriginalApplicationFamilyGrouper
{
    private static readonly HashSet<string> GenericChildren = new(StringComparer.OrdinalIgnoreCase)
    {
        "agent", "cefsharp.browsersubprocess", "cefrendererprocess", "crashpad_handler",
        "helper", "host", "qtwebengineprocess", "renderer", "updater", "webviewhost", "worker"
    };

    public static IReadOnlyList<ProcessFamilySnapshot> Group(IReadOnlyList<ProcessSnapshot> processes)
    {
        if (processes.Count == 0) return Array.Empty<ProcessFamilySnapshot>();

        var byId = processes.ToDictionary(process => process.ProcessId);
        var buckets = new Dictionary<string, FamilyBucket>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in processes)
        {
            var identity = ResolveIdentity(process, byId);
            if (!buckets.TryGetValue(identity.Key, out var bucket))
            {
                bucket = new FamilyBucket(identity.Directory, new List<ProcessSnapshot>());
                buckets.Add(identity.Key, bucket);
            }
            bucket.Processes.Add(process);
        }

        return buckets.Select(pair => CreateFamily(pair.Key, pair.Value)).ToArray();
    }

    private static ProcessFamilySnapshot CreateFamily(string key, FamilyBucket bucket)
    {
        var familyProcessIds = bucket.Processes
            .Select(process => process.ProcessId)
            .ToHashSet();
        var display = bucket.Processes
            .OrderByDescending(process => process.IsForeground)
            .ThenByDescending(process => process.HasVisibleWindow)
            .ThenByDescending(process => process.HasMinimizedWindow)
            .ThenBy(process =>
                process.ParentProcessId is int parentProcessId && familyProcessIds.Contains(parentProcessId)
                    ? 1
                    : 0)
            .ThenBy(process => NormalizeName(process.Name).Length)
            .ThenByDescending(process => process.WorkingSetBytes)
            .First();
        return new ProcessFamilySnapshot(key, display.Name, bucket.Directory, bucket.Processes);
    }

    private static FamilyIdentity ResolveIdentity(
        ProcessSnapshot process,
        IReadOnlyDictionary<int, ProcessSnapshot> byId)
        => ResolveIdentity(process, byId, new HashSet<int>());

    private static FamilyIdentity ResolveIdentity(
        ProcessSnapshot process,
        IReadOnlyDictionary<int, ProcessSnapshot> byId,
        HashSet<int> visited)
    {
        if (!visited.Add(process.ProcessId))
            return IdentityFromPath(process.ExecutablePath) ??
                new FamilyIdentity("process:" + process.ProcessId, null);

        var pathIdentity = IdentityFromPath(process.ExecutablePath);
        if (pathIdentity.HasValue &&
            process.ParentProcessId is int parentProcessId &&
            byId.TryGetValue(parentProcessId, out var pathParent) &&
            IsNestedApplicationChild(pathIdentity.Value, pathParent))
        {
            return ResolveIdentity(pathParent, byId, visited);
        }
        if (pathIdentity.HasValue) return pathIdentity.Value;

        visited.Remove(process.ProcessId);
        var current = process;
        while (visited.Add(current.ProcessId))
        {
            var currentPathIdentity = IdentityFromPath(current.ExecutablePath);
            if (currentPathIdentity.HasValue) return currentPathIdentity.Value;

            if (!current.ParentProcessId.HasValue ||
                !byId.TryGetValue(current.ParentProcessId.Value, out var parent) ||
                !CanInheritParent(current.Name, parent.Name))
            {
                break;
            }
            current = parent;
        }

        var name = NormalizeName(current.Name);
        return GenericChildren.Contains(name)
            ? new FamilyIdentity($"process:{current.ProcessId}", null)
            : new FamilyIdentity("name:" + name, null);
    }

    private static bool IsNestedApplicationChild(FamilyIdentity child, ProcessSnapshot parent)
    {
        if (string.IsNullOrWhiteSpace(child.Directory)) return false;
        var parentIdentity = IdentityFromPath(parent.ExecutablePath);
        if (!parentIdentity.HasValue || string.IsNullOrWhiteSpace(parentIdentity.Value.Directory)) return false;

        var childDirectory = NormalizePath(child.Directory).TrimEnd('\\');
        var parentDirectory = NormalizePath(parentIdentity.Value.Directory).TrimEnd('\\');
        return !IsSharedDirectory(parentDirectory) &&
            childDirectory.StartsWith(parentDirectory + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly BoundedIdentityCache<string, FamilyIdentity?> PathIdentityCache = new();
    private static readonly BoundedIdentityCache<string, bool> SharedDirectoryCache = new();
    private static readonly string WindowsDirectory = NormalizePath(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows)).TrimEnd('\\');
    private static readonly string[] SharedDirectories =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
    };

    private static FamilyIdentity? IdentityFromPath(string? executablePath) =>
        IdentityCachePaths.CanCache(executablePath)
            ? PathIdentityCache.GetOrAdd(executablePath!, static path => IdentityFromPathCore(path))
            : IdentityFromPathCore(executablePath);

    private static FamilyIdentity? IdentityFromPathCore(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;

        if (InstalledApplicationIdentity.TryResolveWindowsPackage(executablePath, out var package))
            return new FamilyIdentity(package.FamilyKey, package.PackageRootDirectory);
        if (InstalledApplicationIdentity.TryResolveVersionedDirectory(executablePath, out var versioned))
            return new FamilyIdentity(versioned.FamilyKey, versioned.RootDirectory);

        try
        {
            var fullPath = Path.GetFullPath(executablePath.Trim());
            var directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(directory) || IsSharedDirectory(directory))
            {
                return new FamilyIdentity("path:" + NormalizePath(fullPath), null);
            }

            return new FamilyIdentity("directory:" + NormalizePath(directory), directory);
        }
        catch
        {
            return new FamilyIdentity("path:" + NormalizePath(executablePath), null);
        }
    }

    private static bool CanInheritParent(string childName, string parentName)
    {
        var child = NormalizeName(childName);
        var parent = NormalizeName(parentName);
        if (child.Length == 0 || parent.Length == 0) return false;
        if (string.Equals(child, parent, StringComparison.OrdinalIgnoreCase) || GenericChildren.Contains(child)) return true;

        return Math.Min(child.Length, parent.Length) >= 4 &&
            (child.StartsWith(parent, StringComparison.OrdinalIgnoreCase) ||
             parent.StartsWith(child, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSharedDirectory(string directory) =>
        SharedDirectoryCache.GetOrAdd(directory, static path => IsSharedDirectoryCore(path));

    private static bool IsSharedDirectoryCore(string directory)
    {
        var candidate = NormalizePath(directory).TrimEnd('\\');
        var windows = WindowsDirectory;
        if (windows.Length > 0 &&
            (candidate.Equals(windows, StringComparison.OrdinalIgnoreCase) ||
             candidate.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        foreach (var path in SharedDirectories)
            if (!string.IsNullOrWhiteSpace(path) &&
                candidate.Equals(NormalizePath(path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string NormalizePath(string path) => path.Trim().Replace('/', '\\').ToLowerInvariant();
    private static string NormalizeName(string name) =>
        name.Trim().EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name.Trim()[..^4].ToLowerInvariant()
            : name.Trim().ToLowerInvariant();

    private readonly record struct FamilyIdentity(string Key, string? Directory);
    private sealed record FamilyBucket(string? Directory, List<ProcessSnapshot> Processes);
}

internal sealed class OriginalCandidateIdleTracker
{
    public const int MinimumReliableLowActivitySamples = 2;
    public static readonly TimeSpan WindowlessQuietPeriod = TimeSpan.FromMinutes(2);
    private readonly Dictionary<int, History> _history = new();

    public IReadOnlyDictionary<int, CandidateIdleReadiness> Observe(
        IReadOnlyList<ProcessFamilySnapshot> families,
        OptimizationSettings settings,
        DateTimeOffset? now = null)
    {
        var observedAt = now ?? DateTimeOffset.Now;
        var result = new Dictionary<int, CandidateIdleReadiness>();
        var seenProcessIds = new HashSet<int>();
        foreach (var process in families.SelectMany(family => family.Processes))
        {
            seenProcessIds.Add(process.ProcessId);
            var hasSameIdentity = _history.TryGetValue(process.ProcessId, out var history) &&
                HasSameIdentity(history, process);
            var previousLowActivitySamples = hasSameIdentity
                ? history!.ConsecutiveReliableLowActivitySamples
                : 0;
            var isReliablyLowActivity = process.HasReliableActivitySample &&
                (ForegroundTrimPolicy.IsAllowed(settings) || !process.IsForeground) &&
                process.CpuPercent < settings.ActiveCpuThresholdPercent &&
                process.IoBytesPerSecond < settings.ActiveIoThresholdBytesPerSecond;
            var lowActivitySamples = isReliablyLowActivity
                ? previousLowActivitySamples + 1
                : 0;
            var lowActivitySince = isReliablyLowActivity
                ? (hasSameIdentity ? history!.LowActivitySince : null) ?? observedAt
                : (DateTimeOffset?)null;
            _history[process.ProcessId] = new History(
                process.StartTimeFileTimeUtc,
                process.Name,
                process.ExecutablePath,
                lowActivitySamples,
                lowActivitySince);
            result[process.ProcessId] = new CandidateIdleReadiness(
                process.ProcessId,
                lowActivitySamples,
                lowActivitySamples >= MinimumReliableLowActivitySamples)
            {
                LowActivitySince = lowActivitySince
            };
        }

        foreach (var processId in _history.Keys.Where(processId => !seenProcessIds.Contains(processId)).ToArray())
            _history.Remove(processId);
        return result;
    }

    private static bool HasSameIdentity(History history, ProcessSnapshot process)
    {
        if (history.StartTimeFileTimeUtc.HasValue || process.StartTimeFileTimeUtc.HasValue)
            return history.StartTimeFileTimeUtc == process.StartTimeFileTimeUtc;
        return string.Equals(history.Name, process.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(history.ExecutablePath, process.ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record History(
        long? StartTimeFileTimeUtc,
        string Name,
        string? ExecutablePath,
        int ConsecutiveReliableLowActivitySamples,
        DateTimeOffset? LowActivitySince);
}

internal sealed class OriginalBackgroundActivityTracker
{
    public static readonly TimeSpan MinimumObservation = TimeSpan.FromSeconds(60);
    public const int MinimumSamples = 5;
    public const double DeepReleaseActiveCpuThresholdPercent = 1.5;
    public const double DeepReleaseActiveIoThresholdBytesPerSecond = 256d * 1024;
    private readonly Dictionary<string, History> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _resetIdleOnBackgroundActivity;
    private double? _activeCpuThresholdPercent;
    private double? _activeIoThresholdBytesPerSecond;

    public OriginalBackgroundActivityTracker(bool resetIdleOnBackgroundActivity = true)
    {
        _resetIdleOnBackgroundActivity = resetIdleOnBackgroundActivity;
    }

    public void RestoreProgress(
        string familyKey,
        TimeSpan observedFor,
        TimeSpan idleFor,
        int samples,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(familyKey) ||
            observedFor < TimeSpan.Zero || idleFor < TimeSpan.Zero || samples < 0)
        {
            return;
        }

        observedFor = NonNegative(observedFor);
        idleFor = NonNegative(idleFor > observedFor ? observedFor : idleFor);
        if (_history.TryGetValue(familyKey, out var current))
        {
            observedFor = observedFor > now - current.FirstObserved
                ? observedFor
                : NonNegative(now - current.FirstObserved);
            idleFor = idleFor > now - current.LastIdleReset
                ? idleFor
                : NonNegative(now - current.LastIdleReset);
            samples = Math.Max(samples, current.Samples);
        }
        _history[familyKey] = new History(
            now - observedFor,
            now - idleFor,
            samples,
            ConsecutiveActiveSamples: 0);
    }

    public IReadOnlyDictionary<string, BackgroundActivity> Observe(
        IReadOnlyList<ProcessFamilySnapshot> families,
        DateTimeOffset now) => Observe(
            families,
            now,
            DeepReleaseActiveCpuThresholdPercent,
            DeepReleaseActiveIoThresholdBytesPerSecond);

    public IReadOnlyDictionary<string, BackgroundActivity> Observe(
        IReadOnlyList<ProcessFamilySnapshot> families,
        DateTimeOffset now,
        double activeCpuThresholdPercent,
        double activeIoThresholdBytesPerSecond)
    {
        activeCpuThresholdPercent = Math.Max(0, activeCpuThresholdPercent);
        activeIoThresholdBytesPerSecond = Math.Max(0, activeIoThresholdBytesPerSecond);
        if (_resetIdleOnBackgroundActivity &&
            (_activeCpuThresholdPercent != activeCpuThresholdPercent ||
             _activeIoThresholdBytesPerSecond != activeIoThresholdBytesPerSecond))
        {
            _history.Clear();
        }
        _activeCpuThresholdPercent = activeCpuThresholdPercent;
        _activeIoThresholdBytesPerSecond = activeIoThresholdBytesPerSecond;

        var result = new Dictionary<string, BackgroundActivity>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in families)
        {
            seen.Add(family.Key);
            var isForeground = family.HasForegroundProcess;
            var reliableProcesses = family.Processes
                .Where(process => process.HasReliableActivitySample)
                .ToArray();
            if (!_history.TryGetValue(family.Key, out var history))
                history = new History(now, now, 0, 0);
            if (reliableProcesses.Length == 0)
            {
                if (_resetIdleOnBackgroundActivity)
                    history = new History(now, now, 0, 0);
                else if (isForeground)
                    history = history with { LastIdleReset = now };
                _history[family.Key] = history;
                result[family.Key] = new BackgroundActivity(
                    family.Key,
                    isForeground
                        ? BackgroundActivityState.Working
                        : family.HasVisibleWindow
                        ? BackgroundActivityState.Visible
                        : BackgroundActivityState.Observing,
                    NonNegative(now - history.FirstObserved),
                    NonNegative(now - history.LastIdleReset),
                    history.Samples);
                continue;
            }

            var active = isForeground ||
                reliableProcesses.Sum(process => Math.Max(0, process.CpuPercent)) >= activeCpuThresholdPercent ||
                reliableProcesses.Sum(process => Math.Max(0, process.IoBytesPerSecond)) >= activeIoThresholdBytesPerSecond;
            var consecutiveActiveSamples = active ? history.ConsecutiveActiveSamples + 1 : 0;
            var confirmedBackgroundActivity = active &&
                (!family.HasMinimizedWindow ||
                 family.HasVisibleWindow ||
                 isForeground ||
                 consecutiveActiveSamples >= 2);
            history = history with
            {
                LastIdleReset = (_resetIdleOnBackgroundActivity ? confirmedBackgroundActivity : isForeground)
                    ? now
                    : history.LastIdleReset,
                Samples = history.Samples + 1,
                ConsecutiveActiveSamples = consecutiveActiveSamples
            };
            _history[family.Key] = history;

            var observed = NonNegative(now - history.FirstObserved);
            var idle = NonNegative(now - history.LastIdleReset);
            var state = active
                ? BackgroundActivityState.Working
                : observed >= MinimumObservation && idle >= MinimumObservation && history.Samples >= MinimumSamples
                    ? BackgroundActivityState.Idle
                    : family.HasVisibleWindow
                        ? BackgroundActivityState.Visible
                        : BackgroundActivityState.Observing;
            result[family.Key] = new BackgroundActivity(family.Key, state, observed, idle, history.Samples);
        }

        foreach (var key in _history.Keys.Where(key => !seen.Contains(key)).ToArray()) _history.Remove(key);
        return result;
    }

    public static IReadOnlyList<DeepReleaseCandidate> CreateDeepReleaseCandidates(
        IReadOnlyList<ProcessFamilySnapshot> families,
        IReadOnlyDictionary<string, BackgroundActivity> activity,
        ProtectionRules protection)
    {
        var protectionContext = protection.CreateContext(families.SelectMany(family => family.Processes));
        return families
            .Select(family => protection.FilterUnprotectedProcesses(family, protectionContext))
            .Where(family => family is not null)
            .Select(family => family!)
            .Where(family => family.Processes.All(process => process.ProcessId != Environment.ProcessId))
            .Where(family => family.Processes.All(process => !SystemProcessPolicy.IsAlwaysExcluded(process.Name, process.ExecutablePath)))
            .Select(family => CreateDeepReleaseCandidate(family, activity))
            .Where(candidate => candidate.Family.WorkingSetBytes >=
                (candidate.Family.HasVisibleWindow ? 32L.MiB() : 12L.MiB()))
            .OrderBy(candidate => ActivitySortOrder(candidate.Activity.State))
            .ThenByDescending(candidate => candidate.Family.WorkingSetBytes)
            .ThenBy(candidate => candidate.Family.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(40)
            .ToArray();
    }

    private static DeepReleaseCandidate CreateDeepReleaseCandidate(
        ProcessFamilySnapshot family,
        IReadOnlyDictionary<string, BackgroundActivity> activity)
    {
        var assessment = activity.GetValueOrDefault(family.Key) ??
            new BackgroundActivity(family.Key, BackgroundActivityState.Observing, TimeSpan.Zero, TimeSpan.Zero, 0);
        var isActive = !family.HasReliableActivitySample ||
            family.CpuPercent >= DeepReleaseExecutionSafetyPolicy.ActiveCpuThresholdPercent ||
            family.IoBytesPerSecond >= DeepReleaseExecutionSafetyPolicy.ActiveIoThresholdBytesPerSecond;
        var isSuggested = family.WorkingSetBytes >= 96L.MiB() &&
            !family.HasForegroundProcess &&
            !family.HasVisibleWindow &&
            !isActive &&
            assessment.State == BackgroundActivityState.Idle;
        return new DeepReleaseCandidate(family, assessment, isSuggested);
    }

    private static int ActivitySortOrder(BackgroundActivityState state) => state switch
    {
        BackgroundActivityState.Idle => 0,
        BackgroundActivityState.Observing => 1,
        BackgroundActivityState.Working => 2,
        BackgroundActivityState.Visible => 3,
        _ => 4
    };

    private static TimeSpan NonNegative(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;

    private sealed record History(
        DateTimeOffset FirstObserved,
        DateTimeOffset LastIdleReset,
        int Samples,
        int ConsecutiveActiveSamples);
}
