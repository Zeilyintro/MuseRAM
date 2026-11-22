using System.IO;

namespace MuseRAM.App;

public enum BenefitLearningSort
{
    Recent,
    WorkingSet,
    Rebound,
    Name
}

/// <summary>
/// Display order, search and same-name disambiguation for the benefit learning list. Learning
/// data is keyed by install folder, so an app whose folder carries its version (Codex, EA
/// Desktop, MSIX packages) leaves one entry per version, and different programs can share an
/// executable name (chrome, node). Only the display changes here; no learning identity does.
/// </summary>
public static class BenefitLearningListView
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(14);

    private static readonly HashSet<string> GenericFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "program files", "program files (x86)", "programdata", "users", "appdata", "local", "roaming",
        "locallow", "windows", "system32", "syswow64", "windowsapps", "common files", "bin", "app",
        "application", "apps", "programs", "packages", "temp", "x64", "x86", "win64", "current", "resources"
    };

    public static BenefitLearningSort ParseSort(string? value) =>
        Enum.TryParse<BenefitLearningSort>(value, ignoreCase: true, out var sort) ? sort : BenefitLearningSort.Recent;

    private static readonly System.Text.RegularExpressions.Regex VersionPattern =
        new(@"\d+(\.\d+){2,3}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Digits =
        new(@"\d+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <param name="staleFormat">"Old version · last seen {0}".</param>
    /// <param name="folderFormat">"In {0}".</param>
    /// <param name="versionFormat">"Version {0}", used when the telling folder carries a version number.</param>
    public static IReadOnlyList<BenefitLearningRow> Annotate(
        IReadOnlyList<BenefitLearningRow> rows,
        DateTimeOffset now,
        Func<string, bool> fileExists,
        string staleFormat,
        string folderFormat,
        string versionFormat = "{0}")
    {
        var result = rows.ToArray();
        var groups = Enumerable.Range(0, result.Length)
            .GroupBy(index => result[index].Application, StringComparer.CurrentCultureIgnoreCase)
            .Where(group => group.Count() > 1);
        foreach (var group in groups)
        {
            var indexes = group.ToArray();
            var newest = indexes.Max(index => result[index].RecentAt);
            var stale = indexes.Where(index => IsStale(result[index], newest, now, fileExists)).ToHashSet();
            var current = indexes.Where(index => !stale.Contains(index)).ToArray();
            foreach (var index in stale)
            {
                result[index] = result[index] with
                {
                    IsStale = true,
                    NameHint = string.Format(staleFormat, result[index].RecentAt.LocalDateTime)
                };
            }
            if (current.Length < 2) continue;
            var folders = current.ToDictionary(
                index => index,
                index => DistinguishingFolder(
                    result[index].ExecutablePath,
                    current.Where(other => other != index).Select(other => result[other].ExecutablePath)));
            foreach (var index in current)
            {
                var folder = folders[index];
                if (folder.Length == 0) continue;
                // Versioned install folders (MSIX packages, EA Desktop) are long and differ from a
                // sibling only in the version, which is then the part worth showing.
                var version = VersionPattern.Match(folder);
                // Same folder name once every digit is gone: only numbers (versions) set them apart.
                var skeleton = Digits.Replace(folder, string.Empty);
                var onlyVersionDiffers = version.Success && current.Any(other =>
                    other != index &&
                    string.Equals(Digits.Replace(folders[other], string.Empty), skeleton, StringComparison.OrdinalIgnoreCase));
                result[index] = result[index] with
                {
                    NameHint = onlyVersionDiffers
                        ? string.Format(versionFormat, version.Value)
                        : string.Format(folderFormat, folder)
                };
            }
        }
        return result;
    }

    public static IReadOnlyList<BenefitLearningRow> Arrange(
        IEnumerable<BenefitLearningRow> rows,
        BenefitLearningSort sort,
        string? search)
    {
        var query = rows;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            query = query.Where(row =>
                row.Application.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
                row.ExecutablePath.Contains(text, StringComparison.OrdinalIgnoreCase));
        }
        // Old versions always go last, whatever the order.
        var ordered = query.OrderBy(row => row.IsStale);
        ordered = sort switch
        {
            BenefitLearningSort.WorkingSet => ordered.ThenByDescending(row => row.LearnedWorkingSetBytes),
            BenefitLearningSort.Rebound => ordered.ThenByDescending(row => row.ReboundPercent),
            BenefitLearningSort.Name => ordered,
            _ => ordered.ThenByDescending(row => row.RecentAt)
        };
        return ordered
            .ThenBy(row => row.Application, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.NameHint, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static bool IsStale(
        BenefitLearningRow row,
        DateTimeOffset newestInGroup,
        DateTimeOffset now,
        Func<string, bool> fileExists) =>
        !row.IsRunning &&
        row.RecentAt < newestInGroup &&
        now - row.RecentAt > StaleAfter &&
        !string.IsNullOrWhiteSpace(row.ExecutablePath) &&
        !fileExists(row.ExecutablePath);

    /// <summary>
    /// The first meaningful folder (from the drive down) that the other paths do not share, plus
    /// the folder under it: "Google\Chrome" vs "Adobe\Creative Cloud Libraries".
    /// </summary>
    internal static string DistinguishingFolder(string path, IEnumerable<string> otherPaths)
    {
        var segments = Folders(path);
        if (segments.Length == 0) return string.Empty;
        var others = otherPaths.Select(other => Folders(other).ToHashSet(StringComparer.OrdinalIgnoreCase)).ToArray();
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (IsGeneric(segment) || others.All(other => other.Contains(segment))) continue;
            var next = index + 1 < segments.Length && !IsGeneric(segments[index + 1])
                ? "\\" + segments[index + 1]
                : string.Empty;
            return segment + next;
        }
        return segments[^1];
    }

    // The user's own profile folder says nothing about which program it is.
    private static bool IsGeneric(string segment) =>
        GenericFolders.Contains(segment) ||
        string.Equals(segment, Environment.UserName, StringComparison.OrdinalIgnoreCase);

    private static string[] Folders(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Array.Empty<string>();
        string? directory;
        try { directory = Path.GetDirectoryName(path); }
        catch (ArgumentException) { return Array.Empty<string>(); }
        if (string.IsNullOrEmpty(directory)) return Array.Empty<string>();
        var segments = directory
            .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => !segment.EndsWith(':'))
            .ToList();
        // The profile folder under "Users" names the person, not the program.
        var users = segments.FindIndex(segment => string.Equals(segment, "users", StringComparison.OrdinalIgnoreCase));
        if (users >= 0 && users + 1 < segments.Count) segments.RemoveAt(users + 1);
        return segments.ToArray();
    }
}
