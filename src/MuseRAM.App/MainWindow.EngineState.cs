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
        var version = ++_learningQueryVersion;
        var response = await _engineClient!.GetLearningAsync();
        if (version != _learningQueryVersion || _exitRequested || response.Learning is not { } data) return;
        AcceptLearning(data);
        UpdateBenefitLearningStatus();
        if (SmoothScroll.IsGliding) _sampleRefreshDeferred = true;
        else RefreshProtectedList();
    }

    private async void RefreshHistoryData()
    {
        var response = await _engineClient!.GetActivityHistoryAsync();
        if (_exitRequested || response.History is not { } history) return;
        _activityHistory = history;
        RefreshActivityHistory();
    }
}
