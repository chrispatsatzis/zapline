using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Player;
using Zapline.Player.Errors;

namespace Zapline.App.Tests;

public sealed class PlayerViewModelTests
{
    private static NowPlaying Now => new("k", 1, "One", null, "News");

    [AvaloniaFact]
    public async Task Playing_LiftsCurtain_LoadingLowersIt()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        vm.Play(new PlayRequest("http://h/1.ts", StreamKind.Live, "One"), Now);
        Assert.True(vm.IsPictureHidden);

        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await TestCatalog.Until(() => !vm.IsPictureHidden);
        Assert.Null(vm.OverlayText);
        // Normal playback shows no status note next to the LIVE badge.
        Assert.Equal("", vm.StatusText);
        Assert.False(vm.HasStatusText);
    }

    [AvaloniaFact]
    public async Task Reconnecting_ShowsAttempt()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        await player.RaiseAsync(new PlayerStatus(PlayerState.Reconnecting, 2, 5));
        await TestCatalog.Until(() => vm.OverlayText is not null);
        Assert.Equal("Reconnecting… (attempt 2/5)", vm.OverlayText);
        Assert.True(vm.IsPictureHidden);
    }

    [AvaloniaFact]
    public async Task Error_ShowsClassifiedMessageAndRetry()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        await player.RaiseAsync(new PlayerStatus(PlayerState.Error, Error: PlaybackErrorKind.ProviderRefused));
        await TestCatalog.Until(() => vm.ShowRetry);
        Assert.Equal(PlaybackErrorClassifier.Message(PlaybackErrorKind.ProviderRefused), vm.OverlayText);
        vm.RetryCommand.Execute(null);
        Assert.Equal(1, player.Retries);
    }

    [AvaloniaFact]
    public async Task OffAir_ShowsThePlaceholderCard_WithRetry_AndNoPicture()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        vm.Play(new PlayRequest("http://h/1.m3u8", StreamKind.Live, "One"), Now);
        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await TestCatalog.Until(() => !vm.IsPictureHidden);

        await player.RaiseAsync(new PlayerStatus(PlayerState.Error, Error: PlaybackErrorKind.OffAir));
        await TestCatalog.Until(() => vm.ShowRetry);

        Assert.Equal("This channel isn't broadcasting right now \u2014 your provider is sending a placeholder.", vm.OverlayText);
        Assert.True(vm.IsPictureHidden);
        vm.RetryCommand.Execute(null);
        Assert.Equal(1, player.Retries);

        // The automatic retry (30 s later) goes Loading again, then Playing or off air once more: the card follows.
        await player.RaiseAsync(new PlayerStatus(PlayerState.Loading));
        await TestCatalog.Until(() => vm.OverlayText == "Loading…");
        Assert.False(vm.ShowRetry);
    }

    [AvaloniaFact]
    public async Task VideoFailure_ShowsMessage_NoRetry()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await TestCatalog.Until(() => !vm.IsPictureHidden);
        vm.OnVideoRenderContextFailed();
        Assert.Equal(PlayerViewModel.VideoUnavailableMessage, vm.OverlayText);
        Assert.True(vm.IsPictureHidden);
        Assert.False(vm.ShowRetry);
    }

    [AvaloniaFact]
    public async Task RecreatedContext_RetriesOnlyWhenActive()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        vm.OnVideoRenderContextReady(recreated: true);
        Assert.Equal(0, player.Retries);

        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await TestCatalog.Until(() => vm.Status.State == PlayerState.Playing);
        vm.OnVideoRenderContextReady(recreated: true);
        Assert.Equal(1, player.Retries);

        await player.RaiseAsync(new PlayerStatus(PlayerState.Error, Error: PlaybackErrorKind.NotFound));
        await TestCatalog.Until(() => vm.Status.State == PlayerState.Error);
        vm.OnVideoRenderContextReady(recreated: true);
        Assert.Equal(1, player.Retries);
    }

    [AvaloniaFact]
    public void Stop_ClearsNowAndHasStream()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        vm.Play(new PlayRequest("u", StreamKind.Live, "t"), Now);
        vm.StopCommand.Execute(null);
        Assert.Equal(1, player.Stops);
        Assert.False(vm.HasStream);
        Assert.Null(vm.Now);
    }

    [AvaloniaFact]
    public async Task Message_OverridesStatusUntilNextPlay()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);
        vm.ShowMessage("Saved credentials can't be read on this PC.");
        Assert.Equal("Saved credentials can't be read on this PC.", vm.OverlayText);
        vm.Play(new PlayRequest("u", StreamKind.Live, "t"), Now);
        await player.RaiseAsync(new PlayerStatus(PlayerState.Loading));
        await TestCatalog.Until(() => vm.OverlayText == "Loading…");
    }

    [AvaloniaFact]
    public void DisplayRefresh_IsHandedToThePlayer_AndRemembered()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);

        vm.SetDisplayRefresh(180);
        vm.SetDisplayRefresh(null); // the window moved somewhere the rate is unknown: the override is cleared

        Assert.Equal([180, (double?)null], player.RefreshRates);
        Assert.Null(vm.DisplayRefreshHz);
    }

    [AvaloniaFact]
    public void FullscreenToggles()
    {
        var vm = new PlayerViewModel(new FakePlayer(), null);
        vm.ToggleFullscreenCommand.Execute(null);
        Assert.True(vm.IsFullscreen);
        vm.ExitFullscreenCommand.Execute(null);
        Assert.False(vm.IsFullscreen);
    }
}
