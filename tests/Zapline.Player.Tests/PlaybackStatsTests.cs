namespace Zapline.Player.Tests;

public sealed class PlaybackStatsTests
{
    [Fact]
    public void Empty_HasOnlyStatus()
    {
        var empty = PlaybackStats.Empty(new PlayerStatus(PlayerState.Idle));
        Assert.Equal(PlayerState.Idle, empty.Status.State);
        Assert.Null(empty.Path);
        Assert.Null(empty.HwdecCurrent);
        Assert.False(empty.IsHdr);
    }

    [Theory]
    [InlineData("pq", true)]
    [InlineData("hlg", true)]
    [InlineData("bt.1886", false)]
    public void Hdr_FromGamma(string gamma, bool hdr) =>
        Assert.Equal(hdr, (PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with { Gamma = gamma }).IsHdr);
}
