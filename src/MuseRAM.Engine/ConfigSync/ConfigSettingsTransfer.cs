using System.IO;

namespace MuseRAM.Engine.ConfigSync;

/// <summary>On-demand conversion through the application's settings store, using an injected scratch directory.</summary>
public static class ConfigSettingsTransfer
{
    /// <summary>Bind recovery before attempting persistence. A failed commit leaves a safe no-op recovery point.</summary>
    public static LocalSettingsTransactionResult CommitImport(
        LocalSettings current, LocalSettings replacement, string directory, string backupPath, Action<LocalSettings> persist)
    {
        ConfigBackups.SetRestorePoint(directory, backupPath);
        return Commit(current, replacement, persist);
    }

    /// <summary>
    /// Takes only the synchronized fields (and the protection mirror derived from them) from
    /// <paramref name="replacement"/>. Fields that belong to this PC keep their values in
    /// <paramref name="current"/>: the replacement may have been prepared earlier (the import preview
    /// waits for the user), and background work such as the update check can change them meanwhile.
    /// </summary>
    public static LocalSettingsTransactionResult Commit(
        LocalSettings current, LocalSettings replacement, Action<LocalSettings> persist) =>
        LocalSettingsTransaction.TryCommit(current, target =>
        {
            var copy = replacement.DeepClone();
            foreach (var field in SyncCatalog.Fields.Where(field =>
                         field.IsSynced || field.PropertyName == nameof(LocalSettings.ProtectedPaths)))
            {
                var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
                property.SetValue(target, property.GetValue(copy));
            }
        }, persist);

    public static string Serialize(LocalSettings settings, string scratchDirectory)
    {
        var path = Path.Combine(scratchDirectory, $"museram-settings-{Guid.NewGuid():N}.json");
        try
        {
            new LocalSettingsStore(path).Save(settings.DeepClone());
            return File.ReadAllText(path);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    public static LocalSettings Parse(string json, string scratchDirectory)
    {
        Directory.CreateDirectory(scratchDirectory);
        var path = Path.Combine(scratchDirectory, $"museram-settings-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            var load = new LocalSettingsStore(path).LoadWithStatus();
            if (load.ErrorMessage is { } error) throw new InvalidDataException(error);
            return load.Settings;
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    public static LocalSettings PrepareRestore(LocalSettings current, LocalSettings backup)
    {
        var restored = backup.DeepClone();
        // Resolve the backup's legacy mirror before considering any current-machine fields.
        restored.ApplicationProtectionRules = ApplicationProtectionSettings.Resolve(restored).ToList();
        var local = current.DeepClone();
        foreach (var field in SyncCatalog.Fields.Where(field => !field.IsSynced && field.PropertyName != nameof(LocalSettings.ProtectedPaths)))
        {
            var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
            property.SetValue(restored, property.GetValue(local));
        }
        return LocalSettingsStore.Normalize(restored);
    }
}
