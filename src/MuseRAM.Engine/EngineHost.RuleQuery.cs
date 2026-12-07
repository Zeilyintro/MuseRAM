using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal RuleDisplayState[] GetRuleStates(DateTimeOffset now)
    {
        return ApplicationOptimizationRuleSettings.Resolve(_settings).Select(rule =>
        {
            var state = _applicationRuleStates.GetValueOrDefault(rule.Id) ?? new ApplicationOptimizationRuleExecutionState();
            var next = RuleNextCheck(rule, ApplicationOptimizationRulePolicy.ResolveMatches(rule, _families), now);
            return new RuleDisplayState
            {
                Id = rule.Id, LastExecutionAt = state.LastExecutionAt,
                LastReleasedBytes = state.LastReleasedBytes, LastRetainedBytes = state.LastRetainedBytes,
                LastSkippedReason = state.LastSkippedReason, LastSkippedReasonCode = state.LastSkippedReasonCode,
                LastSkippedReasonArguments = state.LastSkippedReasonArguments?.ToArray(), NextCheckKey = next.Key, NextCheckAt = next.At
            };
        }).ToArray();
    }

    private (string Key, DateTimeOffset? At) RuleNextCheck(
        ApplicationOptimizationRule rule,
        IReadOnlyList<ApplicationOptimizationRuleTargetMatch> matches,
        DateTimeOffset now)
    {
        if (!rule.Enabled) return ("ApplicationRuleDisabled", null);
        if (matches.Count == 0) return ("ApplicationRuleNextTargetRunning", null);
        if (rule.TriggerMode == ApplicationOptimizationRuleTriggerMode.FollowAutomatic)
            return _settings.AutoOptimization
                ? ("ApplicationRuleNextAutomaticOptimization", null)
                : ("ApplicationRuleAutomaticOptimizationDisabled", null);

        var decisions = _applicationRuleRuntime.GetTargetDecisions(
            rule,
            _families,
            ApplicationRuleStartedAt(),
            now);
        var delayExecutionLimit = rule.RepeatIndefinitely
            ? int.MaxValue
            : Math.Clamp(rule.ExecutionCount, 1, 10);
        var delayTargetsRemain = (rule.Targets ?? new List<ApplicationOptimizationRuleTarget>())
            .Any(target => _applicationRuleRuntime.GetTargetState(rule, target).DelayExecutionsCompleted < delayExecutionLimit);
        if (rule.DelayTriggerEnabled && !delayTargetsRemain)
            return ("ApplicationRuleCompleted", null);

        DateTimeOffset? nextDelayAt = null;
        foreach (var decision in decisions)
        {
            var targetState = _applicationRuleRuntime.GetTargetState(rule, decision.Target);
            if (!rule.DelayTriggerEnabled || targetState.DelayExecutionsCompleted >= delayExecutionLimit)
                continue;

            var anchor = rule.DelayAnchor == ApplicationOptimizationDelayAnchor.MuseRamStartup
                ? ApplicationRuleStartedAt()
                : ApplicationRuleTargetStartedAt(
                    ApplicationOptimizationRulePolicy.ResolveLaunchProcesses(decision.Target, decision.Matches));
            if (anchor.HasValue)
            {
                var targetDueAt = anchor.Value.AddMinutes(Math.Clamp(rule.DelayMinutes, 1, 1440));
                if (targetState.LastDelayExecutionAt is { } lastDelayExecutionAt)
                    targetDueAt = new[]
                    {
                        targetDueAt,
                        lastDelayExecutionAt.AddMinutes(Math.Clamp(rule.ExecutionIntervalMinutes, 1, 1440))
                    }.Max();
                if (targetDueAt > now && (nextDelayAt is null || targetDueAt < nextDelayAt.Value))
                    nextDelayAt = targetDueAt;
            }
        }

        if (nextDelayAt is { } nextDueAt)
            return ("", nextDueAt);
        if (rule.WorkingSetTriggerEnabled && decisions.Any(decision =>
                decision.DelayDue && !decision.WorkingSetThresholdSatisfied))
            return ("ApplicationRuleNextWorkingSet", null);
        return ("ApplicationRuleNextRefresh", null);
    }

    private static DateTimeOffset? ApplicationRuleTargetStartedAt(
        IEnumerable<ProcessSnapshot> processes)
    {
        var starts = processes
            .Where(process => process.StartTimeFileTimeUtc is > 0)
            .Select(process =>
            {
                try { return DateTimeOffset.FromFileTime(process.StartTimeFileTimeUtc!.Value); }
                catch { return (DateTimeOffset?)null; }
            })
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .OrderBy(value => value)
            .ToArray();
        return starts.Length == 0 ? null : starts[0];
    }

}
