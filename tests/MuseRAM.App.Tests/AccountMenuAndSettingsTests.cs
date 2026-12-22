using System.IO;
using System.Windows;
using Point = System.Windows.Point;
using System.Xml.Linq;
using MuseRAM.App;
using Xunit;

namespace MuseRAM.App.Tests;

public sealed class MenuAimTests
{
    private static readonly Rect Submenu = new(200, 100, 160, 120);

    [Fact]
    public void MovingDiagonallyTowardTheSubmenuCountsAsHeadingForIt()
    {
        var aim = new MenuAim();
        aim.Track(new Point(120, 110));
        aim.Track(new Point(150, 125));
        Assert.True(aim.IsHeadingToward(Submenu));
    }

    [Fact]
    public void MovingStraightDownAwayFromTheSubmenuDoesNot()
    {
        var aim = new MenuAim();
        aim.Track(new Point(120, 110));
        aim.Track(new Point(118, 150));
        // (118,150) lies left of the apex, outside the triangle toward x = 200.
        Assert.False(aim.IsHeadingToward(Submenu));
    }

    [Fact]
    public void ARestingPointerIsNotHeadingAnywhere()
    {
        var aim = new MenuAim();
        aim.Track(new Point(120, 110));
        aim.Track(new Point(150, 125));
        aim.Settle();
        Assert.False(aim.IsHeadingToward(Submenu));

        aim.Reset();
        aim.Track(new Point(120, 110));
        Assert.False(aim.IsHeadingToward(Submenu));
    }

    [Fact]
    public void TriangleTestIncludesEdgesAndExcludesOutsidePoints()
    {
        var a = new Point(0, 0);
        var b = new Point(10, 0);
        var c = new Point(0, 10);
        Assert.True(MenuAim.IsInsideTriangle(new Point(2, 2), a, b, c));
        Assert.True(MenuAim.IsInsideTriangle(new Point(5, 0), a, b, c));
        Assert.False(MenuAim.IsInsideTriangle(new Point(8, 8), a, b, c));
    }
}

public sealed class SettingsSearchTests
{
    [Theory]
    [InlineData("点击托盘图标 单击任务栏托盘图标时打开的内容", "托盘", true)]
    [InlineData("Start with Windows", "windows", true)]
    [InlineData("语言 切换后立即生效。", "托盘", false)]
    [InlineData("anything", "", false)]
    public void MatchesIgnoresCaseAndNeedsAQuery(string text, string query, bool expected) =>
        Assert.Equal(expected, SettingsSearch.Matches(text, query));
}

