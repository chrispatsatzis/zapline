using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

public sealed class FavoritesViewModelTests
{
    [AvaloniaFact]
    public async Task Tabs_CountAndOrderByAdded_ActivatingOpensTheRightPage()
    {
        using var lib = await TestLibrary.CreateAsync();
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        var repo = lib.Shell.Library!;

        // M3U channel keys are derived from the stream, so read them from the list (review M9). The clock moves between
        // favorites so "added" order is not decided by the id tie-break (review C9).
        await live.Repository.SetFavoriteAsync(live.Channels[7].Key, true, CancellationToken.None);
        lib.Clock.Advance(TimeSpan.FromSeconds(1));
        await live.Repository.SetFavoriteAsync(live.Channels[2].Key, true, CancellationToken.None);
        lib.Clock.Advance(TimeSpan.FromSeconds(1));
        await repo.SetFavoriteAsync(ItemKind.Movie, "m30", true, CancellationToken.None);
        lib.Clock.Advance(TimeSpan.FromSeconds(1));
        await repo.SetFavoriteAsync(ItemKind.Movie, "m4", true, CancellationToken.None);
        lib.Clock.Advance(TimeSpan.FromSeconds(1));
        await repo.SetFavoriteAsync(ItemKind.Series, "s1", true, CancellationToken.None);

        await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
        var page = (FavoritesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsLoading);
        Assert.Equal(["Live (2)", "Movies (2)", "Series (1)"], page.Tabs.Select(t => t.Header));

        page.SelectedTab = page.Tabs[1];
        await TestCatalog.Until(() => page.Movies?.Count == 2);
        await page.Movies!.EnsurePageAsync(0);
        Assert.Equal(["m30", "m4"], page.Movies.Take(2).Select(i => i.Key));

        await page.OpenMovieCommand.ExecuteAsync(page.Movies[1]);
        var movies = Assert.IsType<MoviesViewModel>(lib.Shell.CurrentPage);
        await TestCatalog.Until(() => movies.SelectedItem?.Key == "m4");
        Assert.Equal(LibraryCategoryItem.FavoritesKey, movies.SelectedCategory!.Key);
    }

    [AvaloniaFact]
    public async Task LiveFavorite_PlaysOnLive_InTheFavoritesCategory()
    {
        using var lib = await TestLibrary.CreateAsync();
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        await live.Repository.SetFavoriteAsync(live.Channels[5].Key, true, CancellationToken.None);
        await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
        var page = (FavoritesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => page.Channels?.Count == 1);
        await page.Channels!.EnsurePageAsync(0);

        await page.OpenChannelCommand.ExecuteAsync(page.Channels[0]);
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        Assert.Equal("Channel 5", lib.Player.Loads[0].Title);
        Assert.Equal(CategoryItem.FavoritesKey, lib.Shell.Live!.SelectedCategory!.Key);
    }

    [AvaloniaFact]
    public async Task EmptyTab_Explains_AndUnfavoriteReloads()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.Library!.SetFavoriteAsync(ItemKind.Series, "s2", true, CancellationToken.None);
        await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
        var page = (FavoritesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsLoading);
        Assert.Equal("Press S or click ☆ on a channel to add it here.", page.Tabs[0].EmptyText);

        page.SelectedTab = page.Tabs[2];
        await TestCatalog.Until(() => page.Series?.Count == 1);
        await page.Series!.EnsurePageAsync(0);
        await page.RemoveCommand.ExecuteAsync(page.Series[0]);
        await TestCatalog.Until(() => page.Series?.Count == 0);
        Assert.Equal("Series (0)", page.Tabs[2].Header);
    }
}
