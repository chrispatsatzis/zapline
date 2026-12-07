using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Library;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

public sealed class MoviesViewModelTests
{
    private static async Task<(TestLibrary Lib, MoviesViewModel Movies)> Open(FakeDetails? details = null, int movies = 500)
    {
        var lib = await TestLibrary.CreateAsync(movies: movies, details: details);
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        var page = (MoviesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsListLoading);
        return (lib, page);
    }

    [AvaloniaFact]
    public async Task Categories_PinnedThenProvider_ContinueOnlyWhenNonEmpty()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        Assert.Equal(["@favorites", "@all", "mc0", "mc1", "mc2", "mc3", "mc4"], page.Categories.Select(c => c.Key));
        Assert.Equal(100, page.Categories.Single(c => c.Key == "mc0").Count);
        Assert.Equal("@all", page.SelectedCategory!.Key);
        Assert.Equal(500, page.Items!.Count);
    }

    [AvaloniaFact]
    public async Task ContinueWatching_AppearsAfterProgress_TheRememberedCategoryStays()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        await lib.Shell.Library!.SaveProgressAsync(ItemKind.Movie, "m9", null, 600, 6000, CancellationToken.None);
        await page.RefreshAsync();
        Assert.Equal("@continue", page.Categories[0].Key);

        Assert.Equal("@all", page.SelectedCategory!.Key); // the user's choice is remembered

        lib.Shell.ShowLiveCommand.Execute(null);
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => !page.IsListLoading);
        Assert.Equal("@all", page.SelectedCategory!.Key);
    }

    [AvaloniaFact]
    public async Task SortAndFilter_ReloadThePagedList()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        page.SelectedSort = page.Sorts.Single(s => s.Sort == LibrarySort.Year);
        await TestCatalog.Until(() => !page.IsListLoading && page.Items!.Query.Sort == LibrarySort.Year);
        await page.Items!.EnsurePageAsync(0);
        Assert.Equal(2024, page.Items[0].Year);

        page.FilterText = "movie 0001";
        await lib.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(250));
        await TestCatalog.Until(() => !page.IsListLoading && page.Items!.Count == 10); // Movie 00010..00019
        Assert.Equal("No movies match \"zzz\"", await EmptyFor(page, lib, "zzz"));
    }

    private static async Task<string> EmptyFor(MoviesViewModel page, TestLibrary lib, string filter)
    {
        page.FilterText = filter;
        await lib.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(250));
        await TestCatalog.Until(() => !page.IsListLoading && page.Items!.Count == 0);
        return page.EmptyTitle!;
    }

    [AvaloniaFact]
    public async Task Details_CachedAtOnce_FetchedOnceAfterTheSelectionSettles()
    {
        var details = new FakeDetails();
        var (lib, page) = await Open(details);
        using var _ = lib;
        await page.Items!.EnsurePageAsync(0);
        await lib.Shell.Library!.SaveMovieDetailsAsync(new MovieDetails("m5", "Cached plot", null, null, null, null, null, null, lib.Clock.GetUtcNow()),
            CancellationToken.None);

        // Advance without waiting for a timer (AdvanceAsync requires one armed; a cache hit arms none).
        for (var i = 0; i < 20; i++)
        {
            page.SelectedItem = page.Items[i];
            lib.Clock.Advance(TimeSpan.FromMilliseconds(50));
            await TestCatalog.SettleAsync();
        }

        page.SelectedItem = page.Items[5];
        await TestCatalog.Until(() => page.Detail?.Plot == "Cached plot");
        lib.Clock.Advance(TimeSpan.FromMilliseconds(300));
        await TestCatalog.SettleAsync();
        Assert.Empty(details.MovieRequests); // fresh cache: no request

        page.SelectedItem = page.Items[6];
        await lib.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(300));
        await TestCatalog.Until(() => page.Detail?.Plot == "Plot of m6");
        Assert.Equal(["m6"], details.MovieRequests);
        Assert.Equal("1986 · ★ 5.6 · 1:40:00 · Drama", page.Detail!.FactsLine);
    }

    [AvaloniaFact]
    public async Task DetailFailure_SaysTryLater_ButPlayStillWorks()
    {
        var details = new FakeDetails() { Fail = new DetailUnavailableException(DetailUnavailableException.TryLater) };
        var (lib, page) = await Open(details);
        using var _ = lib;
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[3];
        await lib.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(300));
        await TestCatalog.Until(() => page.Detail?.Error is not null);

        await page.Detail!.PlayCommand.ExecuteAsync(null);
        Assert.Equal("Movie 00003", lib.Player.Loads[^1].Title);
    }

    [AvaloniaFact]
    public async Task ResumePoint_ChangesThePlayButton_AndStartOverStartsAtZero()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        await lib.Shell.Library!.SaveProgressAsync(ItemKind.Movie, "m2", null, 3725, 6000, CancellationToken.None);
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[2];
        await TestCatalog.Until(() => page.Detail?.HasResume == true);

        Assert.Equal("Resume 1:02:05", page.Detail!.PlayText);
        await page.Detail.PlayCommand.ExecuteAsync(null);
        Assert.Equal(3725, lib.Player.Loads[^1].StartSeconds);
        await lib.Shell.CloseVodAsync();
        await page.Detail.StartOverCommand.ExecuteAsync(null);
        Assert.Null(lib.Player.Loads[^1].StartSeconds);
    }

    [AvaloniaFact]
    public async Task Favorite_AndWatched_UpdateTheRowInPlace()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        await page.Items!.EnsurePageAsync(0);
        var row = page.Items[4];
        page.SelectedItem = row;
        await TestCatalog.Until(() => page.Detail?.Key == "m4");

        await page.Detail!.ToggleFavoriteCommand.ExecuteAsync(null);
        await page.Detail.ToggleWatchedCommand.ExecuteAsync(null);
        Assert.True(row.IsFavorite);
        Assert.True(row.IsWatched);
        Assert.Equal(1, await lib.Shell.Library!.CountAsync(LibraryQuery.Favorites(ItemKind.Movie), CancellationToken.None));
    }

    [AvaloniaFact]
    public async Task HideCategory_RemovesItFromTheListAndFromAll()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        await page.HideCategoryCommand.ExecuteAsync(page.Categories.Single(c => c.Key == "mc1"));
        await TestCatalog.Until(() => !page.IsListLoading);

        Assert.DoesNotContain(page.Categories, c => c.Key == "mc1");
        Assert.Equal(400, page.Categories.Single(c => c.Key == "@all").Count);
    }

    // Review I4: a refresh must not undo a selection or category the user picked while it was reading.
    [AvaloniaFact]
    public async Task RefreshRacingTheUser_KeepsTheUsersSelection()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[3];
        await TestCatalog.Until(() => page.Detail?.Key == "m3");

        var refresh = page.RefreshAsync();     // e.g. LibraryKindSwapped, or the player view just closed
        page.SelectedItem = page.Items[7];     // the user arrows on meanwhile
        await refresh;
        await TestCatalog.SettleAsync();

        Assert.Equal("m7", page.SelectedItem?.Key);
    }

    [AvaloniaFact]
    public async Task RefreshRacingTheUser_KeepsTheUsersCategory()
    {
        var (lib, page) = await Open();
        using var _ = lib;

        var refresh = page.RefreshAsync();
        page.SelectedCategory = page.Categories.Single(c => c.Key == "mc2");
        await refresh;
        await TestCatalog.Until(() => !page.IsListLoading);

        Assert.Equal("mc2", page.SelectedCategory?.Key);
    }

    // Review M9: a disposed page ignores the UI.
    [AvaloniaFact]
    public async Task ADisposedPage_IgnoresSelectionAndFilterChanges()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        await page.Items!.EnsurePageAsync(0);
        var items = page.Items;
        page.Dispose();

        page.SelectedItem = items[2];
        page.FilterText = "Movie 0001";
        await TestCatalog.SettleAsync();
        lib.Clock.Advance(TimeSpan.FromSeconds(5)); // past the filter and detail debounces
        await TestCatalog.SettleAsync(60);

        Assert.Null(page.Detail);
        Assert.Same(items, page.Items);
    }
}
