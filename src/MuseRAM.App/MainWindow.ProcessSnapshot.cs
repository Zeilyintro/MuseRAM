using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private EngineProcessSnapshot _processSnapshot = new();
    private ProcessSubscription _processSubscription = new();
    private LocalSettings ProcessDisplaySettings => _processSnapshot.Settings ?? _engineClient?.LatestSnapshot?.Settings ?? new();

    private void UpdateProcessSubscription(bool recordTransitions = true)
    {
        if (_engineClient is null) return;
        // Protection/rules/history/health also inspect running families; Custom does not.
        var subscription = new ProcessSubscription(IsVisible && _currentPageName != "CustomPage",
            IsVisible && _currentPageName == "OverviewPage",
            IsVisible && _currentPageName is "ProcessesPage" or "OverviewPage",
            IsVisible && SmoothScroll.IsGliding);
        if (subscription == _processSubscription) return;
        _processSubscription = subscription;
        _ = _engineClient.SetProcessSubscriptionAsync(subscription, recordTransitions);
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
