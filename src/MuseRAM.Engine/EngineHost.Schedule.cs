using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private DateTimeOffset? _lastLongIdleEvaluationAt;
    private readonly IUserPresence _userPresence = new UserPresence();
    private readonly AwayEpisodeTracker _awayEpisode = new();
    private DateTimeOffset _globalReclaimIntervalAnchor = DateTimeOffset.UtcNow;
    private bool _globalReclaimStartupDelayCompleted;
    private bool _globalReclaimStartupDelayEligibilityInitialized;
    internal IUserPresence UserPresence => _userPresence;
    internal AwayEpisodeTracker AwayEpisode => _awayEpisode;
    internal DateTimeOffset? LastLongIdleEvaluationAt { get => _lastLongIdleEvaluationAt; set => _lastLongIdleEvaluationAt = value; }
    internal DateTimeOffset GlobalReclaimIntervalAnchor { get => _globalReclaimIntervalAnchor; set => _globalReclaimIntervalAnchor = value; }
    internal bool GlobalReclaimStartupDelayCompleted { get => _globalReclaimStartupDelayCompleted; set => _globalReclaimStartupDelayCompleted = value; }
    internal bool GlobalReclaimStartupDelayEligibilityInitialized { get => _globalReclaimStartupDelayEligibilityInitialized; set => _globalReclaimStartupDelayEligibilityInitialized = value; }

    internal async Task RunDueWorkAsync(
        IReadOnlyList<ApplicationOptimizationRule> applicationRules,
        IEngineScheduleHooks hooks)
    {
        using var allocation = MeasureAllocation(observe: false);
        if (!hooks.IsBusy)
        {
            var applicationRule = FindDueApplicationRule(applicationRules, DateTimeOffset.UtcNow, hooks);
            if (applicationRule is not null)
            {
                await RunOptimizationAsync(
                    manual: false,
                    snapshotAlreadyRefreshed: true,
                    applicationRule: applicationRule,
                    scheduled: false, hasExplicitTarget: false, longIdle: false,
                    protectedTarget: null, hooks: hooks.CreateRunHooks());
            }
            var scheduledOptimizationDue = applicationRule is null &&
                                           !IsScheduledOptimizationUnavailable() &&
                                           _settings.ScheduledOptimizationEnabled &&
                                           CanRunUnattendedOptimization() &&
                                           ScheduledOptimizationPolicy.IsDue(
                                               _scheduledOptimizationAnchor,
                                               DateTimeOffset.UtcNow,
                                               _settings.ScheduledOptimizationIntervalMinutes);
            if (scheduledOptimizationDue)
            {
                _scheduledOptimizationAnchor = DateTimeOffset.UtcNow;
                await RunOptimizationAsync(
                    manual: true,
                    scheduled: true,
                    snapshotAlreadyRefreshed: true,
                    hasExplicitTarget: false, longIdle: false, protectedTarget: null,
                    applicationRule: null, hooks: hooks.CreateRunHooks());
            }
            else if (IsGlobalReclaimDue(DateTimeOffset.UtcNow))
            {
                _globalReclaimIntervalAnchor = DateTimeOffset.UtcNow;
                _globalReclaimStartupDelayCompleted = true;
                await RunGlobalReclaimAsync(automatic: true, hooks.CreateRunHooks());
            }
            else if (applicationRule is null && _settings.AutoOptimization && CanRunUnattendedOptimization())
            {
                // Before the trim, so the trim's own before/after figures leave the clean out.
                await RunSystemCleanAsync(SystemCleanTrigger.Automatic, hooks.CreateRunHooks());
                await RunOptimizationAsync(manual: false, scheduled: false, snapshotAlreadyRefreshed: true,
                    hasExplicitTarget: false, longIdle: false, protectedTarget: null,
                    applicationRule: null, hooks: hooks.CreateRunHooks());
            }
            allocation.Complete("optimization");
            var automaticSettings = _settings.ResolveOptimizationSettings(manual: false);
            var longIdleNow = DateTimeOffset.UtcNow;
            var presence = ObserveLongIdlePresence();
            var longIdleEvaluation = _settings.LongIdleOptimizationEnabled
                ? LongIdleOptimizationPolicy.Evaluate(
                    presence,
                    _settings.LongIdleOptimizationMinutes,
                    OptimizationPlanner.HasMemoryPressure(_currentMemory, automaticSettings),
                    CanRunUnattendedOptimization(),
                    _awayEpisode.AlreadyOptimizedThisAway)
                : AwayOptimizationEvaluation.Disabled;
            var longIdleDue = longIdleEvaluation == AwayOptimizationEvaluation.Due &&
                              LongIdleOptimizationPolicy.CanEvaluate(
                                  _lastLongIdleEvaluationAt,
                                  longIdleNow);
            if (applicationRule is null && longIdleDue)
            {
                _lastLongIdleEvaluationAt = longIdleNow;
                await RunOptimizationAsync(
                    manual: false,
                    snapshotAlreadyRefreshed: true,
                    longIdle: true,
                    scheduled: false, hasExplicitTarget: false, protectedTarget: null,
                    applicationRule: null, hooks: hooks.CreateRunHooks());
            }
        }
        allocation.Complete("long idle");
        SaveRuntimeProgressIfDue(hooks.ObservationHooks);
        allocation.Complete("due persistence");
    }

    internal bool CanRunUnattendedOptimization()
    {
        var cooldown = _settings.ResolveOptimizationSettings(manual: false).AutoCooldown;
        return AutomaticOptimizationSafetyWindow.CanRun(
            _automaticOptimizationSafetyAnchor,
            DateTimeOffset.Now,
            cooldown);
    }

    internal bool IsGlobalReclaimDue(DateTimeOffset now)
    {
        if (_settings.GlobalReclaimStartupDelayEnabled && !_globalReclaimStartupDelayCompleted &&
            now - WindowsBootStartedAt() >= TimeSpan.FromMinutes(
                GlobalReclaimSchedulePolicy.NormalizeStartupDelay(
                    _settings.GlobalReclaimStartupDelayMinutes))) return true;
        return _settings.GlobalReclaimIntervalEnabled &&
               now - _globalReclaimIntervalAnchor >= TimeSpan.FromMinutes(
                   GlobalReclaimSchedulePolicy.NormalizeInterval(_settings.GlobalReclaimIntervalMinutes));
    }

    internal static DateTimeOffset WindowsBootStartedAt() =>
        DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

    internal void InitializeGlobalReclaimStartupDelayEligibility(DateTimeOffset museRamStartedAt)
    {
        if (_globalReclaimStartupDelayEligibilityInitialized) return;
        _globalReclaimStartupDelayEligibilityInitialized = true;
        _globalReclaimStartupDelayCompleted = !_settings.GlobalReclaimStartupDelayEnabled ||
                                              WasStartupDelayAlreadyMissed(
                                                  _settings.GlobalReclaimStartupDelayMinutes, museRamStartedAt);
    }

    internal bool WasStartupDelayAlreadyMissed(int delayMinutes, DateTimeOffset museRamStartedAt) =>
        museRamStartedAt > WindowsBootStartedAt().AddMinutes(
            GlobalReclaimSchedulePolicy.NormalizeStartupDelay(delayMinutes));

    internal UserPresenceSnapshot ObserveLongIdlePresence()
    {
        var presence = _userPresence.Read();
        _awayEpisode.Observe(presence, _settings.LongIdleOptimizationMinutes);
        if (presence.IsReliable && presence.InputIdle < TimeSpan.FromMinutes(
                LongIdleOptimizationPolicy.NormalizeMinutes(_settings.LongIdleOptimizationMinutes)))
            _lastLongIdleEvaluationAt = null;
        return presence;
    }

    internal bool IsScheduledOptimizationUnavailable()
    {
        var settings = _settings.ResolveOptimizationSettings(manual: false);
        return ScheduledOptimizationPolicy.IsUnavailable(
            _settings.AutoOptimization,
            settings.IgnoreMemoryPressureThreshold);
    }

    internal ApplicationOptimizationRule? FindDueApplicationRule(
        IReadOnlyList<ApplicationOptimizationRule> rules,
        DateTimeOffset now,
        IEngineScheduleHooks hooks)
    {
        foreach (var rule in rules.Where(rule => rule.Enabled))
        {
            if (_applicationRuleRuntime
                .GetTargetDecisions(rule, _families, hooks.ApplicationRuleMuseRamStartedAt(), now)
                .Any(decision => decision.IsDue)) return rule;
        }
        return null;
    }
}
