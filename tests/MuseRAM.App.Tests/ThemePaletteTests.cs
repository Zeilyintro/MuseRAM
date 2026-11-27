using MuseRAM.App;

namespace MuseRAM.App.Tests;

public sealed class ThemePaletteTests
{
    [Theory]
    [InlineData(ThemeFamily.Mono)]
    [InlineData(ThemeFamily.Blue)]
    [InlineData(ThemeFamily.Orange)]
    public void EveryFamilyDefinesTheSameTokensInLightAndDark(ThemeFamily family)
    {
        var reference = ThemePalette.For(ThemeFamily.Blue, light: true).Keys.OrderBy(key => key).ToArray();

        Assert.Equal(reference, ThemePalette.For(family, light: true).Keys.OrderBy(key => key));
        Assert.Equal(reference, ThemePalette.For(family, light: false).Keys.OrderBy(key => key));
    }

    [Fact]
    public void FamiliesDifferOnlyInTheirAccentAndShareNeutrals()
    {
        var blue = ThemePalette.For(ThemeFamily.Blue, light: true);
        var orange = ThemePalette.For(ThemeFamily.Orange, light: true);
        var mono = ThemePalette.For(ThemeFamily.Mono, light: false);

        Assert.NotEqual(blue["AccentBrush"], orange["AccentBrush"]);
        Assert.Equal(blue["SurfaceBrush"], orange["SurfaceBrush"]);
        Assert.Equal(blue["TierTurboBrush"], orange["TierTurboBrush"]);
        // Monochrome dark uses a light accent, so text on it must be dark.
        Assert.Equal("#FAFAFA", mono["AccentBrush"]);
        Assert.Equal("#18181B", mono["PrimaryActionTextBrush"]);
    }

    [Theory]
    [InlineData("Mono", ThemeFamily.Mono)]
    [InlineData("orange", ThemeFamily.Orange)]
    [InlineData("Blue", ThemeFamily.Blue)]
    [InlineData(null, ThemeFamily.Blue)]
    [InlineData("", ThemeFamily.Blue)]
    [InlineData("Purple", ThemeFamily.Blue)]
    [InlineData("7", ThemeFamily.Blue)]
    public void StoredNamesFallBackToBlue(string? stored, ThemeFamily expected) =>
        Assert.Equal(expected, ThemePalette.Parse(stored));

    [Fact]
    public void ColorThemeDefaultsToBlueAndSurvivesCloning()
    {
        var settings = new LocalSettings();
        Assert.Equal("Blue", settings.ColorTheme);

        settings.ColorTheme = "Orange";
        Assert.Equal("Orange", settings.DeepClone().ColorTheme);
    }
}

public sealed class SmoothBackgroundTests
{
    [Fact]
    public void FadesFromTransparentKeepTheTargetHue()
    {
        var hover = System.Windows.Media.Color.FromRgb(0xF0, 0xF0, 0xF2);
        var (from, to) = Smooth.FadeEnds(System.Windows.Media.Colors.Transparent, hover);

        Assert.Equal(System.Windows.Media.Color.FromArgb(0, 0xF0, 0xF0, 0xF2), from);
        Assert.Equal(hover, to);
        var (back, end) = Smooth.FadeEnds(hover, System.Windows.Media.Colors.Transparent);
        Assert.Equal(hover, back);
        Assert.Equal(System.Windows.Media.Color.FromArgb(0, 0xF0, 0xF0, 0xF2), end);
    }

    [Fact]
    public void TemplatesRouteStateBackgroundsThroughSmooth()
    {
        var controls = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Themes", "Controls.xaml"));

        Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"<Setter TargetName=""\w+"" Property=""Background"""), controls);
        Assert.Contains("<ControlTemplate TargetType=\"DataGridRow\">", controls);
        Assert.Contains("local:Smooth.Background=\"{TemplateBinding Background}\"", controls);
    }
}

public sealed class SliderDefaultTests
{
    [Theory]
    [InlineData(52, 52, 1, false)]
    [InlineData(52.4, 52, 1, false)]
    [InlineData(53, 52, 1, true)]
    [InlineData(10, double.NaN, 1, false)]
    [InlineData(0.5, 0.49, 0, true)]
    public void ModifiedOnlyBeyondHalfASnapStep(double value, double defaultValue, double step, bool expected) =>
        Assert.Equal(expected, SliderDefault.Differs(value, defaultValue, step));

    [Fact]
    public void MarkerSitsProportionallyAlongTheThumbTravel()
    {
        Assert.Equal(50, SliderDefaultMarker.Offset(0, 100, 25, 200));
        Assert.Equal(200, SliderDefaultMarker.Offset(0, 100, 150, 200));
        Assert.Null(SliderDefaultMarker.Offset(0, 100, double.NaN, 200));
        Assert.Null(SliderDefaultMarker.Offset(5, 5, 5, 200));
    }

    [Fact]
    public void CaptionColourUsesWindowsColorRefLayout() =>
        Assert.Equal(0x00332211, WindowThemeService.ColorRef(System.Windows.Media.Color.FromRgb(0x11, 0x22, 0x33)));

