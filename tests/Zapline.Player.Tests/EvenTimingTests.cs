namespace Zapline.Player.Tests;

public sealed class EvenTimingTests
{
    [Theory]
    [InlineData(30.0, 24.0, true)]      // the user's channel: 24p on a 30 fps grid
    [InlineData(29.97, 23.976, true)]
    [InlineData(60.0, 24.0, true)]
    [InlineData(59.94, 23.976, true)]
    [InlineData(24.0, 24.0, false)]     // honest 24p
    [InlineData(23.976, 23.976, false)]
    [InlineData(30.0, 30.0, false)]     // real 30p, or interlaced 30i
    [InlineData(50.0, 25.0, false)]     // PAL
    [InlineData(60.0, 59.94, false)]
    [InlineData(30.0, 25.0, false)]
    [InlineData(25.0, 24.0, false)]     // the container does not claim 30/60
    public void Applies_OnlyWhenThe30Or60GridCarries24(double container, double estimated, bool expected) =>
        Assert.Equal(expected, EvenTiming.Applies(container, estimated));

    [Fact]
    public void Applies_IsFalse_UntilBothRatesAreKnown()
    {
        Assert.False(EvenTiming.Applies(null, 24));
        Assert.False(EvenTiming.Applies(30, null));
        Assert.False(EvenTiming.Applies(null, null));
    }

    [Fact]
    public void Filter_IsAQuotedLavfiSetpts_WithTheRightStepAndAClampOf30Ms()
    {
        var film = EvenTiming.Filter(24.0);
        Assert.StartsWith("lavfi-setpts=expr=%", film);
        Assert.Contains("(1/24)/TB", film);
        Assert.Contains("PTS-0.030/TB", film);
        Assert.Contains("PTS+0.030/TB", film);
        Assert.Contains("(1001/24000)/TB", EvenTiming.Filter(23.976));

        // mpv's %len% quoting: the length is that of the expression, which holds commas.
        var rest = film["lavfi-setpts=expr=%".Length..];
        var close = rest.IndexOf('%');
        Assert.Equal(rest.Length - close - 1, int.Parse(rest[..close]));
    }
}
