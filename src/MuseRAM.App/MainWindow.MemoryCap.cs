using MuseRAM.Engine.Protocol;
using System.Windows;
using MuseRAM.Core;

namespace MuseRAM.App;

// Background memory cap (experimental, off by default). The decisions live in Core
// (BackgroundMemoryCapController); this part feeds it eligible programs each sampling round,
// lifts caps the moment a capped program comes to the foreground, and makes sure no cap outlives
// MuseRAM: caps are recorded in memory-caps.json and lifted on exit and on the next start.
public partial class MainWindow
{
    private async void BackgroundMemoryCapCheckBox_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        var requested = BackgroundMemoryCapCheckBox.IsChecked == true;
        if (!await TryUpdateSettingsAsync(settings => settings.BackgroundMemoryCapEnabled = requested, [.. (!requested ? new SettingsEffect[] { new(SettingsEffectKind.LiftBackgroundMemoryCaps) } : [])]))
        {
            _syncingControls = true;
            BackgroundMemoryCapCheckBox.IsChecked = _settings.BackgroundMemoryCapEnabled;
            _syncingControls = false;
            return;
        }
        RequestProcessRefresh();
    }

    private long? MemoryCapBytes(IReadOnlySet<string> componentKeys) => _processSnapshot.Caps
        .Where(pair => componentKeys.Contains(pair.Key)).Select(pair => (long?)pair.Value).FirstOrDefault();


}