    [Fact]
    public void BuiltInProfilesEditIntoANewCustomProfile()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var code = string.Join("\n", Directory.GetFiles(root, "MainWindow*.cs").Select(File.ReadAllText));
        var layout = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));

        Assert.Contains("x:Name=\"CustomProfileForkBanner\"", layout);
        Assert.Contains("Click=\"SaveBuiltInDraft_OnClick\"", layout);
        Assert.Contains("if (!_customProfileDraftDirty) BeginBuiltInDraft();", code);
        Assert.Contains("CustomProfileSettingsOperations.AddCopy(settings, draft, name)", code);
        Assert.Contains("ApplySliderDefaults(profile.BaseProfile, profile.Name);", code);
        Assert.Equal(12, System.Text.RegularExpressions.Regex.Matches(layout, @"Style=""\{StaticResource SliderBriefStyle\}""").Count);
    }
}

public sealed class ThemeResourceOrderTests
{
    [Fact]
    public void StaticResourcesAreDefinedBeforeTheirUse()
    {
        // StaticResource cannot look forward in a dictionary; a misplaced style crashes start-up.
        var controls = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Themes", "Controls.xaml"));
        foreach (System.Text.RegularExpressions.Match use in System.Text.RegularExpressions.Regex.Matches(controls, @"\{StaticResource (\w+)\}"))
        {
            var key = use.Groups[1].Value;
            var definition = controls.IndexOf($"x:Key=\"{key}\"", StringComparison.Ordinal);
            // Keys defined elsewhere (Tokens, icons) come from merged dictionaries and are always available.
            if (definition < 0) continue;
            Assert.True(definition < use.Index, $"{key} is used before it is defined.");
        }
    }
}

public sealed class MotionAndHoverTests
{
    [Fact]
    public void TooltipSitsBelowRightOfTheCursor()
    {
        var anchor = HoverTip.Anchor(new System.Windows.Point(100, 40));
        Assert.True(anchor.X > 100 && anchor.Y > 40);
    }

    [Fact]
    public void WheelTargetsStayWithinTheScrollableRange()
    {
        Assert.Equal(0, SmoothScroll.NextTarget(10, 120, 500));
        Assert.Equal(500, SmoothScroll.NextTarget(490, -120 * 3, 500));
        Assert.Equal(SmoothScroll.StepPerNotch, SmoothScroll.NextTarget(0, -120, 5000));
    }

    [Theory]
    [InlineData(120, false)]
    [InlineData(-360, false)]
    [InlineData(0, false)]
    [InlineData(-12, true)]
    [InlineData(45, true)]
    [InlineData(150, true)]
    public void TouchpadDeltasFollowDirectlyWhileWheelNotchesGlide(int delta, bool precision)
    {
        Assert.Equal(precision, SmoothScroll.IsPrecisionDelta(delta));
    }

    [Theory]
    [InlineData(380, 400, 400, -120, true)]   // sliding down to the bottom, wheel down: keep it
    [InlineData(400, 400, 400, -120, false)]  // already there: let it pass on
    [InlineData(20, 0, 400, 120, true)]       // sliding up to the top, wheel up
    [InlineData(380, 400, 400, 120, false)]   // wheel up while sliding down is an ordinary turn
    public void NotchesDuringAGlideToTheEdgeStayWithTheGlide(double position, double target, double height, int delta, bool expected)
    {
        Assert.Equal(expected, SmoothScroll.IsStillGlidingTowardsEdge(position, target, height, delta));
    }

    [Fact]
    public void GlideSettlesWithinAboutAHundredAndFiftyMilliseconds()
    {
        // 95% of the way after three time constants.
        Assert.InRange(SmoothScroll.SmoothingMilliseconds * 3, 100, 160);
        Assert.True(SmoothScroll.FrameShare(SmoothScroll.SmoothingMilliseconds * 3) > 0.94);
    }

    [Fact]
    public void SliderKnobTravelsBetweenTheInsets()
    {
        Assert.Equal(SliderVisual.KnobInset, SliderVisual.KnobX(0, 10, 0, 224));
        Assert.Equal(224 - SliderVisual.KnobInset, SliderVisual.KnobX(0, 10, 10, 224));
        Assert.Equal(112, SliderVisual.KnobX(0, 10, 5, 224));
    }

    [Fact]
    public void HelpMarksAreReplacedByLabelTooltips()
    {
        var layout = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.xaml"));
        Assert.DoesNotContain("ProfileHelpButtonStyle", layout);
        Assert.DoesNotContain("Content=\"?\"", layout);
        Assert.Contains("<TextBlock Text=\"{DynamicResource TriggerAvailablePercent}\" ToolTip=\"{DynamicResource TriggerAvailablePercentHelp}\"", layout);
    }
}

public sealed class WindowDefaultsTests
{
    [Fact]
    public void DefaultWindowMatchesTheHandPickedSizeAndFitsSmallScreens()
    {
        Assert.Equal(new System.Windows.Size(1082, 779), WindowSizePolicy.Default(new System.Windows.Size(1920, 1040), 1040, 680));
        Assert.Equal(new System.Windows.Size(1040, 680), WindowSizePolicy.Default(new System.Windows.Size(1024, 700), 1040, 680));
        Assert.True(new LocalSettings().SidebarCollapsed);
    }
}
