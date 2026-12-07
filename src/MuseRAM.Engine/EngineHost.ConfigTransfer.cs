using MuseRAM.Engine.ConfigSync;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal ConfigTransferResult TransferConfiguration(ConfigTransferCommand command)
    {
        var directory = Path.GetDirectoryName(_settingsStore.SettingsFile)!;
        try
        {
            switch (command.Action)
            {
                case ConfigTransferAction.LoadState: return new(true, State: SyncStateStore.Load(directory));
                case ConfigTransferAction.SaveState when command.State is { } state:
                    var saved = SyncStateStore.Save(directory, state);
                    if (!saved) _diagnosticLog.Warning("Settings were saved, but sync-state.json could not be saved. The next transfer will retry.");
                    return new(saved);
                case ConfigTransferAction.CreateBackup:
                    return new(true, Path: ConfigBackups.Create(directory,
                        ConfigSettingsTransfer.Serialize(_settings, Path.GetTempPath()), command.At ?? DateTimeOffset.UtcNow, "import",
                        (path, error) => _diagnosticLog.Warning($"Unable to retire settings backup: {path}", error)));
                case ConfigTransferAction.ListBackups: return new(true, Backups: ConfigBackups.List(directory).ToArray());
                case ConfigTransferAction.GetRestorePoint: return new(true, Path: ConfigBackups.GetRestorePoint(directory));
                case ConfigTransferAction.ReadBackup:
                    // Never accept an arbitrary client path into the engine data directory.
                    var backup = ConfigBackups.List(directory).Single(item => string.Equals(item.Path, command.BackupPath, StringComparison.OrdinalIgnoreCase));
                    return new(true, Contents: File.ReadAllText(backup.Path));
                case ConfigTransferAction.ClearRestorePoint:
                    ConfigBackups.ClearRestorePoint(directory);
                    return new(true);
                case ConfigTransferAction.EnsureDataDirectory:
                    Directory.CreateDirectory(directory);
                    return new(true, Path: directory);
                default: return new(false, Error: "Invalid configuration transfer command.");
            }
        }
        catch (Exception exception)
        {
            if (command.Action == ConfigTransferAction.ClearRestorePoint)
                _diagnosticLog.Warning("Settings were restored, but the recovery pointer could not be cleared. It will be validated on the next restore.", exception);
            return new(false, Error: exception.Message, ErrorType: exception.GetType().Name);
        }
    }
}
