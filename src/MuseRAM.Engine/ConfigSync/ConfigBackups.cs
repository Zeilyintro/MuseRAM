using System.Globalization;
using System.IO;

namespace MuseRAM.Engine.ConfigSync;

public sealed record ConfigBackupInfo(string Path, DateTimeOffset CreatedAtUtc, string Reason);

public static class ConfigBackups
{
    public static string Create(string directory, string settingsJson, DateTimeOffset now, string reason,
        Action<string, Exception>? cleanupWarning = null)
        => Create(directory, path => AtomicSyncFile.Write(path, settingsJson, overwrite: false), now, reason, cleanupWarning);

    internal static string Create(string directory, LocalSettings settings, DateTimeOffset now, string reason,
        Action<string, Exception>? cleanupWarning = null) => Create(directory, path =>
        {
            var normalized = settings.DeepClone();
            ApplicationProtectionSettings.Normalize(normalized);
            ApplicationOptimizationRuleSettings.Normalize(normalized);
            normalized.SettingsVersion = SettingsSchema.CurrentVersion;
            AtomicSyncFile.Write(path, file => StreamingJson.Write(file, normalized, StorageJsonContext.Indented.LocalSettings), overwrite: false);
        }, now, reason, cleanupWarning);

    private static string Create(string directory, Action<string> write, DateTimeOffset now, string reason,
        Action<string, Exception>? cleanupWarning)
    {
        var root = Path.Combine(Path.GetFullPath(directory), "backups");
        Directory.CreateDirectory(root);
        var existing = List(directory);
        var recovery = GetRestorePoint(directory);
        var safeReason = new string(reason.Select(character => char.IsLetterOrDigit(character) || character == '-' ? character : '_').Take(60).ToArray());
        var stamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture);
        var path = Path.Combine(root, $"museram-settings-{stamp}-{Guid.NewGuid():N}-{safeReason}.json");
        write(path);
        var remaining = existing.Count + 1;
        // Only exact managed backup paths from the pre-create snapshot are eligible. A locked
        // file is retried on the next Create, while other old files can still be retired now.
        foreach (var retired in existing.Reverse())
        {
            if (remaining <= 10) break;
            if (string.Equals(retired.Path, recovery, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                File.Delete(retired.Path);
                remaining--;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                cleanupWarning?.Invoke(retired.Path, exception);
            }
        }
        if (!File.Exists(path)) throw new IOException("The new backup is missing.");
        return path;
    }

    /// <summary>The recovery point prepared before the latest attempted import, independent of timestamps.</summary>
    public static string? GetRestorePoint(string directory)
    {
        var root = Path.Combine(Path.GetFullPath(directory), "backups");
        var pointer = Path.Combine(root, "last-import.json");
        if (!File.Exists(pointer)) return null;
        var name = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(pointer), StorageJsonContext.Default.String);
        if (name is null) return null;
        if (name != Path.GetFileName(name) || !name.StartsWith("museram-settings-", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid import restore point.");
        return Path.Combine(root, name);
    }

    public static void SetRestorePoint(string directory, string backupPath)
    {
        var fullPath = Path.GetFullPath(backupPath);
        var root = Path.Combine(Path.GetFullPath(directory), "backups");
        if (!string.Equals(Path.GetDirectoryName(fullPath), root, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            throw new IOException("The import backup is unavailable.");
        AtomicSyncFile.Write(Path.Combine(root, "last-import.json"), System.Text.Json.JsonSerializer.Serialize(Path.GetFileName(fullPath), StorageJsonContext.Default.String));
    }

    public static void ClearRestorePoint(string directory) =>
        AtomicSyncFile.Write(Path.Combine(Path.GetFullPath(directory), "backups", "last-import.json"), "null");

    public static IReadOnlyList<ConfigBackupInfo> List(string directory)
    {
        var root = Path.Combine(Path.GetFullPath(directory), "backups");
        if (!Directory.Exists(root)) return Array.Empty<ConfigBackupInfo>();
        var result = new List<ConfigBackupInfo>();
        foreach (var path in Directory.EnumerateFiles(root, "museram-settings-*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            const string prefix = "museram-settings-";
            const int stampLength = 23;
            if (name.Length < prefix.Length + stampLength + 34 ||
                !DateTimeOffset.TryParseExact(name.Substring(prefix.Length, stampLength), "yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date) ||
                name[prefix.Length + stampLength] != '-' ||
                !Guid.TryParseExact(name.Substring(prefix.Length + stampLength + 1, 32), "N", out _) ||
                name[prefix.Length + stampLength + 33] != '-') continue;
            result.Add(new ConfigBackupInfo(path, date, name[(prefix.Length + stampLength + 34)..]));
        }
        return result.OrderByDescending(info => info.CreatedAtUtc).ThenByDescending(info => info.Path, StringComparer.Ordinal).ToArray();
    }

    public static string? ReadLatest(string directory)
    {
        var latest = List(directory).FirstOrDefault();
        return latest is null ? null : File.ReadAllText(latest.Path);
    }
}