public sealed class AccountMenuAndSettingsLayoutTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument Layout() => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.xaml"));
    private static XDocument Controls() => XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Themes", "Controls.xaml"));

    private static XElement Named(XContainer root, string name) =>
        root.Descendants().Single(element => (string?)element.Attribute(Xaml + "Name") == name);

    private static XElement KeyedStyle(XDocument document, string key) =>
        document.Descendants(Presentation + "Style").Single(element => (string?)element.Attribute(Xaml + "Key") == key);

    [Fact]
    public void SidebarFooterEndsWithTheAccountEntryBelowTheMemoryCard()
    {
        var document = Layout();
        var sidebar = Named(document, "Sidebar");
        var account = Named(sidebar, "AccountButton");
        var health = Named(sidebar, "HealthNav");
        Assert.Same(health.Parent, account.Parent);
        Assert.True(health.IsBefore(account));
        Assert.Equal("{StaticResource SidebarAccountButtonStyle}", (string?)account.Attribute("Style"));
        Assert.StartsWith("{DynamicResource ", (string?)account.Attribute("AutomationProperties.Name"));
        // No sidebar settings entry or "system" group any more.
        Assert.DoesNotContain(sidebar.Descendants(), element => (string?)element.Attribute(Xaml + "Name") is "SettingsNav" or "SidebarSystemLabel");
        // One evenly spaced list: no group names or dividers between the six entries (user, 2026-12-05).
        Assert.DoesNotContain(sidebar.Descendants(), element => (string?)element.Attribute(Xaml + "Name") is "SidebarMonitorLabel" or "SidebarManageLabel" or "SidebarManageDivider");
        var entries = Named(sidebar, "OverviewNav").Parent!;
        Assert.Equal(
            ["OverviewNav", "ProcessesNav", "HistoryNav", "ProtectionNav", "ApplicationRulesNav", "CustomNav"],
            entries.Elements().Select(element => (string?)element.Attribute(Xaml + "Name")).ToArray());
    }

    [Fact]
    public void AccountMenuOffersSettingsLanguageHelpAboutAndExit()
    {
        var menu = Named(Layout(), "AccountMenuItems");
        var items = menu.Elements(Presentation + "Button").Select(button => (string?)button.Attribute(Xaml + "Name")).ToArray();
        Assert.Equal(
            ["AccountMenuSettingsItem", "AccountMenuLanguageItem", "AccountMenuExportItem", "AccountMenuImportItem", "AccountMenuHelpItem", "AccountMenuAboutItem", "AccountMenuExitItem"],
            items);
        Assert.All(menu.Elements(Presentation + "Button"), button =>
            Assert.Equal("{StaticResource FloatingMenuItemStyle}", (string?)button.Attribute("Style")));
    }

    [Fact]
    public void SettingsLiveInAPopupOverlayWithCategoriesAndSearch()
    {
        var document = Layout();
        var overlay = Named(document, "SettingsOverlay");
        Assert.Equal("Collapsed", (string?)overlay.Attribute("Visibility"));
        var page = Named(overlay, "SettingsPage");
        Assert.NotNull(Named(page, "SettingsSections"));
        Assert.NotNull(Named(overlay, "SettingsSearchBox"));
        var categories = Named(overlay, "SettingsCategoryList").Elements(Presentation + "ToggleButton")
            .Select(button => (string?)button.Attribute("Tag")).ToArray();
        Assert.Equal(["Account", "General", "Appearance", "Optimization", "Data", "Updates", "Feedback", "About"], categories);
        foreach (var section in new[] { "SettingsAccountSection", "SettingsGeneralSection", "SettingsOptimizationSection", "SettingsAppearanceSection", "SettingsUpdatesSection", "SettingsDataSection", "SettingsFeedbackSection" })
            Assert.Equal("{StaticResource SettingsSectionStyle}", (string?)Named(page, section).Attribute("Style"));
    }

    [Fact]
    public void SidebarHoverBrightensTextWithoutAFill()
    {
        var style = KeyedStyle(Controls(), "NavButtonStyle");
        var hover = style.Descendants(Presentation + "Trigger").Single(trigger => (string?)trigger.Attribute("Property") == "IsMouseOver");
        Assert.DoesNotContain(hover.Elements(Presentation + "Setter"), setter => (string?)setter.Attribute("TargetName") == "Root");
        Assert.Contains(hover.Elements(Presentation + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "Foreground" && (string?)setter.Attribute("Value") == "{DynamicResource TextBrush}");
        Assert.DoesNotContain(style.Descendants(Presentation + "Trigger"), trigger => (string?)trigger.Attribute("Property") == "IsPressed");
    }

    [Fact]
    public void SidebarMemoryCardHasNoFillOfItsOwn()
    {
        var style = KeyedStyle(Controls(), "SidebarMemoryCardStyle");
        var background = style.Elements(Presentation + "Setter").Single(setter => (string?)setter.Attribute("Property") == "Background");
        Assert.Equal("Transparent", (string?)background.Attribute("Value"));
        Assert.DoesNotContain(style.Descendants(Presentation + "Setter"), setter =>
            ((string?)setter.Attribute("Property"))?.Contains("Background", StringComparison.Ordinal) == true &&
            (string?)setter.Attribute("TargetName") == "Root");
    }

    [Fact]
    public void SharedPopupStylesUsePopMotionInsteadOfTheSystemAnimation()
    {
        var style = KeyedStyle(Controls(), "AnimatedPopupStyle");
        var setters = style.Elements(Presentation + "Setter").ToDictionary(setter => (string)setter.Attribute("Property")!, setter => (string?)setter.Attribute("Value"));
        Assert.Equal("None", setters["PopupAnimation"]);
        Assert.Equal("True", setters["local:PopMotion.IsEnabled"]);
        Assert.Equal("True", setters["AllowsTransparency"]);
        Assert.Equal("{StaticResource AnimatedPopupStyle}", (string?)KeyedStyle(Controls(), "FadePopupStyle").Attribute("BasedOn"));
    }

    [Fact]
    public void PopMotionMatchesTheConfirmedPrototypeTiming()
    {
        Assert.Equal(6, PopMotion.Offset);
        Assert.Equal(0.98, PopMotion.StartScale);
        Assert.InRange(PopMotion.FadeDuration.TotalMilliseconds, 150, 190);
        Assert.InRange(PopMotion.MoveDuration.TotalMilliseconds, 160, 200);
    }
}
