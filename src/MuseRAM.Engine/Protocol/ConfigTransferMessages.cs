using MuseRAM.Engine.ConfigSync;

namespace MuseRAM.Engine.Protocol;

public enum ConfigTransferAction { LoadState, SaveState, CreateBackup, ListBackups, GetRestorePoint, ReadBackup, ClearRestorePoint, EnsureDataDirectory }
public sealed record ConfigTransferCommand(ConfigTransferAction Action, SyncState? State = null,
    DateTimeOffset? At = null, string? BackupPath = null);
public sealed record ConfigTransferResult(bool Success, SyncState? State = null, string? Path = null,
    ConfigBackupInfo[]? Backups = null, string? Contents = null, string? Error = null, string? ErrorType = null);
