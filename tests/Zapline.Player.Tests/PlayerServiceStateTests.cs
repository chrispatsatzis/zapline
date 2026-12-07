namespace Zapline.Player.Tests;

public sealed class PlayerServiceStateTests
{
    [Theory]
    [InlineData(false, false, PlayerState.Playing)]
    [InlineData(true, false, PlayerState.Paused)]
    [InlineData(false, true, PlayerState.Buffering)]
    [InlineData(true, true, PlayerState.Buffering)]
    public void Visible_state_prefers_buffering_then_paused(bool paused, bool pausedForCache, PlayerState expected) =>
        Assert.Equal(expected, PlayerService.VisibleState(paused, pausedForCache));
}
