using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private ReboundData _reboundData = new([], [], false, TimeSpan.Zero, false, 0);
    private IReadOnlyList<ReboundHistoryRun> _reboundRunHistory => _reboundData.Runs;

    private async Task<bool> QueryReboundDataAsync(DateTimeOffset now, bool includeGlobal = false)
    {
        var response = await _engineClient!.GetReboundDataAsync(now, includeGlobal);
        if (_exitRequested || response.Rebound is not { } data) return false;
        _reboundData = data;
        return true;
    }

    private long _learningQueryVersion;
    private LearningData _learningData = new([], [], [], [], []);

    private void AcceptLearning(LearningData data)
    {
        _learningData = data;
        _dismissedSuggestionIds = data.DismissedSuggestionIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<StateCommandResult?> ChangeLearningAsync(LearningCommand command)
    {
        ++_learningQueryVersion;
        var response = await _engineClient!.ChangeLearningAsync(command);
        ++_learningQueryVersion;
        if (response.Learning is { } data) AcceptLearning(data);
        return response.StateResult;
    }

    private async Task<bool> QueryRuleStatesAsync()
    {
        var response = await _engineClient!.GetRuleStatesAsync();
        if (_exitRequested || response.Rules is not { } rules) return false;
        _applicationRuleStates = rules.ToDictionary(rule => rule.Id, StringComparer.OrdinalIgnoreCase);
        return true;
    }

    private async Task<bool> QueryLearningDataAsync()
    {
        var response = await _engineClient!.GetLearningAsync();
        if (_exitRequested || response.Learning is not { } data) return false;
        AcceptLearning(data);
        return true;
    }

    private async void RefreshLearningData()
    {
        if (DeferWhileHidden(HiddenStale.Learning)) return;
        var version = ++_learningQueryVersion;
        var response = await _engineClient!.GetLearningAsync();
        if (version != _learningQueryVersion || _exitRequested || response.Learning is not { } data) return;
        AcceptLearning(data);
        UpdateBenefitLearningStatus();
        if (SmoothScroll.IsGliding) _sampleRefreshDeferred = true;
        else RefreshProtectedList();
    }

    [Flags]
    private enum HiddenStale { None = 0, RuleStates = 1, Rebound = 2, Learning = 4, HealthBadge = 8, History = 16 }
    private HiddenStale _hiddenStale;

    // These events arrive after every observation (~3 s). Each answer is a full query (the learning
    // set alone is about 1 MB of JSON), and nothing outside the window shows the result, so while the
    // window is hidden only remember what changed and query once when it shows again.
    private bool DeferWhileHidden(HiddenStale kind)
    {
        if (IsVisible) return false;
        _hiddenStale |= kind;
        return true;
    }

    private void RefreshStateHiddenWhileAway()
    {
        var stale = _hiddenStale;
        _hiddenStale = HiddenStale.None;
        if (stale.HasFlag(HiddenStale.History)) RefreshHistoryData();
        if (stale.HasFlag(HiddenStale.HealthBadge)) RefreshHealthBadge();
        if (stale.HasFlag(HiddenStale.Learning)) RefreshLearningData();
        if (stale.HasFlag(HiddenStale.RuleStates))
        {
            RefreshProtectedList();
            RefreshApplicationRuleList();
        }
        if (stale.HasFlag(HiddenStale.Rebound)) UpdateApplicationReboundSummary();
    }

    private async void RefreshHistoryData()
    {
        if (DeferWhileHidden(HiddenStale.History)) return;
        var response = await _engineClient!.GetActivityHistoryAsync();
        if (_exitRequested || response.History is not { } history) return;
        _activityHistory = history;
        RefreshActivityHistory();
    }
}
