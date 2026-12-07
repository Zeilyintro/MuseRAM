namespace MuseRAM.Core;

public static class SystemProcessPolicy
{
    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle", "System", "Registry", "Memory Compression", "svchost", "ntoskrnl", "smss",
        "csrss", "wininit", "winlogon", "services", "lsass", "fontdrvhost", "dwm", "sihost",
        "spoolsv", "explorer", "ShellExperienceHost", "StartMenuExperienceHost", "RuntimeBroker",
        "SearchHost", "taskhostw", "ctfmon", "audiodg", "WmiPrvSE", "ApplicationFrameHost",
        "SystemSettings", "LockApp", "TextInputHost", "backgroundTaskHost", "UserOOBEBroker",
        "SecurityHealthService", "SecurityHealthSystray", "conhost", "dllhost", "WUDFHost",
        "dasHost", "unsecapp", "msedgewebview2", "HipsDaemon", "HipsTray", "MsMpEng",
        "NisSrv", "MpDefenderCoreService", "Sense", "avp", "AVGSvc", "AvastSvc", "360tray",
        "360safe", "ZhuDongFangYu", "QQPCRTP"
    };

    public static bool IsAlwaysExcluded(string processName, string? executablePath)
    {
        _ = executablePath;
        return ExcludedNames.Contains(NormalizeName(processName));
    }

    private static string NormalizeName(string value)
    {
        var normalized = value.Trim();
        return normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? normalized[..^4]
            : normalized;
    }
}

