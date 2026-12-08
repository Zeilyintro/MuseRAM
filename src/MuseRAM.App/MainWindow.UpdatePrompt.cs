using System.Windows;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

/// <summary>
/// Offers an update the engine's automatic check found: the dialog pops shortly after the window
/// shows. The tray stays quiet (its menu gets an "update available" item instead). "Not this
/// version" lasts until a newer one; "later" lasts until the engine restarts; the tray menu item
/// always opens the dialog.
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan UpdatePromptDelay = TimeSpan.FromSeconds(1.5);
    private string? _engineUpdateVersion;
    private string? _updatePromptedVersion;
    private bool _updatePromptForced;
    private bool _updatePromptScheduled;
    private bool _updatePromptWaitingForIdle;
    private bool _updateDialogOpen;

    private void InitializeUpdatePrompt()
    {
        IsVisibleChanged += (_, _) => { if (IsVisible) ScheduleUpdatePrompt(); };
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) ScheduleUpdatePrompt(); };
        ScheduleUpdatePrompt();
    }

    /// <summary>Tray menu "update available": open the dialog even after "later".</summary>
    private void RequestUpdatePrompt()
    {
        _updatePromptForced = true;
        ScheduleUpdatePrompt();
    }

    /// <summary>Called for every engine snapshot.</summary>
    private void ApplyEngineUpdate(EngineCoreSnapshot snapshot)
    {
        if (_updatePromptWaitingForIdle && !snapshot.IsBusy)
        {
            _updatePromptWaitingForIdle = false;
            ScheduleUpdatePrompt();
        }
        var asset = snapshot.AvailableUpdate;
        var version = asset?.Version.ToString();
        if (version == _engineUpdateVersion) return;
        _engineUpdateVersion = version;
        // A newer result from a manual check in this window wins over the engine's.
        if (asset is null || (_availableUpdate is { } current && current.Version > asset.Version)) return;
        _availableUpdate = asset;
        _diagnosticLog.Info($"Engine reported an available update. Version={version}, Visible={IsVisible}.");
        RefreshOverviewAttention();
        ScheduleUpdatePrompt();
    }

    private void ScheduleUpdatePrompt()
    {
        if (_updatePromptScheduled || _availableUpdate is null) return;
        _updatePromptScheduled = true;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            // Let the window finish showing before a dialog takes the focus.
            await Task.Delay(UpdatePromptDelay);
            _updatePromptScheduled = false;
            await TryPromptUpdateAsync();
        });
    }

    private async Task TryPromptUpdateAsync()
    {
        if (_availableUpdate is not { } asset || _updateDialogOpen || _exitRequested ||
            !IsVisible || WindowState == WindowState.Minimized) return;
        var version = asset.Version.ToString();
        if (!_updatePromptForced)
        {
            if (!UpdateCheckPolicy.IsAutomatic(_settings.UpdateCheckFrequency) || _updatePromptedVersion == version) return;
            var engineStartedAt = _engineClient?.LatestSnapshot?.EngineStartedAt ?? DateTimeOffset.MinValue;
            if (!UpdateCheckPolicy.ShouldPrompt(asset.Version, _settings.SuppressedUpdateVersion,
                    _settings.UpdatePromptDeferredVersion, _settings.UpdatePromptDeferredUtc, engineStartedAt)) return;
        }
        if (_state.IsBusy)
        {
            _updatePromptWaitingForIdle = true;
            return;
        }
        _updatePromptForced = false;
        _updatePromptedVersion = version;
        _updateDialogOpen = true;
        try { await HandleAvailableUpdateAsync(asset); }
        finally { _updateDialogOpen = false; }
    }
}
