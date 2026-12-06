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
            _settings = result.Settings;
            _settingsWriteAvailable = true;
        }
        else
        {
            _settingsWriteAvailable = false;
        }
        return result;
    }
}
