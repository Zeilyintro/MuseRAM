using System.Xml.Linq;

namespace MuseRAM.App.Tests;

public sealed class TrayPlacementTests
{
    // 1920x1080 screen; work area height 1032 means a 48px taskbar at the bottom.
    [Fact]
    public void PanelSitsAboveABottomTaskbarCentredOnThePointer()
    {
        var (left, top) = TrayPlacement.Compute(1700, 1060, 0, 0, 1920, 1032, 0, 0, 1920, 1080, 372, 500, 8);
        Assert.Equal(1514, left);
        Assert.Equal(540, top);
    }

    [Fact]
    public void PanelStaysInsideTheWorkAreaNearTheScreenEdge()
    {
        var (left, _) = TrayPlacement.Compute(1910, 1060, 0, 0, 1920, 1032, 0, 0, 1920, 1080, 372, 500, 8);
        Assert.Equal(1920 - 372 + 8, left);
    }

    [Fact]
    public void PanelHangsBelowATopTaskbar()
    {
        var (_, top) = TrayPlacement.Compute(1700, 20, 0, 48, 1920, 1080, 0, 0, 1920, 1080, 372, 500, 8);
        Assert.Equal(40, top);
    }

    [Fact]
    public void PanelOpensBesideASideTaskbar()
    {
        var (left, top) = TrayPlacement.Compute(30, 900, 60, 0, 1920, 1080, 0, 0, 1920, 1080, 372, 500, 8);
        Assert.Equal(52, left);
        Assert.Equal(1080 - 500 + 8, top);
    }
}

public sealed class ProfileTierSelectorTests
{
    [Fact]
    public void HighlightTakesTheTierColourAndBlendsWhileSliding()
    {
        var green = System.Windows.Media.Color.FromRgb(0x16, 0xA3, 0x4A);
        var orange = System.Windows.Media.Color.FromRgb(0xEA, 0x58, 0x0C);
        var red = System.Windows.Media.Color.FromRgb(0xDC, 0x26, 0x26);

        Assert.Equal(green, ProfileTierSelector.BlendTierColor(green, orange, red, 0));
        Assert.Equal(orange, ProfileTierSelector.BlendTierColor(green, orange, red, 1));
        Assert.Equal(red, ProfileTierSelector.BlendTierColor(green, orange, red, 2));
        Assert.Equal(red, ProfileTierSelector.BlendTierColor(green, orange, red, 9));
        var mid = ProfileTierSelector.BlendTierColor(green, orange, red, 0.5);
        Assert.InRange(mid.R, green.R, orange.R);
        Assert.InRange(mid.G, orange.G, green.G);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 0)]
    [InlineData(102, 0)]
    [InlineData(104, 1)]
    [InlineData(202, 1)]
    [InlineData(204, 2)]
    [InlineData(306, 2)]
    [InlineData(900, 2)]
    [InlineData(-50, 0)]
    public void PointerOffsetMapsToTheSegmentUnderIt(double x, int expected)
    {
        // Width 306 leaves three 100-wide segments starting at 3, 103 and 203.
        Assert.Equal(expected, ProfileTierSelector.TierAt(x, 306));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(double.NaN)]
    public void DegenerateWidthFallsBackToTheFirstTier(double width)
    {
        Assert.Equal(0, ProfileTierSelector.TierAt(5, width));
    }
}

[Trait("Category", "SourceContract")]
public sealed class NavigationAndProfileSelectorContractTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void NavigationLabelsComeFromTheSharedBubbleInsteadOfSystemToolTips()
    {
        var document = LoadDocument();
        var navigation = document.Descendants(Presentation + "ToggleButton")
            .Where(element => (string?)element.Attribute("Style") == "{StaticResource NavButtonStyle}")
            .ToArray();

        Assert.Equal(13, navigation.Length);
        Assert.All(navigation, button => Assert.Null(button.Attribute("ToolTip")));

        var overlay = Named(document, "NavigationOverlay");
        Assert.Equal("False", (string?)overlay.Attribute("IsHitTestVisible"));
        Assert.Equal("2", (string?)overlay.Attribute("Grid.ColumnSpan"));
        Assert.Contains(overlay.Descendants(), element => (string?)element.Attribute(Xaml + "Name") == "NavBubble");
        var highlight = Named(document, "SidebarHighlightLayer");
        Assert.Contains(highlight.Descendants(), element => (string?)element.Attribute(Xaml + "Name") == "NavSelectionIndicator");
        Assert.Equal("Sidebar", (string?)Named(document, "SidebarHighlightLayer").Ancestors().First(element => element.Attribute(Xaml + "Name") is not null).Attribute(Xaml + "Name"));
    }

    [Fact]
    public void OverviewOffersTheTierSelectorNextToTheProfileBox()
    {
        var document = LoadDocument();
        var selector = Named(document, "OverviewProfileSelector");
        var box = Named(document, "OverviewProfileBox");

        Assert.Equal("ProfileTierSelector", selector.Name.LocalName);
        Assert.Equal("OverviewProfileSelector_OnTierCommitted", (string?)selector.Attribute("TierCommitted"));
        Assert.Equal("{DynamicResource Profile}", (string?)selector.Attribute("AutomationProperties.Name"));
        Assert.Same(selector.Parent, box.Parent);
        Assert.NotNull(Named(document, "ProfileSummaryText"));
    }

    [Fact]
    public void EveryPageHasItsOwnSubtitleInBothLanguages()
    {
        var keys = new[] { "Overview", "Processes", "Protection", "ApplicationRules", "History", "Custom", "Settings" }
            .Select(page => "PageSubtitle" + page)
            .Concat(["ProfileSummaryTriggerFormat", "ProfileSummaryNoThreshold", "ProfileSummaryLimitFormat", "ProfileSummaryUnlimited"]);

        foreach (var language in new[] { UiLanguage.ChineseSimplified, UiLanguage.English })
        {
            var catalog = UiTextCatalog.For(language);
            Assert.All(keys, key => Assert.False(string.IsNullOrWhiteSpace(catalog[key]), key));
        }
    }

    private static XElement Named(XDocument document, string name) =>
        document.Descendants().Single(element => (string?)element.Attribute(Xaml + "Name") == name);

    private static XDocument LoadDocument() =>
        XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.xaml"));
}
