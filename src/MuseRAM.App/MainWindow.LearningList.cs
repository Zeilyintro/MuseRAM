using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MuseRAM.Core;

namespace MuseRAM.App;

// Benefit learning list: sort order (remembered), search, same-name hints and old-version
// cleanup. The learning data itself is unchanged; see BenefitLearningListView.
public partial class MainWindow
{
    private string _learningSearchText = string.Empty;

    private static DateTimeOffset LaterOf(DateTimeOffset first, DateTimeOffset second) => first >= second ? first : second;

    private BenefitLearningSort CurrentLearningSort => BenefitLearningListView.ParseSort(_settings.BenefitLearningSort);

    private IReadOnlyList<BenefitLearningRow> AnnotateBenefitLearningRows(IEnumerable<BenefitLearningRow> rows) =>
        BenefitLearningListView.Annotate(
            rows.ToArray(),
            DateTimeOffset.Now,
            File.Exists,
            T("LearningStaleVersionFormat"),
            T("LearningFolderHintFormat"),
            T("LearningVersionHintFormat"));

    private IReadOnlyList<BenefitLearningRow> ArrangeBenefitLearningRows(IEnumerable<BenefitLearningRow> rows) =>
        BenefitLearningListView.Arrange(AnnotateBenefitLearningRows(rows), CurrentLearningSort, _learningSearchText);

    private async void LearningSort_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag }) return;
        var sort = BenefitLearningListView.ParseSort(tag);
        // Saving can fail (read-only folder); the list still follows the click for this session.
        if (!await TryUpdateSettingsAsync(settings => settings.BenefitLearningSort = sort.ToString()))
            _settings.BenefitLearningSort = sort.ToString();
        SyncLearningSortButtons(animate: true);
        RefreshBenefitLearningAnalysis();
        if (BenefitLearningList.Template.FindName("BenefitLearningScroller", BenefitLearningList) is ScrollViewer scroller)
            scroller.ScrollToTop();
    }

    private void SyncLearningSortButtons(bool animate)
    {
        var sort = CurrentLearningSort;
        var buttons = new (ToggleButton Button, BenefitLearningSort Sort)[]
        {
            (LearningSortRecentButton, BenefitLearningSort.Recent),
            (LearningSortWorkingSetButton, BenefitLearningSort.WorkingSet),
            (LearningSortReboundButton, BenefitLearningSort.Rebound),
            (LearningSortNameButton, BenefitLearningSort.Name)
        };
        foreach (var (button, value) in buttons) button.IsChecked = value == sort;
        SegmentIndicator.MoveTo(LearningSortIndicator, buttons.First(pair => pair.Sort == sort).Button, animate);
    }

    private void LearningSearchBox_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        _learningSearchText = LearningSearchBox.Text;
        RefreshBenefitLearningAnalysis();
    }

    private IReadOnlyList<BenefitLearningRow> StaleLearningRows() =>
        AnnotateBenefitLearningRows(CreateBenefitLearningRows()).Where(row => row.IsStale).ToArray();

    private void LearningMoreMenu_OnOpened(object sender, RoutedEventArgs e)
    {
        var count = StaleLearningRows().Count;
        ClearStaleLearningMenuItem.Header = count > 0 ? TF("ClearStaleLearningFormat", count) : T("ClearStaleLearning");
        ClearStaleLearningMenuItem.IsEnabled = count > 0 && !_state.IsBusy;
    }

    /// <summary>Removes learning records of old versions only (fixed anchors and settings stay).</summary>
    private void ClearStaleLearning_OnClick(object sender, RoutedEventArgs e)
    {
        var stale = StaleLearningRows();
        if (stale.Count == 0) return;
        var names = string.Join("、", stale.Select(row => row.Application).Distinct(StringComparer.CurrentCultureIgnoreCase).Take(8));
        var confirmation = ShowThemedMessage(
            T("ClearStaleLearning"),
            TF("ClearStaleLearningConfirmFormat", stale.Count, names),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            affirmativeText: T("DialogClear"),
            negativeText: T("Cancel"),
            destructiveAffirmative: true);
        if (confirmation != MessageBoxResult.Yes) return;
        var removed = 0;
        foreach (var row in stale)
        {
            var records = _applicationBackoffTracker.LearningRecords
                .Where(record => string.Equals(record.FamilyKey, row.FamilyKey, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var suggestionIds = records
                .Where(record => !string.IsNullOrWhiteSpace(record.ComponentKey))
                .Select(ProtectionSuggestionPolicy.SuggestionId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_applicationBackoffTracker.RemoveLearningForFamily(row.FamilyKey) == 0) continue;
            removed++;
            _dismissedSuggestionIds.RemoveWhere(suggestionIds.Contains);
        }
        if (removed == 0) return;
        var staleKeys = stale.Select(row => row.FamilyKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _displayedProtectionSuggestions = _displayedProtectionSuggestions
            .Where(suggestion => !staleKeys.Contains(suggestion.FamilyKey))
            .ToArray();
        SaveBenefitLearning();
        UpdateBenefitLearningStatus();
        RefreshBenefitLearningAnalysis();
        _state.Status = TF("ClearStaleLearningDoneFormat", removed);
    }
}
