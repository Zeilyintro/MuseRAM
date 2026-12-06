using MuseRAM.Core;
using MuseRAM.Engine.ConfigSync;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    // Overrides are instance-scoped test seams. Production always uses the existing store/registration.
    internal Action<LocalSettings>? PersistSettingsOverride { get; set; }
    internal Action<bool> ApplyStartupPreference { get; set; } = StartupRegistration.SetEnabled;
    internal Func<bool> ReadStartupPreference { get; set; } = StartupRegistration.IsEnabled;
    private void PersistSettings(LocalSettings settings)
    {
        if (PersistSettingsOverride is { } persist) { persist(settings); _settingsCommandRevision++; }
        else _settingsStore.Save(settings);
    }

    internal SettingsCommandResult UpdateSettings(UpdateSettingsCommand command, EngineRuntime runtime)
    {
        if (command.Patch is null || command.Effects is null || command.Effects.Any(effect => !ValidSettingsEffect(effect)))
            return new(SettingsResultCode.InvalidRequest, SettingsRevision, Error: "Invalid settings effect.");
        var stale = command.BaseRevision < SettingsRevision;
        if (stale) _diagnosticLog.Info($"Settings patch base revision {command.BaseRevision} is older than current revision {SettingsRevision}; applying changed fields to current settings.");
        var result = LocalSettingsTransaction.TryCommit(_settings, target =>
        {
            var patched = SettingsMergePatch.Apply(target, command.Patch);
            foreach (var property in typeof(LocalSettings).GetProperties().Where(property => property.CanWrite))
                property.SetValue(target, property.GetValue(patched));
        }, PersistSettings);
        if (!result.Succeeded)
        {
            _settingsWriteAvailable = false;
            _diagnosticLog.Error("Unable to save settings.", result.Error!);
            NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
            return new(SettingsResultCode.PersistenceFailed, SettingsRevision, Error: result.Error!.Message,
                PersistenceError: result.Error.Message, AppliedToNewerRevision: stale);
        }
        _settings = result.Settings;
        _settingsWriteAvailable = true;
        foreach (var effect in command.Effects) ApplySettingsEffect(effect, runtime);
        NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
        return SettingsSuccess(stale);
    }

    private SettingsCommandResult SettingsSuccess(bool stale = false) => new(SettingsResultCode.Success,
        SettingsRevision, EngineMessageCodec.CopySettings(_settings), AppliedToNewerRevision: stale, WriteAvailable: _settingsWriteAvailable);

    internal SettingsCommandResult SetStartWithWindows(bool requested)
    {
        var committed = _settings;
        var result = StartupPreferenceTransaction.TryCommit(_settings.StartWithWindows, requested,
            ApplyStartupPreference, ReadStartupPreference, value =>
            {
                var saved = LocalSettingsTransaction.TryCommit(_settings, settings => settings.StartWithWindows = value, PersistSettings);
                if (!saved.Succeeded) throw saved.Error!;
                committed = saved.Settings;
            });
        if (result.Succeeded)
        {
            _settings = committed;
            NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
            return SettingsSuccess();
        }
        if (result.RegistrationError is { } registration)
            _diagnosticLog.Warning("Unable to update startup registration.", registration);
        if (result.PersistenceError is { } persistence)
        {
            _diagnosticLog.Error("Unable to save settings.", persistence);
        }
        if (result.CompensationError is { } compensation)
            _diagnosticLog.Error("Unable to restore the previous startup registration.", compensation);
        NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
        return new(result.CompensationError is not null ? SettingsResultCode.CompensationFailed :
            result.RegistrationError is not null ? SettingsResultCode.RegistrationFailed : SettingsResultCode.PersistenceFailed,
            SettingsRevision, Error: (result.CompensationError ?? result.RegistrationError ?? result.PersistenceError)!.Message,
            RegistrationError: result.RegistrationError?.Message, PersistenceError: result.PersistenceError?.Message,
            CompensationError: result.CompensationError?.Message, WriteAvailable: _settingsWriteAvailable);
    }

    internal SettingsCommandResult ReplaceSettings(ReplaceSettingsCommand command, EngineRuntime runtime)
    {
        var previous = _settings;
        LocalSettingsTransactionResult result;
        try
        {
            var directory = System.IO.Path.GetDirectoryName(_settingsStore.SettingsFile)!;
            result = command.ImportBackupPath is null
                ? ConfigSettingsTransfer.Commit(_settings, command.Settings, PersistSettings)
                : ConfigSettingsTransfer.CommitImport(_settings, command.Settings, directory, command.ImportBackupPath, PersistSettings);
        }
        catch (Exception exception) { result = new(previous, exception); }
        if (!result.Succeeded)
        {
            _diagnosticLog.Error("Unable to save imported settings.", result.Error!);
            return new(SettingsResultCode.PersistenceFailed, SettingsRevision, Error: result.Error!.Message, WriteAvailable: _settingsWriteAvailable);
        }
        _settings = result.Settings;
        _settingsWriteAvailable = true;
        try
        {
            var changes = ConfigRuntimeChanges.Compute(previous, _settings);
            var now = DateTimeOffset.UtcNow;
            if (changes.ResetScheduledOptimizationAnchor) _scheduledOptimizationAnchor = now;
            if (changes.ResetGlobalReclaimIntervalAnchor) _globalReclaimIntervalAnchor = now;
            if (changes.RecomputeGlobalReclaimStartupDelay)
            {
                _globalReclaimStartupDelayEligibilityInitialized = true;
                _globalReclaimStartupDelayCompleted = !_settings.GlobalReclaimStartupDelayEnabled ||
                    WasStartupDelayAlreadyMissed(_settings.GlobalReclaimStartupDelayMinutes, runtime.MuseRamStartedAt);
            }
            if (changes.ResetLongIdleOptimization)
            {
                _lastSuccessfulOptimizationAt = now;
                _lastLongIdleEvaluationAt = null;
            }
            if (changes.LiftBackgroundMemoryCaps) ReportMemoryCapActions(_memoryCaps.LiftAll(MemoryCapLiftReason.Disabled));
            runtime.UpdateMonitoringInterval();
        }
        catch (Exception exception)
        {
            _diagnosticLog.Error("Settings were committed, but runtime changes could not be fully applied.", exception);
        }
        NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
        return SettingsSuccess();
    }

    internal LongIdleStatusResult GetLongIdleStatus()
    {
        var presence = ObserveLongIdlePresence();
        var automatic = _settings.ResolveOptimizationSettings(manual: false);
        var minutes = LongIdleOptimizationPolicy.NormalizeMinutes(_settings.LongIdleOptimizationMinutes);
        var evaluation = LongIdleOptimizationPolicy.Evaluate(presence, minutes,
            OptimizationPlanner.HasMemoryPressure(_currentMemory, automatic), CanRunUnattendedOptimization(),
            _awayEpisode.AlreadyOptimizedThisAway);
        var remaining = _automaticOptimizationSafetyAnchor is { } anchor
            ? automatic.AutoCooldown - (DateTimeOffset.UtcNow - anchor) : TimeSpan.Zero;
        return new(evaluation, minutes, presence.InputIdle.TotalMinutes, remaining.TotalSeconds);
    }

    internal SettingsCommandResult SynchronizeStartupRegistration()
    {
        if (SettingsLoad.ErrorMessage is not null) return SettingsSuccess();
        try
        {
            if (_settings.StartWithWindows)
            {
                if (StartupRegistration.RepairEnabledPath())
                    _diagnosticLog.Info("Updated Windows startup registration to the current executable path.");
                if (!StartupRegistration.IsEnabled())
                    throw new InvalidOperationException("Windows did not retain the MuseRAM logon task.");
            }
            else
            {
                StartupRegistration.SetEnabled(false);
                if (StartupRegistration.IsEnabled())
                    throw new InvalidOperationException("Windows did not remove the MuseRAM logon task.");
            }
            return SettingsSuccess();
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to synchronize Windows startup registration.", exception);
            return new(SettingsResultCode.RegistrationFailed, SettingsRevision, Error: exception.Message);
        }
    }

    private static bool ValidSettingsEffect(SettingsEffect? effect) => effect is not null && Enum.IsDefined(effect.Kind) &&
        (effect.Kind != SettingsEffectKind.ResetRuleExecution || !string.IsNullOrWhiteSpace(effect.RuleId)) &&
        (effect.Kind != SettingsEffectKind.ResetRuleTargetExecution || effect.Rule is not null && effect.Target is not null);

    private void ApplySettingsEffect(SettingsEffect effect, EngineRuntime runtime)
    {
        switch (effect.Kind)
        {
            case SettingsEffectKind.ResetScheduledOptimizationAnchor: _scheduledOptimizationAnchor = DateTimeOffset.UtcNow; break;
            case SettingsEffectKind.ResetGlobalReclaimIntervalAnchor: _globalReclaimIntervalAnchor = DateTimeOffset.UtcNow; break;
            case SettingsEffectKind.RecomputeGlobalReclaimStartupDelay:
                _globalReclaimStartupDelayCompleted = !_settings.GlobalReclaimStartupDelayEnabled ||
                    WasStartupDelayAlreadyMissed(_settings.GlobalReclaimStartupDelayMinutes, runtime.MuseRamStartedAt); break;
            case SettingsEffectKind.ResetLongIdleEvaluation:
                _lastSuccessfulOptimizationAt = DateTimeOffset.UtcNow;
                _lastLongIdleEvaluationAt = null; break;
            case SettingsEffectKind.LiftBackgroundMemoryCaps:
                ReportMemoryCapActions(_memoryCaps.LiftAll(MemoryCapLiftReason.Disabled)); break;
            case SettingsEffectKind.ResetRuleExecution:
                _applicationRuleRuntime.ResetExecutionForRule(effect.RuleId!);
                _applicationRuleStates.Remove(effect.RuleId!); break;
            case SettingsEffectKind.ResetRuleTargetExecution:
                _applicationRuleRuntime.ResetExecutionForTarget(effect.Rule!, effect.Target!); break;
            case SettingsEffectKind.UpdateMonitoringInterval: runtime.UpdateMonitoringInterval(); break;
            case SettingsEffectKind.DiagnosticCollectionChanged:
                ResetPreviewTransitions();
                _lastCandidateCalibrations.Clear();
                _lastLargeMemoryOpportunityAt = null;
                Interlocked.Increment(ref _calibrationWriteGeneration);
                if (!_settings.DiagnosticDataCollectionEnabled)
                {
                    _activityThresholdShadowTracker.Reset();
                    _activityThresholdShadowStates = Array.Empty<ActivityThresholdShadowState>();
                }
                break;
            case SettingsEffectKind.RuntimeProgressPersistenceChanged:
                _pendingRuntimeActivities.Clear();
                _pendingRuntimeTrimHistory.Clear();
                if (_settings.RuntimeProgressPersistenceEnabled)
                {
                    _lastRuntimeProgressSaveAt = null;
                    SaveRuntimeProgressIfDue(runtime, force: true);
                }
                else
                {
                    runtime.RestoredSessionUptime = TimeSpan.Zero;
                    try { _runtimeProgressStore.Delete(); }
                    catch (Exception exception) { _diagnosticLog.Warning("Unable to remove runtime progress.", exception); }
                }
                break;
        }
    }
}
