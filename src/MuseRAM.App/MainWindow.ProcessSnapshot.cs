using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private EngineProcessSnapshot _processSnapshot = new();
    private ProcessSubscription _processSubscription = new();
    private LocalSettings ProcessDisplaySettings => _processSnapshot.Settings ?? _engineClient?.CurrentSettings ?? new();

    private void UpdateProcessSubscription(bool recordTransitions = true)
    {
        if (_engineClient is null) return;
        var subscription = _trayFlyout?.IsVisible == true
            ? ProcessSubscriptionForPage(true, "OverviewPage", _historyAnalysisTab, SmoothScroll.IsGliding)
            : ProcessSubscriptionForPage(IsVisible, _currentPageName, _historyAnalysisTab, SmoothScroll.IsGliding);
        if (subscription == _processSubscription) return;
        _processSubscription = subscription;
        _ = _engineClient.SetProcessSubscriptionAsync(subscription, recordTransitions);
    }

    internal static ProcessSubscription ProcessSubscriptionForPage(bool visible, string page, string historyTab, bool gliding = false)
    {
        var processes = visible && (page is "OverviewPage" or "ProcessesPage" or "ProtectionPage" or
            "ApplicationRulesPage" or "HealthPage" || page == "HistoryPage" && historyTab == "Learning");
        return new(processes, visible && page == "OverviewPage",
            visible && page is "ProcessesPage" or "OverviewPage", processes && gliding);
    }

    private void RequestProcessRefresh()
    {
        UpdateProcessSubscription();
        if (_engineClient is not null && (_processSubscription.Processes || _processSubscription.Preview))
            _ = _engineClient.RefreshPreviewAsync();
    }

    private void ApplyProcessSnapshot(EngineProcessSnapshot snapshot)
    {
        if (_exitRequested) return;
        _processSnapshot = snapshot;
        if (SmoothScroll.IsGliding) _sampleRefreshDeferred = true;
        else
        {
            UpdateVisibleProcessCollections();
            if (IsVisible && _currentPageName == "ProtectionPage") RefreshProtectedList();
            if (IsVisible && _currentPageName == "ApplicationRulesPage") RefreshApplicationRuleList();
            if (IsVisible && _currentPageName == "HistoryPage" && _historyAnalysisTab == "Learning") RefreshBenefitLearningAnalysis();
        }
    }

    private EngineRowDisplay DisplayState(ProcessFamilySnapshot family, bool candidate = false, bool pause = false) =>
        _processSnapshot.Display.TryGetValue(family.Key, out var display)
            ? pause ? display.Pause ?? display.Row : candidate ? display.Candidate ?? display.Row : display.Row : new();

    private TimeSpan? PendingObservationRemaining(IEnumerable<string> componentKeys, DateTimeOffset now)
    {
        var deadlines = componentKeys.Where(_processSnapshot.PendingObservationDeadlines.ContainsKey)
            .Select(key => _processSnapshot.PendingObservationDeadlines[key]).ToArray();
        return deadlines.Length == 0 || deadlines.Max() <= now ? null : deadlines.Max() - now;
    }
}
