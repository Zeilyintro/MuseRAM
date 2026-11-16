using System.Windows;

namespace MuseRAM.App.Tests;

public sealed class ChartGeometryTests
{
    [Fact]
    public void RingFractionsCapProcessableAtUsedMemory()
    {
        Assert.Equal((0.25, 0.5), MemoryRadialChart.Fractions(100, 50, 25));
        Assert.Equal((0.5, 0.5), MemoryRadialChart.Fractions(100, 50, 80));
        Assert.Equal((0d, 1d), MemoryRadialChart.Fractions(100, 140, -5));
        Assert.Equal((0d, 0d), MemoryRadialChart.Fractions(0, 50, 25));
    }

    [Theory]
    [InlineData(10, 99, MemoryRadialChart.ProcessableSegment)]   // left end of the ring
    [InlineData(100, 0, MemoryRadialChart.OtherUsedSegment)]    // top of the ring = 50%
    [InlineData(190, 99, MemoryRadialChart.AvailableSegment)]   // right end
    [InlineData(100, 99, -1)]                                   // the centre is not on the ring
    [InlineData(100, 160, -1)]                                  // below the ring
    public void RingHitTestFollowsTheArc(double x, double y, int expected)
    {
        // Centre (100,100), radius 90, 20 wide; 30% processable, 60% used.
        Assert.Equal(expected, MemoryRadialChart.SegmentAt(new Point(x, y), new Point(100, 100), 90, 20, 0.3, 0.6));
    }

    [Theory]
    [InlineData(0, 20, 0)]
    [InlineData(199, 20, 19)]
    [InlineData(199, 5, 4)]
    [InlineData(10, 5, -1)]       // empty slots on the left until the series fills up
    [InlineData(-1, 20, -1)]
    [InlineData(200, 20, -1)]
    public void BarHitTestMapsSlotsToSamples(double x, int count, int expected)
    {
        Assert.Equal(expected, MemoryHistoryChart.SampleAt(x, 200, count));
    }

    [Theory]
    [InlineData(0.01, 0.42)]   // ~160 MB of 15.8 GB: smaller than the gap, must still show
    [InlineData(0.0005, 0.42)]
    [InlineData(0.3, 0.6)]
    public void SmallPartsKeepAVisibleArc(double processable, double used)
    {
        var gap = MemoryRadialChart.Gap(150, 22);
        var (processableEnd, usedEnd) = MemoryRadialChart.Boundaries(processable, used, gap);
        Assert.True(processableEnd - gap / 2 >= MemoryRadialChart.MinimumSweep - 1e-9);
        Assert.True(usedEnd - gap / 2 - (processableEnd + gap / 2) >= MemoryRadialChart.MinimumSweep - 1e-9);
        Assert.True(Math.PI - usedEnd - gap / 2 >= MemoryRadialChart.MinimumSweep - 1e-9);
    }

    [Fact]
    public void EmptyProcessableLeavesNoArc()
    {
        var (processableEnd, _) = MemoryRadialChart.Boundaries(0, 0.42, MemoryRadialChart.Gap(150, 22));
        Assert.Equal(0, processableEnd);
    }
}
