using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

public sealed class FavoritesViewTests
{
    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static async Task<(MainWindow Window, FavoritesViewModel Page, ListBox List)> OpenMovies(TestLibrary lib, int favorites)
    {
        for (var i = 0; i < favorites; i++)
        {
            await lib.Shell.Library!.SetFavoriteAsync(ItemKind.Movie, "m" + i, true, CancellationToken.None);
            lib.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
        var page = (FavoritesViewModel)lib.Shell.CurrentPage!;
        page.SelectedTab = page.Tabs[1];
        await TestCatalog.Until(() => !page.IsLoading);
        Dispatcher.UIThread.RunJobs();
        var list = Find<ListBox>(window, "FavoriteMovies");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any() && page.Movies![0].IsLoaded);
        return (window, page, list);
    }

    // Visual review V12: a favorite row showed its own filled star next to the remove star.
    [AvaloniaFact]
    public async Task AFavoriteMovieRow_ShowsOneStar()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, _, list) = await OpenMovies(lib, 1);
        Dispatcher.UIThread.RunJobs();

        var row = list.ContainerFromIndex(0)!;
        var stars = row.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == "\uE735" && t.IsEffectivelyVisible);
        Assert.Equal(1, stars);
        window.Close();
    }

    // Review I2: Enter on a favorite opens it (the ListBox consumed the key before).
    [AvaloniaFact]
    public async Task Enter_OnAFavoriteMovie_OpensMovies()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, _, list) = await OpenMovies(lib, 1);
        list.SelectedIndex = 0;
        Dispatcher.UIThread.RunJobs();
        Assert.True(list.ContainerFromIndex(0)!.Focus());

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await TestCatalog.SettleAsync();

        var movies = Assert.IsType<MoviesViewModel>(lib.Shell.CurrentPage);
        await TestCatalog.Until(() => movies.SelectedItem?.Key == "m0");
        window.Close();
    }

    // Review I6: Delete keeps the position, so a second Delete removes the next favorite.
    [AvaloniaFact]
    public async Task Delete_Twice_RemovesTwoFavorites_AndKeepsThePosition()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, page, list) = await OpenMovies(lib, 10);
        list.SelectedIndex = 3;
        Dispatcher.UIThread.RunJobs();
        Assert.True(list.ContainerFromIndex(3)!.Focus());

        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await TestCatalog.Until(() => page.Tabs[1].Count == 9);
        await TestCatalog.SettleAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(3, list.SelectedIndex);
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await TestCatalog.Until(() => page.Tabs[1].Count == 8);
        await TestCatalog.SettleAsync();

        Assert.Equal(8, page.Tabs[1].Count);
        // m3 and m4 were removed; the order of the others is unchanged.
        Assert.Equal(["m0", "m1", "m2", "m5"], Enumerable.Range(0, 4).Select(i => page.Movies![i].Key));
        window.Close();
    }

    [AvaloniaFact]
    public async Task Delete_OnTheLastRow_MovesTheSelectionUp_AndTheOtherTabsKeepTheirLists()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, page, list) = await OpenMovies(lib, 3);
        var channels = page.Channels;
        list.SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        Assert.True(list.ContainerFromIndex(2)!.Focus());

        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        await TestCatalog.Until(() => page.Tabs[1].Count == 2);
        await TestCatalog.SettleAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, list.SelectedIndex);
        Assert.Same(channels, page.Channels); // only the affected kind reloads (review I6)
        window.Close();
    }

    // Review M7: the keyboard starts in the list.
    [AvaloniaFact]
    public async Task OpeningFavorites_PutsTheFocusOnTheFirstRow()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Shell.Library!.SetFavoriteAsync(ItemKind.Movie, "m4", true, CancellationToken.None);
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
        var page = (FavoritesViewModel)lib.Shell.CurrentPage!;
        page.SelectedTab = page.Tabs[1];
        await TestCatalog.Until(() => !page.IsLoading);
        var list = Find<ListBox>(window, "FavoriteMovies");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any());
        await TestCatalog.SettleAsync();
        Dispatcher.UIThread.RunJobs();

        var focused = window.FocusManager?.GetFocusedElement() as Visual;
        Assert.True(focused is not null && list.IsVisualAncestorOf(focused), $"focus is on {focused?.GetType().Name ?? "nothing"}");
        window.Close();
    }
}