public static class ExecutablePathIdentity
{
    private static readonly BoundedIdentityCache<string, string> NormalizedPaths = new();
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.GetFullPath(path.Trim());
    }

    public static bool TryNormalize(string? path, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            normalizedPath = IdentityCachePaths.CanCache(path)
                ? NormalizedPaths.GetOrAdd(path!, static value => Normalize(value))
                : Normalize(path);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

public sealed class ApplicationProtectionRule
{
    public string ApplicationExecutablePath { get; set; } = string.Empty;
    public bool ProtectEntireFamily { get; set; }
    public List<string> ProtectedExecutablePaths { get; set; } = new();
}

public sealed class ProtectionContext
{
    internal ProtectionContext(
        IReadOnlySet<int> relatedProcessIds,
        IReadOnlySet<string> titleTokens)
    {
        RelatedProcessIds = relatedProcessIds;
        TitleTokens = titleTokens;
    }

    internal IReadOnlySet<int> RelatedProcessIds { get; }
    internal IReadOnlySet<string> TitleTokens { get; }
}

public sealed class ProtectionRules
{
    private const int MinimumTitleTokenLength = 6;
    private static readonly HashSet<string> GenericTitleTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "client", "game", "helper", "launcher", "setup", "update", "updater"
    };
    private static readonly HashSet<string> BrowserNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "brave", "chrome", "firefox", "iexplore", "msedge", "opera", "vivaldi"
    };
    private static readonly HashSet<string> RelatedWindowHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "applicationframehost", "bootstrapper", "client", "helper", "host", "launcher",
        "setup", "update", "updater"
    };

    private readonly HashSet<string> _exactPaths;
    private readonly HashSet<string> _wholeFamilyPaths;
    private readonly HashSet<string> _wholeFamilyNames;
    // Protected side of the suite check, prepared once: MatchesProtectedSuite runs for every
    // process x every whole-family path on each sample, and normalizing both names there was
    // ~40 % of MuseRAM's allocations while hidden (2026-12-04: ~150 of 316 MB/min).
    private readonly SuiteEntry[] _suiteEntries;

    private sealed record SuiteEntry(string NameToken, string? Directory);

    public ProtectionRules(
        IEnumerable<string>? executablePaths = null,
        bool protectRelatedProcesses = true)
        : this((executablePaths ?? Array.Empty<string>()).Select(path =>
            new ApplicationProtectionRule
            {
                ApplicationExecutablePath = path,
                ProtectEntireFamily = protectRelatedProcesses,
                ProtectedExecutablePaths = protectRelatedProcesses
                    ? new List<string>()
                    : new List<string> { path }
            }))
    {
    }

    public ProtectionRules(IEnumerable<ApplicationProtectionRule> applicationRules)
    {
        ArgumentNullException.ThrowIfNull(applicationRules);

        _exactPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _wholeFamilyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in applicationRules.Where(rule => rule is not null))
        {
            if (!ExecutablePathIdentity.TryNormalize(rule.ApplicationExecutablePath, out var applicationPath))
                continue;

            if (rule.ProtectEntireFamily)
            {
                _wholeFamilyPaths.Add(applicationPath);
                _exactPaths.Add(applicationPath);
                continue;
            }

            foreach (var path in rule.ProtectedExecutablePaths ?? new List<string>())
            {
                if (ExecutablePathIdentity.TryNormalize(path, out var protectedPath))
                    _exactPaths.Add(protectedPath);
            }
        }

        _wholeFamilyNames = _wholeFamilyPaths
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _suiteEntries = _wholeFamilyPaths
            .Select(path => new SuiteEntry(
                NormalizeSearchToken(Path.GetFileNameWithoutExtension(path)),
                Path.GetDirectoryName(path)))
            .ToArray();
    }

    public ProtectionContext CreateContext(IEnumerable<ProcessSnapshot> processes)
    {
        var snapshots = processes.ToArray();
        // Callers build the context for the same sample over and over (the process list asks once
        // per row through StableStateSuppressionPolicy.ActiveStableRecord): ~70 ms of UI thread
        // every 3 s on the processes page (2026-11-23). The result depends only on these rules and
        // the snapshots, which are immutable and shared within a sampling round, so the last one
        // is reused when the same snapshot instances come back.
        var cached = _lastContext;
        if (cached is not null && SameSnapshots(cached.Snapshots, snapshots)) return cached.Context;

        var relatedProcessIds = snapshots
            .Where(MatchesProtectedSuite)
            .Select(process => process.ProcessId)
            .ToHashSet();
        var context = new ProtectionContext(relatedProcessIds, BuildTitleTokens());
        _lastContext = new CachedContext(snapshots, context);
        return context;
    }

    private CachedContext? _lastContext;

    private sealed record CachedContext(ProcessSnapshot[] Snapshots, ProtectionContext Context);

    private static bool SameSnapshots(ProcessSnapshot[] left, ProcessSnapshot[] right)
    {
        if (left.Length != right.Length) return false;
        for (var index = 0; index < left.Length; index++)
            if (!ReferenceEquals(left[index], right[index])) return false;
        return true;
    }

    public bool IsProtected(ProcessFamilySnapshot family) =>
        IsProtected(family, CreateContext(family.Processes));

    public bool IsProtected(ProcessFamilySnapshot family, ProtectionContext context) =>
        family.Processes.Any(process => MatchesExactPath(process) ||
            MatchesWholeFamilyPath(process) ||
            MatchesWholeFamilyName(process) ||
            context.RelatedProcessIds.Contains(process.ProcessId) ||
            MatchesRelatedWindow(process, context.TitleTokens));

    public ProcessFamilySnapshot? FilterUnprotectedProcesses(
        ProcessFamilySnapshot family,
        ProtectionContext context)
    {
        if (_exactPaths.Count == 0 && _wholeFamilyPaths.Count == 0) return family.Processes.Count == 0 ? null : family;
        if (IsWholeFamilyProtected(family, context)) return null;
        var remaining = family.Processes.Where(process => !MatchesExactPath(process)).ToArray();
        return remaining.Length == 0
            ? null
            : new ProcessFamilySnapshot(family.Key, family.DisplayName, family.ExecutableDirectory, remaining);
    }

    public bool MatchesExactPath(ProcessSnapshot process) =>
        ExecutablePathIdentity.TryNormalize(process.ExecutablePath, out var path) &&
        _exactPaths.Contains(path);

    private bool IsWholeFamilyProtected(ProcessFamilySnapshot family, ProtectionContext context) =>
        family.Processes.Any(process => MatchesWholeFamilyPath(process) ||
            MatchesWholeFamilyName(process) ||
            context.RelatedProcessIds.Contains(process.ProcessId) ||
            MatchesRelatedWindow(process, context.TitleTokens));

    private bool MatchesWholeFamilyPath(ProcessSnapshot process) =>
        ExecutablePathIdentity.TryNormalize(process.ExecutablePath, out var path) &&
        _wholeFamilyPaths.Contains(path);

    private bool MatchesWholeFamilyName(ProcessSnapshot process) =>
        _wholeFamilyNames.Contains(NormalizeName(process.Name));

    private bool MatchesProtectedSuite(ProcessSnapshot process)
    {
        if (_suiteEntries.Length == 0 || string.IsNullOrWhiteSpace(process.ExecutablePath)) return false;
        var candidateToken = NormalizeSearchToken(process.Name);
        string? candidateDirectory = null;
        foreach (var entry in _suiteEntries)
        {
            if (!IsSuiteNamePrefix(entry.NameToken, candidateToken)) continue;
            candidateDirectory ??= Path.GetDirectoryName(process.ExecutablePath);
            var commonDirectory = CommonDirectory(entry.Directory, candidateDirectory);
            if (commonDirectory is not null && IsSpecificProductDirectory(commonDirectory)) return true;
        }
        return false;
    }

    // Both tokens come from NormalizeSearchToken (lower-case letters and digits): their common
    // prefix must be at least 6 characters and not start with a generic word such as "update".
    private static bool IsSuiteNamePrefix(string protectedToken, string candidateToken)
    {
        var length = Math.Min(protectedToken.Length, candidateToken.Length);
        var index = 0;
        while (index < length && protectedToken[index] == candidateToken[index]) index++;
        if (index < 6) return false;
        var prefix = protectedToken.AsSpan(0, index);
        foreach (var generic in GenericSuitePrefixes)
            if (prefix.StartsWith(generic, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static readonly string[] GenericSuitePrefixes =
    {
        "application", "client", "helper", "launcher", "service", "setup", "update", "updater"
    };

    private static readonly BoundedIdentityCache<(string Left, string Right), string?> CommonDirectoryCache = new();
    private static readonly BoundedIdentityCache<string, bool> ProductDirectoryCache = new();
    private static readonly (string Path, int MinimumSegments)[] ProductBases =
    {
        (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), 2),
        (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), 2),
        (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), 1),
        (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), 1)
    };

    private static string? CommonDirectory(string? left, string? right) =>
        IdentityCachePaths.CanCache(left) && IdentityCachePaths.CanCache(right)
            ? CommonDirectoryCache.GetOrAdd((left!, right!), static pair => CommonDirectoryCore(pair.Left, pair.Right))
            : CommonDirectoryCore(left, right);

    private static string? CommonDirectoryCore(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return null;
        try
        {
            var candidate = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar);
            var target = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar);
            while (candidate.Length > 0)
            {
                if (target.Equals(candidate, StringComparison.OrdinalIgnoreCase) ||
                    target.StartsWith(candidate + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
                candidate = Path.GetDirectoryName(candidate)?.TrimEnd(Path.DirectorySeparatorChar) ?? string.Empty;
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static bool IsSpecificProductDirectory(string directory) =>
        IdentityCachePaths.CanCache(directory)
            ? ProductDirectoryCache.GetOrAdd(directory, static path => IsSpecificProductDirectoryCore(path))
            : IsSpecificProductDirectoryCore(directory);

    private static bool IsSpecificProductDirectoryCore(string directory)
    {
        foreach (var (basePath, minimumSegments) in ProductBases)
        {
            if (string.IsNullOrWhiteSpace(basePath)) continue;
            if (!directory.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            return Path.GetRelativePath(basePath, directory)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                .Length >= minimumSegments;
        }

        var root = Path.GetPathRoot(directory);
        if (string.IsNullOrWhiteSpace(root)) return false;
        return Path.GetRelativePath(root, directory)
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .Length >= 2;
    }

    private IReadOnlySet<string> BuildTitleTokens()
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in _wholeFamilyNames) AddTitleToken(tokens, name);
        foreach (var path in _wholeFamilyPaths)
        {
            AddTitleToken(tokens, Path.GetFileNameWithoutExtension(path));
            AddTitleToken(tokens, Path.GetFileName(Path.GetDirectoryName(path)));
        }
        return tokens;
    }

    private static void AddTitleToken(ISet<string> tokens, string? value)
    {
        var token = NormalizeSearchToken(value);
        if (token.Length >= MinimumTitleTokenLength && !GenericTitleTokens.Contains(token)) tokens.Add(token);
    }

    private static bool MatchesRelatedWindow(ProcessSnapshot process, IReadOnlySet<string> titleTokens)
    {
        if (!process.HasVisibleWindow ||
            string.IsNullOrWhiteSpace(process.MainWindowTitle) ||
            titleTokens.Count == 0)
        {
            return false;
        }

        var processName = NormalizeName(process.Name);
        if (BrowserNames.Contains(processName) || !IsRelatedWindowHost(processName)) return false;

        var title = NormalizeSearchToken(process.MainWindowTitle);
        return titleTokens.Any(token => title.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsRelatedWindowHost(string processName) =>
        RelatedWindowHosts.Contains(processName) ||
        processName.EndsWith("bootstrapper", StringComparison.OrdinalIgnoreCase) ||
        processName.EndsWith("helper", StringComparison.OrdinalIgnoreCase) ||
        processName.EndsWith("host", StringComparison.OrdinalIgnoreCase) ||
        processName.EndsWith("launcher", StringComparison.OrdinalIgnoreCase) ||
        processName.EndsWith("updater", StringComparison.OrdinalIgnoreCase);

    /// <summary>Letters and digits only, lower-cased invariantly; returns the input itself when it already is.</summary>
    internal static string NormalizeSearchToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var count = 0;
        var changed = false;
        foreach (var character in value)
        {
            if (!char.IsLetterOrDigit(character))
            {
                changed = true;
                continue;
            }
            count++;
            if (char.ToLowerInvariant(character) != character) changed = true;
        }
        if (!changed) return value;
        if (count == 0) return string.Empty;
        return string.Create(count, value, static (span, source) =>
        {
            var index = 0;
            foreach (var character in source)
                if (char.IsLetterOrDigit(character)) span[index++] = char.ToLowerInvariant(character);
        });
    }

    private static string NormalizeName(string value) =>
        value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? value[..^4] : value;

}
