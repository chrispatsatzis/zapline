using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

public sealed class SearchViewModelTests
{
    private static async Task<(TestLibrary Lib, SearchViewModel Search)> Open()
    {
        var lib = await TestLibrary.CreateAsync(movies: 300, series: 40, channels: 300);
        await lib.Shell.SearchIndexer!.WhenIdleAsync();
        lib.Shell.OpenSearchCommand.Execute(null);
        return (lib, lib.Shell.Search!);
    }

    private static async Task Type(TestLibrary lib, SearchViewModel search, string text)
    {
        search.Text = text;
        await lib.Clock.AdvanceAsync(SearchViewModel.Debounce);
        await TestCatalog.Until(() => !search.IsSearching);
    }

    [AvaloniaFact]
    public async Task Debounced_Grouped_WithTotals()
    {
        var (lib, search) = await Open();
        using var _ = lib;
        search.Text = "Mo";
        search.Text = "Mov";
        await lib.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(149));
        Assert.Equal(0, search.QueriesRun);
        await lib.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        await TestCatalog.Until(() => !search.IsSearching && search.QueriesRun == 1);

        var movies = Assert.Single(search.Groups);
        Assert.Equal(ItemKind.Movie, movies.Kind);
        Assert.Equal(8, movies.Rows.Count);
        Assert.Equal("Movies · 300", movies.Header);
        Assert.True(search.UsedIndex);
    }

    [AvaloniaFact]
    public async Task ShortText_ShowsTheHint_AndRunsNothing()
    {
        var (lib, search) = await Open();
        using var _ = lib;
        search.Text = "M"; // one character arms no debounce timer, so Type()'s AdvanceAsync would wait for one in vain (review C10)
        await TestCatalog.SettleAsync();
        Assert.Equal("Type at least 2 characters", search.Hint);
        Assert.Equal(0, search.QueriesRun);
        Assert.Empty(search.Groups);
    }

    [AvaloniaFact]
    public async Task NothingFound()
    {
        var (lib, search) = await Open();
        using var _ = lib;
        await Type(lib, search, "zzqq");
        Assert.Equal("Nothing found for \"zzqq\"", search.Hint);
    }

    [AvaloniaFact]
    public async Task ArrowsMoveAcrossGroups_EnterOpensAChannelOnLive_WithoutFullscreen()
    {
        var (lib, search) = await Open();
        using var _ = lib;
        await Type(lib, search, "Channel 12");
        Assert.Equal(ItemKind.Live, search.Groups[0].Kind);

        search.MoveSelection(+1);
        search.MoveSelection(+1);
        var target = search.SelectedRow!;
        await search.OpenSelectedAsync(fullscreen: false);

        Assert.Null(lib.Shell.Search);
        Assert.IsType<LiveViewModel>(lib.Shell.CurrentPage);
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        Assert.Equal(target.Name, lib.Player.Loads[0].Title);
        Assert.False(lib.Shell.Player.IsFullscreen);
        Assert.Equal(target.Hit.CategoryKey, lib.Shell.Live!.SelectedCategory!.Key);
    }

    [AvaloniaFact]
    public async Task OpeningAMovie_SelectsItOnTheMoviesPage()
    {
        var (lib, search) = await Open();
        using var _ = lib;
        await Type(lib, search, "Movie 00042");
        await search.OpenAsync(search.Groups.Single(g => g.Kind == ItemKind.Movie).Rows[0], fullscreen: false);

        var movies = Assert.IsType<MoviesViewModel>(lib.Shell.CurrentPage);
        await TestCatalog.Until(() => movies.SelectedItem?.Key == "m42");
        Assert.Equal(LibraryCategoryItem.AllKey, movies.SelectedCategory!.Key);
        Assert.Equal("", movies.FilterText);
    }

    [AvaloniaFact]
    public async Task ShowAll_OpensThePageFiltered()
    {
        var (lib, search) = await Open();
        using var _ = lib;
        await Type(lib, search, "Series 00");
        await search.ShowAllAsync(search.Groups.Single(g => g.Kind == ItemKind.Series));

        var series = Assert.IsType<SeriesViewModel>(lib.Shell.CurrentPage);
        Assert.Equal("Series 00", series.FilterText);
    }

    [AvaloniaFact]
    public async Task Search_NeverStopsLive()
    {
        var (lib, search) = await Open();
        using var _ = lib;
        var live = lib.Shell.Live!;
        lib.Shell.CloseSearch();
        lib.Shell.ShowLiveCommand.Execute(null);
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[0];
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        var stops = lib.Player.Stops;

        lib.Shell.OpenSearchCommand.Execute(null);
        await Type(lib, lib.Shell.Search!, "Movie");
        lib.Shell.CloseSearch();
        Assert.Equal(stops, lib.Player.Stops);
    }

    [AvaloniaFact]
    public async Task SwitchingAway_WhileTheIndexBuilds_ClosesTheOverlay_AndTheOldProfileCanBeDeletedAfterwards()
    {
        using var lib = await TestLibrary.CreateAsync(movies: 2000, series: 200, channels: 300); // the first pass may still be running
        var firstId = lib.Cat.Profile.Id;
        var firstFile = lib.Cat.Paths.ProfileDatabase(firstId);
        lib.Shell.OpenSearchCommand.Execute(null);
        lib.Shell.Search!.Text = "Movie";

        var second = lib.Cat.AddSecondProfile();
        await lib.Shell.SwitchProfileCommand.ExecuteAsync(new ProfileItem(second.Id, second.Name, "M3U file", false));
        await TestCatalog.Until(() => lib.Shell.SearchIndexer is not null && lib.Shell.Library is not null && lib.Shell.Profiles.Any(p => p.IsActive && p.Id == second.Id));
        Assert.Null(lib.Shell.Search); // the overlay closed with the old profile

        Assert.Null(await lib.Shell.DeleteProfileAsync(firstId)); // a non-active source: no indexer of its own is left
        await TestCatalog.SettleAsync();

        AssertNoDatabaseFiles(firstFile);
        // No error. The second profile's first sync may have finished meanwhile and said so ("Updated · ..."), which is fine.
        Assert.False(lib.Shell is { BannerText: not null, BannerIsError: true }, $"error banner: {lib.Shell.BannerText}");
    }

    /// <summary>Review M13: the OPEN source is deleted while its index is still building, through the one delete path.</summary>
    [AvaloniaFact]
    public async Task DeletingTheOpenProfile_WhileTheIndexBuilds_LeavesNoDatabaseFile_AndNoError()
    {
        using var lib = await TestLibrary.CreateAsync(movies: 2000, series: 200, channels: 300);
        var activeId = lib.Cat.Profile.Id;
        var file = lib.Cat.Paths.ProfileDatabase(activeId);
        var indexer = lib.Shell.SearchIndexer;
        Assert.NotNull(indexer);
        lib.Shell.OpenSearchCommand.Execute(null);
        lib.Shell.Search!.Text = "Movie";
        lib.Cat.AddSecondProfile(); // something to fall back to

        Assert.Null(await lib.Shell.DeleteProfileAsync(activeId));
        await TestCatalog.SettleAsync();

        AssertNoDatabaseFiles(file);
        Assert.NotSame(indexer, lib.Shell.SearchIndexer);
        Assert.Null(lib.Shell.BannerText);
    }

    private static void AssertNoDatabaseFiles(string file)
    {
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(file + "-wal"));
        Assert.False(File.Exists(file + "-shm"));
    }
}
