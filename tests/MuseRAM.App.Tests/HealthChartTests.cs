using MuseRAM.App;

namespace MuseRAM.App.Tests;

public sealed class HealthChartTests
{
    [Theory]
    [InlineData(20, 0)]
    [InlineData(49.9, 0)]
    [InlineData(50, 1)]
    [InlineData(70, 2)]
    [InlineData(84.9, 2)]
    [InlineData(85, 3)]
    [InlineData(100, 3)]
    public void HeatStepsFollowTheLoadBands(double load, int level) =>
        Assert.Equal(level, HealthHeatStrip.Level(load));

    [Fact]
    public void LegendHasOneOpacityPerStep() =>
        Assert.Equal(4, HealthHeatStrip.LevelOpacity.Length);

    [Fact]
    public void DenseSeriesAreAveragedButKeepTheLatestValue()
    {
        var values = Enumerable.Range(0, 100).Select(index => (double)index).ToArray();

        var sampled = HealthSparkline.Downsample(values, 10);

        Assert.Equal(10, sampled.Count);
        Assert.Equal(99, sampled[^1]);
        Assert.True(sampled.Zip(sampled.Skip(1)).All(pair => pair.First <= pair.Second));
        Assert.Same(values, HealthSparkline.Downsample(values, 200));
    }

    [Fact]
    public void FadeUnderTheFocusedLineStaysVisibleOnLightSurfaces()
    {
        var white = System.Windows.Media.Color.FromRgb(255, 255, 255);
        var dark = System.Windows.Media.Color.FromRgb(17, 17, 19);
        var blue = System.Windows.Media.Color.FromRgb(0x2A, 0x78, 0xD6);
        var yellow = System.Windows.Media.Color.FromRgb(0xED, 0xA1, 0x00);

        Assert.True(HealthTrendChart.FadeAlpha(yellow, white).Top > HealthTrendChart.FadeAlpha(blue, white).Top);
        Assert.True(HealthTrendChart.FadeAlpha(blue, white).Bottom > 0);
        Assert.Equal(HealthTrendChart.FadeAlpha(blue, dark), HealthTrendChart.FadeAlpha(yellow, dark));
    }

    [Fact]
    public void RecordingResumesWhereRecordedHoursSkipAhead()
    {
        // Hours 0-2 recorded, PC off 3-8, recorded again from 9; one more pause before 15.
        var slots = new[] { 0, 1, 2, 9, 10, 15 };

        Assert.Equal(new[] { 3, 5 }, HealthTrendChart.Resumptions(slots));
        Assert.Empty(HealthTrendChart.Resumptions(new[] { 4, 5, 6 }));
    }
}
