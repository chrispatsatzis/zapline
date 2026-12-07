using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Library;
using Zapline.Core.Profiles;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class VodSessionTests
{
    [AvaloniaFact]
    public async Task Play_LoadsAVodRequest_FromTheResumePoint_AndShowsThePlayerView()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(3, start: 1234));

        var load = lib.Player.Loads[^1];
        Assert.Equal(StreamKind.Vod, load.Kind);
        Assert.Equal(1234, load.StartSeconds);
        Assert.True(lib.Shell.Player.IsVodActive);
        Assert.True(lib.Shell.Player.IsVodView);
    }

    [AvaloniaFact]
    public async Task Progress_IsSavedEveryTenSecondsOfPlaying()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Player.RaisePositionAsync(600, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 600);

        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(10));
        await TestCatalog.Until(() => repo.GetResumeAsync(ItemKind.Movie, "m1", CancellationToken.None).Result?.PositionSeconds == 600);
    }

    [AvaloniaFact]
    public async Task Close_Saves_StopsThePlayer_AndLeavesTheView()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(2));
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Player.RaisePositionAsync(95, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 95);

        await lib.Shell.CloseVodAsync();

        Assert.False(lib.Shell.Player.IsVodView);
        Assert.False(lib.Shell.Player.IsVodActive);
        Assert.True(lib.Player.Stops > 0);
        Assert.Equal(95, (await repo.GetResumeAsync(ItemKind.Movie, "m2", CancellationToken.None))!.PositionSeconds);
    }

    [AvaloniaFact]
    public async Task UnderThirtySeconds_NothingIsKept()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(4));
        await lib.Player.RaisePositionAsync(12, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 12);
        await lib.Shell.CloseVodAsync();

        Assert.Null(await repo.GetResumeAsync(ItemKind.Movie, "m4", CancellationToken.None));
    }

    [AvaloniaFact]
    public async Task NaturalEnd_MarksWatched_ShowsTheEndCard_Replay()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(5));
        await lib.Player.RaisePositionAsync(5990, 6000);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Player.IsEnded);

        Assert.False(lib.Shell.Player.IsPictureHidden); // D1: the last frame stays (dimmed by the view)
        await TestCatalog.Until(() => repo.GetPageAsync(LibraryQuery.All(ItemKind.Movie), 5, 1, CancellationToken.None).Result[0].Watched);
        Assert.Null(lib.Shell.Vod!.NextTitle);

        lib.Shell.Vod.PlayAgainCommand.Execute(null);
        Assert.Equal(1, lib.Player.Replays);
    }

    [AvaloniaFact]
    public async Task Episode_End_CountsDownTenSeconds_ThenPlaysTheNextEpisode()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-6", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext); // the next episode resolves in the background
        var loads = lib.Player.Loads.Count;
        await lib.Player.RaisePositionAsync(2390, 2400);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Vod!.NextCountdown == 10);
        Assert.Equal("S2 · E1 · Episode 1", lib.Shell.Vod!.NextTitle);

        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(9));
        Assert.Equal(loads, lib.Player.Loads.Count);
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await TestCatalog.Until(() => lib.Player.Loads.Count == loads + 1);
        Assert.Equal("e0-2-1", lib.Shell.Vod!.Key);
    }

    [AvaloniaFact]
    public async Task CancelledCountdown_StaysOnTheEndCard()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-1", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        var loads = lib.Player.Loads.Count;
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Vod!.NextCountdown == 10);

        lib.Shell.Vod!.CancelNextCommand.Execute(null);
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(loads, lib.Player.Loads.Count);
        Assert.Null(lib.Shell.Vod.NextCountdown);
        Assert.NotNull(lib.Shell.Vod.NextTitle); // the button stays
    }

    [AvaloniaFact]
    public async Task LastThirtySeconds_OfAnEpisode_ShowTheNextEpisodeButton()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s1", "e1-1-2", startSeconds: null);
        await lib.Player.RaisePositionAsync(2300, 2400);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 2300);
        Assert.False(lib.Shell.Vod!.ShowNextButton);

        await lib.Player.RaisePositionAsync(2371, 2400);
        await TestCatalog.Until(() => lib.Shell.Vod!.ShowNextButton);
    }

    [AvaloniaFact]
    public async Task LiveIgnoresPlayerEvents_WhileVodOwnsThePlayer()
    {
        using var lib = await TestLibrary.CreateAsync();
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(3);
        live.SelectedChannel = live.Channels[3];
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1); // a live channel is playing and its history timer pending
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));

        await lib.Shell.PlayVodAsync(TestLibrary.Movie(7));
        // Both guards matter: OnPlayerStatus (the status of the movie must not complete the channel's history entry) and
        // OnAspectChosen / OnFilmModeChosen (a choice made for the movie must not be stored as a channel setting).
        lib.Shell.Player.SetAspect(AspectMode.Wide16x9);
        lib.Shell.Player.ToggleFilmMode();
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(15));
        await TestCatalog.SettleAsync();

        Assert.Equal(0, await live.Repository.CountAsync(new ChannelQuery(ChannelListKind.Recent), CancellationToken.None));
        Assert.Null(await live.Repository.GetAspectAsync("m7", CancellationToken.None));
        Assert.False(await live.Repository.GetFilmModeAsync("m7", CancellationToken.None));
    }

    [AvaloniaFact]
    public async Task ChannelLeftForAMovie_BeforeTenSeconds_IsNotRecent()
    {
        using var lib = await TestLibrary.CreateAsync();
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(3);
        live.SelectedChannel = live.Channels[3];
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(5));

        await lib.Shell.PlayVodAsync(TestLibrary.Movie(2)); // the live history timer is still pending
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(10));
        await TestCatalog.SettleAsync();

        Assert.Equal(0, await live.Repository.CountAsync(new ChannelQuery(ChannelListKind.Recent), CancellationToken.None));
    }

    [AvaloniaFact]
    public async Task Countdown_CancelledByTheUser_IsNotRestartedByAVolumeRestampedEnded()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-1", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Vod!.NextCountdown == 10);
        lib.Shell.Vod!.CancelNextCommand.Execute(null);

        // PlayerService.SetVolume restamps the current status (Ended) with the new volume and raises it again.
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended) with { Volume = 90 });
        await TestCatalog.SettleAsync();
        Assert.Null(lib.Shell.Vod.NextCountdown);
    }

    [AvaloniaFact]
    public async Task Countdown_Running_IsNotResetByAVolumeRestampedEnded()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-1", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Vod!.NextCountdown == 10);
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, lib.Shell.Vod!.NextCountdown);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended) with { Volume = 90 });
        await TestCatalog.SettleAsync();
        Assert.Equal(5, lib.Shell.Vod.NextCountdown);
    }

    [AvaloniaFact]
    public async Task Close_WhileTheNextEpisodeIsStarting_LeavesThePlayerView()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-1", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        await lib.Player.RaisePositionAsync(2380, 2400);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 2380);

        var next = lib.Shell.Vod!.PlayNextAsync(); // awaits its save
        await lib.Shell.CloseVodAsync();            // Esc meanwhile
        await next;
        await TestCatalog.SettleAsync();

        Assert.False(lib.Shell.Player.IsVodView);
        Assert.False(lib.Shell.Player.IsVodActive);
    }

    [AvaloniaFact]
    public async Task StaleTickFromThePreviousEpisode_DoesNotMarkTheNextEpisodeWatched()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-1", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        await lib.Player.RaisePositionAsync(2380, 2400);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 2380);

        var oldRequest = lib.Player.Current;
        await lib.Shell.Vod!.PlayNextAsync();
        Assert.Equal("e0-1-2", lib.Shell.Vod!.Key);
        // The worker's tick for the OLD file, published just before it processed the new loadfile.
        await lib.Player.RaisePositionAsync(2380.25, 2400, oldRequest);
        await TestCatalog.SettleAsync();
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(10)); // the next episode is still connecting

        var progress = await repo.GetEpisodeProgressAsync("s0", CancellationToken.None);
        Assert.DoesNotContain("e0-1-2", progress.Watched);
    }

    [AvaloniaFact]
    public async Task Pause_SavesTheProgressAtOnce()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Player.RaisePositionAsync(600, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 600);

        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Paused)); // no clock advance: not the 10 s timer
        await TestCatalog.Until(() => repo.GetResumeAsync(ItemKind.Movie, "m1", CancellationToken.None).Result?.PositionSeconds == 600);
    }

    [AvaloniaFact]
    public async Task ExitFlush_SavesThePositionOfASessionThatNeverHitATick()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaisePositionAsync(700, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 700);

        lib.Shell.FlushVod(TimeSpan.FromSeconds(10)); // the failure guard of a synchronous wait, not a timing assertion

        Assert.Equal(700, (await repo.GetResumeAsync(ItemKind.Movie, "m1", CancellationToken.None))!.PositionSeconds);
    }

    [AvaloniaFact]
    public async Task ProfileSwitch_DuringAMovie_SavesItAndLeavesThePlayerView()
    {
        using var lib = await TestLibrary.CreateAsync();
        var path = Path.Combine(lib.Cat.Root, "p2.m3u");
        await File.WriteAllTextAsync(path, TestCatalog.Playlist(8, 2));
        var second = new Profile("p2", "Second TV", SourceKind.M3uFile, path, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        lib.Cat.Store.Add(second, ProfileSecrets.None);
        Assert.True((await lib.Cat.Sync.SyncAsync(second, null, default)).Success);
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaisePositionAsync(900, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 900);

        await lib.Shell.SwitchProfileCommand.ExecuteAsync(new ProfileItem("p2", "Second TV", "M3U playlist (file)", false));
        await TestCatalog.Until(() => lib.Shell.Vod is null && !lib.Shell.Player.IsVodView);

        Assert.False(lib.Shell.Player.IsVodActive);
        await TestCatalog.Until(() => repo.GetResumeAsync(ItemKind.Movie, "m1", CancellationToken.None).Result?.PositionSeconds == 900);
    }

    [AvaloniaFact]
    public async Task PlaybackError_ThenClose_StillSavesTheResumePoint()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaisePositionAsync(1100, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 1100);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Error, Error: Zapline.Player.Errors.PlaybackErrorKind.ProviderRefused));
        await TestCatalog.SettleAsync();
        Assert.True(lib.Shell.Player.IsVodActive); // the session still owns the player (Retry reloads it)

        await lib.Shell.CloseVodAsync();

        Assert.Equal(1100, (await repo.GetResumeAsync(ItemKind.Movie, "m1", CancellationToken.None))!.PositionSeconds);
    }

    [AvaloniaFact]
    public async Task PlayNext_CalledTwiceInOneTurn_LoadsTheNextEpisodeOnce()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-1", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        var loads = lib.Player.Loads.Count;

        var first = lib.Shell.Vod!.PlayNextAsync();
        var second = lib.Shell.Vod.PlayNextAsync(); // a countdown tick and a click in the same dispatcher turn
        await Task.WhenAll(first, second);
        await TestCatalog.SettleAsync();

        Assert.Equal(loads + 1, lib.Player.Loads.Count);
        Assert.Equal("e0-1-2", lib.Shell.Vod.Key);
    }

    [AvaloniaFact]
    public async Task PlayAgain_AfterTheEnd_SavesTheRewatch()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaisePositionAsync(5990, 6000);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Player.IsEnded);

        lib.Shell.Vod!.PlayAgainCommand.Execute(null);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Player.RaisePositionAsync(600, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 600);
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(10));

        await TestCatalog.Until(() => repo.GetResumeAsync(ItemKind.Movie, "m1", CancellationToken.None).Result?.PositionSeconds == 600);
    }

    [AvaloniaFact]
    public async Task PlayVod_CalledTwiceWhileASessionExists_LeavesOneSessionThatSaves()
    {
        using var lib = await TestLibrary.CreateAsync();
        var repo = new LibraryRepository(lib.Db, lib.Clock);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(0));
        await lib.Player.RaisePositionAsync(500, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 500); // closing the first session now awaits a real save

        var first = lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        var second = lib.Shell.PlayVodAsync(TestLibrary.Movie(2)); // a double click
        await Task.WhenAll(first, second);
        await TestCatalog.SettleAsync();
        var key = lib.Shell.Vod!.Key;
        var other = key == "m1" ? "m2" : "m1";

        await lib.Player.RaisePositionAsync(700, 6000);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 700);
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(10));
        await TestCatalog.Until(() => repo.GetResumeAsync(ItemKind.Movie, key, CancellationToken.None).Result?.PositionSeconds == 700);
        await TestCatalog.SettleAsync();

        Assert.Null(await repo.GetResumeAsync(ItemKind.Movie, other, CancellationToken.None)); // no orphan keeps saving
    }

    [AvaloniaFact]
    public async Task TracksOfThePreviousEpisode_AreNotShownForTheNext()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-1", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        var oldRequest = lib.Player.Current;
        await lib.Shell.Vod!.PlayNextAsync();

        await lib.Player.RaiseTracksAsync(oldRequest,
            new MediaTrack(1, TrackKind.Audio, "eng", null, "aac", 2, true, true, false),
            new MediaTrack(2, TrackKind.Audio, "ger", null, "aac", 2, false, false, false));
        await TestCatalog.SettleAsync();
        Assert.Empty(lib.Shell.Player.AudioTracks);

        await lib.Player.RaiseTracksAsync(
            new MediaTrack(1, TrackKind.Audio, "eng", null, "aac", 2, true, true, false),
            new MediaTrack(2, TrackKind.Audio, "ger", null, "aac", 2, false, false, false));
        await TestCatalog.Until(() => lib.Shell.Player.AudioTracks.Count == 2);
    }

    [AvaloniaFact]
    public async Task SameChannel_AfterAMovieStoppedThePlayer_StartsAgain()
    {
        using var lib = await TestLibrary.CreateAsync();
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(3);
        live.SelectedChannel = live.Channels[3];
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Shell.CloseVodAsync();
        var loads = lib.Player.Loads.Count;

        await live.PlaySelectedFullscreenAsync(); // Enter on the channel that was playing before the movie

        Assert.Equal(loads + 1, lib.Player.Loads.Count);
        Assert.Equal(StreamKind.Live, lib.Player.Loads[^1].Kind);
    }
}
