using Zapline.App.Stats;

namespace Zapline.App.Tests;

public sealed class RingBufferTests
{
    [Fact]
    public void KeepsNewestInOrder_AfterWrap()
    {
        var ring = new RingBuffer(3);
        foreach (var v in new double[] { 1, 2, 3, 4, 5 })
        {
            ring.Add(v);
        }

        Assert.Equal([3, 4, 5], ring.ToArray());
        Assert.Equal((3, 5, 5), (ring.Min, ring.Max, ring.Last));
    }

    [Fact]
    public void Empty_IsZeroes()
    {
        var ring = new RingBuffer(4);
        Assert.Equal((0, 0, 0, 0.0), (ring.Count, ring.Min, ring.Max, ring.Last));
    }

    [Fact]
    public void Clear_Resets()
    {
        var ring = new RingBuffer(2);
        ring.Add(1);
        ring.Add(2);
        ring.Add(3);
        ring.Clear();
        ring.Add(9);
        Assert.Equal([9], ring.ToArray());
    }
}
