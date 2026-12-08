using System.Diagnostics;
using Zapline.App.Controls;
using Zapline.App.Stats;

namespace Zapline.App.Tests;

public sealed class UiDiagnosticsTests
{
    private static long Seconds(double s) => (long)(s * Stopwatch.Frequency);

    [Fact]
    public void RenderCallMax_CoversTheLastFiveSeconds_AndNullWhenIdle()
    {
        RenderCallStats.Reset();
        Assert.Null(RenderCallStats.MaxMs(Seconds(100), 5));
        RenderCallStats.Record(Seconds(90), 280);
        RenderCallStats.Record(Seconds(97), 4);
        RenderCallStats.Record(Seconds(99), 18);

        Assert.Equal(18, RenderCallStats.MaxMs(Seconds(100), 5));
        Assert.Equal(280, RenderCallStats.MaxMs(Seconds(100), 11));
        Assert.Null(RenderCallStats.MaxMs(Seconds(200), 5));
        RenderCallStats.Reset();
    }

    [Fact]
    public void UiStalls_CountOnlyBeatsOver50ms_ForAMinute()
    {
        using var monitor = new UiStallMonitor();
        monitor.Record(Seconds(10), 20);
        monitor.Record(Seconds(20), 120);
        monitor.Record(Seconds(30), 280);

        Assert.Equal((2, 280), monitor.Summary(Seconds(40)));
        Assert.Equal((1, 280), monitor.Summary(Seconds(85)));
        Assert.Equal((0, 0), monitor.Summary(Seconds(200)));
    }

    [Fact]
    public void GcPauses_AreTheDeltaOverTheLastMinute()
    {
        var gc = new GcPauseSampler();
        Assert.Equal((0, 0), gc.Sample(Seconds(0), TimeSpan.FromMilliseconds(100), 5));
        Assert.Equal((30, 1), gc.Sample(Seconds(30), TimeSpan.FromMilliseconds(130), 6));
        var (ms, gen2) = gc.Sample(Seconds(70), TimeSpan.FromMilliseconds(140), 6);
        Assert.Equal(10, ms, 3); // the first sample fell out of the window
        Assert.Equal(0, gen2);
    }
}
