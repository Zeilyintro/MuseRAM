using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private void ApplyEngineEvent(EngineEvent notification)
    {
        if (_exitRequested) return;
        switch (notification.Code)
        {
            case EngineEventKind.ConnectionClosing:
                _engineClosing = true;
                if (IsInterfaceRole) CloseInterface();
                break;
            case EngineEventKind.ActivateInterface:
                if (notification.InterfaceOpen is { } opening) PresentInterface(opening);
                else RestoreFromExternalActivation();
                break;
            case EngineEventKind.ToggleFlyout:
                if (notification.InterfaceOpen is { } flyout) PresentInterface(flyout, toggle: true);
                break;
            case EngineEventKind.ContinueOptimization:
                RestoreFromExternalActivation();
                _ = SendOptimizationAsync(null, null);
                break;
            case EngineEventKind.HealthSampled:
                ApplyHealthSample(notification.HealthSample!);
                break;
            case EngineEventKind.HealthStored:
                RefreshHealthBadge();
                if (HealthPage.IsVisible) RefreshHealthReport();
                break;
            case EngineEventKind.RuleStatesChanged:
                if (DeferWhileHidden(HiddenStale.RuleStates)) break;
                RefreshProtectedList();
                RefreshApplicationRuleList();
                break;
            case EngineEventKind.ReboundHistoryChanged:
                if (DeferWhileHidden(HiddenStale.Rebound)) break;
                UpdateApplicationReboundSummary();
                break;
            case EngineEventKind.BenefitLearningChanged:
                if (DeferWhileHidden(HiddenStale.Learning)) break;
                RefreshLearningData();
                break;
            case EngineEventKind.Thawed:
                ApplyThawed(notification.Thawed!);
                break;
            case EngineEventKind.Status:
                _state.Status = EngineEventText(notification);
                break;
            case EngineEventKind.Plan:
                _state.Status = FormatPlan(notification.Plan!);
                break;
            case EngineEventKind.ResultFallback:
                _state.LastResult = T(notification.Detail!);
                break;
            case EngineEventKind.Metric:
                var text = notification.Bytes is { } value ? FormatMetricBytes(value) : "--";
                switch (notification.Detail)
                {
                    case "RecentTrim": _state.RecentTrim = text; break;
                    case "BoostNetGain": _state.BoostNetGain = text; break;
                    case "CumulativeTrim": _state.CumulativeTrim = text; break;
                    case "CumulativeNetGain": _state.CumulativeNetGain = text; break;
                }
                break;
            case EngineEventKind.Result:
                _state.LastResult = FormatOptimizationResult(new(notification.Result!.WorkingSetReductionBytes,
                    notification.Result.NetAvailableBytes));
                break;
            case EngineEventKind.ApplicationReboundSummary:
                UpdateApplicationReboundSummary();
                break;
            case EngineEventKind.HistoryAdded:
                RefreshHistoryData();
                break;
        }
    }

    private string EngineEventText(EngineEvent notification)
    {
        var args = notification.Arguments ?? Array.Empty<EngineTextArgument>();
        return args.Length == 0 ? T(notification.Detail!)
            : TF(notification.Detail!, args.Select(arg => arg.Format(T)).ToArray());
    }

    private string FormatPlan(EnginePlanSummary plan) => plan.Outcome switch
    {
        OptimizationPlanOutcome.LowMemoryPressure => T("PlanLowPressure"),
        OptimizationPlanOutcome.NoCandidates => T("PlanNoCandidates"),
        _ => TF("PlanCandidatesFormat", plan.CandidateCount)
    };

    private async Task SendOptimizationAsync(ProcessRow? row, ProtectedOptimizationTarget? protectedTarget)
    {
        if (_engineClient is null) return;
        var target = row is not null
            ? new OptimizationTargetIdentity(row.Family.Key, row.Name, row.Path)
            : protectedTarget is not null
                ? new OptimizationTargetIdentity(protectedTarget.FamilyKey, protectedTarget.DisplayName,
                    ProtectedExecutablePaths: protectedTarget.ExecutablePaths.ToArray()) : null;
        var response = await _engineClient.OptimizeAsync(new(target));
        if (response.Run is { Code: EngineRunResultCode.NeedsForegroundConfirmation } confirmation)
        {
            if (!ShowRiskConfirmation(T("ForegroundOptimizationConfirmTitle"),
                    TF("ForegroundOptimizationConfirmFormat", confirmation.TargetDisplayName), T("OptimizeThisApplication"))) return;
            response = await _engineClient.OptimizeAsync(new(confirmation.Target, ForegroundConfirmed: true));
        }
        if (response.Run is { Code: EngineRunResultCode.NoCandidates } empty)
            ShowNoCandidatesDialog(empty.TargetDisplayName is null ? null
                : FormatSelectedApplicationExclusion(empty.Plan!, empty.TargetDisplayName));
    }

    private string FormatSelectedApplicationExclusion(EnginePlanSummary plan, string applicationName) =>
        FormatSelectedApplicationExclusion(plan.ExclusionReasons.ToHashSet(), applicationName);

    private string? FormatRuleSkip(string? code, string? legacy, IReadOnlyList<string>? arguments = null) =>
        EngineRuleText.FormatSkip(code, arguments, legacy, _uiLanguage);
}
