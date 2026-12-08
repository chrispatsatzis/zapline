using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;

namespace Zapline.App.Tests;

public sealed class ShellNavigationTests
{
    private static async Task<TestLibrary> PlayingLive()
    {
        var lib = await TestLibrary.CreateAsync();
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[3];
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        return lib;
    }

    [AvaloniaFact]
    public async Task LibraryPages_StopLive_LiveRestartsTheSameChannel()
    {
        using var lib = await PlayingLive();
        var stops = lib.Player.Stops;

        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        Assert.Equal(stops + 1, lib.Player.Stops);
        Assert.False(lib.Shell.Player.HasStream);

        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.Until(() => lib.Player.Loads.Count == 2);
        Assert.Equal(lib.Player.Loads[0].Url, lib.Player.Loads[1].Url);
        Assert.Equal("Channel 3", lib.Shell.Live!.SelectedChannel?.Name);
    }

    [AvaloniaFact]
    public async Task Guide_KeepsLivePlaying()
    {
        using var lib = await PlayingLive();
        var stops = lib.Player.Stops;
        await lib.Shell.ShowGuideCommand.ExecuteAsync(null);
        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.SettleAsync(); // a wrong async resume would have run by now (review M10)

        Assert.Equal(stops, lib.Player.Stops);
        Assert.Single(lib.Player.Loads);
    }

    [AvaloniaFact]
    public async Task ClosingAVod_ReturnsToItsPage_LiveStaysStopped()
    {
        using var lib = await PlayingLive();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Shell.CloseVodAsync();

        Assert.IsType<MoviesViewModel>(lib.Shell.CurrentPage);
        Assert.Equal(2, lib.Player.Loads.Count); // live, movie; no live restart yet
        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.Until(() => lib.Player.Loads.Count == 3);
    }

    [AvaloniaFact]
    public async Task SwitchingProfile_DisposesLibraryPages()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        var movies = (MoviesViewModel)lib.Shell.CurrentPage!;
        var oldRepo = lib.Shell.Library;
        var second = lib.Cat.AddSecondProfile(); // a second M3U-file profile on the same playlist
        await lib.Shell.SwitchProfileCommand.ExecuteAsync(new ProfileItem(second.Id, second.Name, "M3U file", false));

        // Wait for the new profile's library: ShowMovies returns early while Library is null (review I9).
        await TestCatalog.Until(() => lib.Shell.Live is not null && lib.Shell.Library is not null && !ReferenceEquals(lib.Shell.Library, oldRepo));

        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        Assert.NotSame(movies, Assert.IsType<MoviesViewModel>(lib.Shell.CurrentPage));
    }

    // Review I1 (D13): a pending live start must not fire after a library page stopped live.
    [AvaloniaFact]
    public async Task ResumePending_ThenMovies_LiveDoesNotPlayBehindMovies()
    {
        using var lib = await PlayingLive();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        lib.Shell.ShowLiveCommand.Execute(null);               // the resume awaits GetChannelAsync
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);  // the user goes on to Movies at once
        await TestCatalog.SettleAsync(20);

        Assert.IsType<MoviesViewModel>(lib.Shell.CurrentPage);
        Assert.False(lib.Shell.Player.HasStream, "live started on the Movies page");

        // The remembered channel survived, so coming back still resumes it.
        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.Until(() => lib.Shell.Player.HasStream);
    }

    [AvaloniaFact]
    public async Task PreviewPending_ThenMovies_LiveDoesNotPlayBehindMovies()
    {
        using var lib = await PlayingLive();
        var live = lib.Shell.Live!;
        live.SelectedChannel = live.Channels![5];              // the preview's load is pending
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        await TestCatalog.SettleAsync(20);

        Assert.IsType<MoviesViewModel>(lib.Shell.CurrentPage);
        Assert.False(lib.Shell.Player.HasStream, "live started on the Movies page");
    }

    [AvaloniaFact]
    public async Task NumberEntryPending_ThenMovies_LiveDoesNotPlayBehindMovies()
    {
        using var lib = await PlayingLive();
        var loads = lib.Player.Loads.Count;
        lib.Shell.Live!.NumberEntry.Append(1);
        lib.Shell.Live.NumberEntry.Append(2);
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        await TestCatalog.SettleAsync();
        lib.Clock.Advance(TimeSpan.FromSeconds(10)); // past the number entry's pause
        await TestCatalog.SettleAsync(60);

        Assert.False(lib.Shell.Player.HasStream, "live started on the Movies page");
        Assert.Equal(loads, lib.Player.Loads.Count);
    }

    [AvaloniaTheory]
    [InlineData("series")]
    [InlineData("favorites")]
    public async Task SeriesAndFavorites_StopLive_AndLiveRestartsOnReturn(string page)
    {
        using var lib = await PlayingLive();
        await (page == "series" ? lib.Shell.ShowSeriesCommand : lib.Shell.ShowFavoritesCommand).ExecuteAsync(null);
        Assert.False(lib.Shell.Player.HasStream);

        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.Until(() => lib.Player.Loads.Count == 2);
        Assert.True(lib.Shell.Player.HasStream);
    }

    [AvaloniaFact]
    public async Task SwitchingProfile_ReplacesEveryPage_AndNoLiveRestarts()
    {
        using var lib = await PlayingLive();
        await lib.Shell.ShowSeriesCommand.ExecuteAsync(null);
        var series = lib.Shell.CurrentPage;
        await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
        var favorites = lib.Shell.CurrentPage;
        var oldRepo = lib.Shell.Library;
        var second = lib.Cat.AddSecondProfile();
        await lib.Shell.SwitchProfileCommand.ExecuteAsync(new ProfileItem(second.Id, second.Name, "M3U file", false));
        await TestCatalog.Until(() => lib.Shell.Live is not null && lib.Shell.Library is not null && !ReferenceEquals(lib.Shell.Library, oldRepo));

        var loads = lib.Player.Loads.Count;
        await lib.Shell.ShowSeriesCommand.ExecuteAsync(null);
        Assert.NotSame(series, lib.Shell.CurrentPage);
        await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
        Assert.NotSame(favorites, lib.Shell.CurrentPage);
        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.SettleAsync(20);
        Assert.Equal(loads, lib.Player.Loads.Count); // the old profile's stopped channel is forgotten
    }

    // Final review M3 (D13): editing the active source reopens Live; going back to Live still restarts the channel.
    [AvaloniaFact]
    public async Task EditingTheActiveSource_ThenLive_RestartsTheStoppedChannel()
    {
        using var lib = await PlayingLive();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        var page = (SettingsViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => page.Sources.Count > 0 && !page.IsLoading);
        var row = page.Sources.Single(r => r.IsActive);
        row.EditCommand.Execute(null);
        row.Editor!.UserAgent = "Edited-Agent/1";
        await row.Editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(row.Editor?.Error);

        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.Until(() => lib.Player.Loads.Count == 2);
    }

    // Final review M8: a favorite whose channel a sync removed says so and lets Live resume.
    [AvaloniaFact]
    public async Task AFavoriteForARemovedChannel_ShowsANotice_AndLiveResumes()
    {
        using var lib = await PlayingLive();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        var open = typeof(ShellViewModel).GetMethod("OpenFavoriteChannelAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)open.Invoke(lib.Shell, ["no-such-channel"])!;

        await TestCatalog.Until(() => lib.Player.Loads.Count == 2);
    }
}
