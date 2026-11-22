using MuseRAM.App;

namespace MuseRAM.App.Tests;

public sealed class BenefitLearningListViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 21, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void OldVersionsOfTheSameAppAreMarkedAndSortedLast()
    {
        var rows = new[]
        {
            Row("codex-old", "codex", @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\e78bad9887fa50cf\codex.exe", Now.AddDays(-12)),
            Row("codex-new", "codex", @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\9e1da79431da526b\codex.exe", Now.AddDays(-3)),
            Row("codex-oldest", "codex", @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\de8a38d2100ae498\codex.exe", Now.AddDays(-40)),
            Row("edge", "msedge", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", Now.AddDays(-30))
        };

        var annotated = BenefitLearningListView.Annotate(rows, Now, path => path.Contains("9e1da"), "old {0:MM-dd}", "in {0}");
        var arranged = BenefitLearningListView.Arrange(annotated, BenefitLearningSort.Recent, null);

        var oldest = annotated.Single(row => row.FamilyKey == "codex-oldest");
        Assert.True(oldest.IsStale);
        Assert.Equal("old 10-10", oldest.NameHint);
        // Only 12 days unseen: not old yet, so it keeps a folder hint instead.
        var recent = annotated.Single(row => row.FamilyKey == "codex-old");
        Assert.False(recent.IsStale);
        Assert.Equal(@"in e78bad9887fa50cf", recent.NameHint);
        // A unique name never gets a hint, however old.
        Assert.Equal(string.Empty, annotated.Single(row => row.FamilyKey == "edge").NameHint);
        Assert.Equal(new[] { "codex-new", "codex-old", "edge", "codex-oldest" }, arranged.Select(row => row.FamilyKey));
    }

    [Fact]
    public void DifferentProgramsWithTheSameNameShowWhereTheyLive()
    {
        var rows = new[]
        {
            Row("chrome", "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", Now.AddDays(-1)),
            Row("ant", "chrome", @"F:\Downloads\AntBrowser-1.8.0\chrome\ungoogled-chromium\chrome.exe", Now.AddDays(-20)),
            Row("node", "node", @"C:\Program Files\nodejs\node.exe", Now.AddDays(-1)),
            Row("adobe-node", "node", @"C:\Program Files\Common Files\Adobe\Creative Cloud Libraries\libs\node.exe", Now.AddDays(-40))
        };

        // Every file still exists, so nothing is an old version.
        var annotated = BenefitLearningListView.Annotate(rows, Now, _ => true, "old {0:MM-dd}", "in {0}");

        Assert.All(annotated, row => Assert.False(row.IsStale));
        Assert.Equal(@"in Google\Chrome", annotated.Single(row => row.FamilyKey == "chrome").NameHint);
        Assert.Equal(@"in Downloads\AntBrowser-1.8.0", annotated.Single(row => row.FamilyKey == "ant").NameHint);
        Assert.Equal("in nodejs", annotated.Single(row => row.FamilyKey == "node").NameHint);
        Assert.Equal(@"in Adobe\Creative Cloud Libraries", annotated.Single(row => row.FamilyKey == "adobe-node").NameHint);
    }

    [Fact]
    public void VersionedFoldersShowTheVersionAndProfileFoldersAreSkipped()
    {
        var rows = new[]
        {
            Row("v1", "node", @"C:\Program Files\WindowsApps\OpenAI.CodexPrimaryRuntime.v26-1118-904-0_26.1118.904.0_x64__3k8sg7r9htsxt\app\node.exe", Now),
            Row("v2", "node", @"C:\Program Files\WindowsApps\OpenAI.CodexPrimaryRuntime.v26-1117-835-0_26.1117.835.0_x64__3k8sg7r9htsxt\app\node.exe", Now.AddHours(-1)),
            Row("cache", "node", @"C:\Users\Administrator\.cache\codex-runtimes\node\bin\node.exe", Now.AddHours(-2))
        };

        var annotated = BenefitLearningListView.Annotate(rows, Now, _ => true, "old {0:MM-dd}", "in {0}", "version {0}");

        Assert.Equal("version 26.1118.904.0", annotated[0].NameHint);
        Assert.Equal("version 26.1117.835.0", annotated[1].NameHint);
        Assert.Equal(@"in .cache\codex-runtimes", annotated[2].NameHint);
    }

    [Fact]
    public void RunningAppsAreNeverOldVersions()
    {
        var rows = new[]
        {
            Row("a", "tool", @"C:\Apps\v1\tool.exe", Now.AddDays(-30)) with { IsRunning = true },
            Row("b", "tool", @"C:\Apps\v2\tool.exe", Now)
        };

        var annotated = BenefitLearningListView.Annotate(rows, Now, _ => false, "old {0:MM-dd}", "in {0}");

        Assert.All(annotated, row => Assert.False(row.IsStale));
    }

    [Theory]
    [InlineData(BenefitLearningSort.Recent, "b,c,a")]
    [InlineData(BenefitLearningSort.WorkingSet, "c,a,b")]
    [InlineData(BenefitLearningSort.Rebound, "a,b,c")]
    [InlineData(BenefitLearningSort.Name, "a,b,c")]
    public void SortOrdersFollowTheChosenKey(BenefitLearningSort sort, string expected)
    {
        var rows = new[]
        {
            Row("a", "alpha", @"C:\a\alpha.exe", Now.AddDays(-5)) with { LearnedWorkingSetBytes = 200, ReboundPercent = 80 },
            Row("b", "beta", @"C:\b\beta.exe", Now) with { LearnedWorkingSetBytes = 100, ReboundPercent = 50 },
            Row("c", "gamma", @"C:\c\gamma.exe", Now.AddDays(-1)) with { LearnedWorkingSetBytes = 300, ReboundPercent = 10 }
        };

        var arranged = BenefitLearningListView.Arrange(rows, sort, null);

        Assert.Equal(expected, string.Join(',', arranged.Select(row => row.FamilyKey)));
    }

    [Fact]
    public void SearchMatchesNameOrPath()
    {
        var rows = new[]
        {
            Row("a", "WeChat", @"C:\Program Files\Tencent\WeChat\WeChat.exe", Now),
            Row("b", "chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", Now)
        };

        Assert.Equal("a", Assert.Single(BenefitLearningListView.Arrange(rows, BenefitLearningSort.Recent, "wech")).FamilyKey);
        Assert.Equal("a", Assert.Single(BenefitLearningListView.Arrange(rows, BenefitLearningSort.Recent, "tencent")).FamilyKey);
        Assert.Equal(2, BenefitLearningListView.Arrange(rows, BenefitLearningSort.Recent, "  ").Count);
    }

    [Theory]
    [InlineData("Recent", BenefitLearningSort.Recent)]
    [InlineData("rebound", BenefitLearningSort.Rebound)]
    [InlineData("nonsense", BenefitLearningSort.Recent)]
    [InlineData(null, BenefitLearningSort.Recent)]
    public void SavedSortFallsBackToRecent(string? saved, BenefitLearningSort expected) =>
        Assert.Equal(expected, BenefitLearningListView.ParseSort(saved));

    private static BenefitLearningRow Row(string key, string name, string path, DateTimeOffset recent) =>
        new(key, key, name, "", "", "", "", "", "", "", "", false, false, false, 0, 0, 0, 0, 0, 0, "", 0, 0, "", "", "", "", "", "")
        {
            ExecutablePath = path,
            RecentAt = recent
        };
}
