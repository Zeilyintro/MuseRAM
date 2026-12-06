namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private bool _settingsWriteAvailable;

    internal bool SettingsWriteAvailable { get => _settingsWriteAvailable; set => _settingsWriteAvailable = value; }

    public LocalSettingsTransactionResult TryUpdateSettings(Action<LocalSettings> mutate)
    {
        var result = LocalSettingsTransaction.TryCommit(_settings, mutate, _settingsStore.Save);
        if (result.Succeeded)
        {
            _settingsWriteAvailable = true;
            Settings = result.Settings;
        }
        else
        {
            _settingsWriteAvailable = false;
            _diagnosticLog.Error("Unable to save settings.", result.Error!);
            NotifyCoreSnapshot(Protocol.EngineSnapshotReason.StateChanged);
        }
        return result;
    }
}
