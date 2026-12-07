using Zapline.Player.Display;

namespace Zapline.Player.Tests.Display;

public sealed class DisplayRefreshTests
{
    [Theory]
    [InlineData(0, null)] // "hardware default"
    [InlineData(1, null)] // "hardware default"
    [InlineData(-1, null)]
    [InlineData(1001, null)]
    [InlineData(24, 24.0)]
    [InlineData(60, 60.0)]
    [InlineData(144, 144.0)]
    [InlineData(180, 180.0)]
    public void Normalize_RejectsWhatIsNotARate(int hz, double? expected) => Assert.Equal(expected, DisplayRefresh.Normalize(hz));

    [Fact]
    public void Query_WithoutAWindow_IsNull() => Assert.Null(DisplayRefresh.Query(IntPtr.Zero));

    [Fact]
    public void Tracker_ReportsTheFirstReading_ThenOnlyChanges()
    {
        var readings = new Queue<double?>([180, 180, 60, 60, null, null, 180]);
        var seen = new List<double?>();
        var tracker = new DisplayRefreshTracker(_ => readings.Dequeue(), seen.Add);

        for (var i = 0; i < 7; i++)
        {
            tracker.Update(new IntPtr(1));
        }

        Assert.Equal([180, 60, null, 180], seen); // window moved to another monitor, then the mode changed back
        Assert.Equal(180, tracker.Current);
    }

    [Fact]
    public void Tracker_ReportsAnUnknownRateOnce_AndInvalidateReportsAgain()
    {
        var seen = new List<double?>();
        var tracker = new DisplayRefreshTracker(_ => null, seen.Add);

        tracker.Update(new IntPtr(1));
        tracker.Update(new IntPtr(1));
        Assert.Equal([(double?)null], seen);

        tracker.Invalidate(); // a new player wants to hear it
        tracker.Update(new IntPtr(1));
        Assert.Equal(2, seen.Count);
    }
}
