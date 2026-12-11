using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

/// <summary>Spec §8 budgets for the M4 pages at the user's library size. Headless Skia; best of 2 runs.</summary>
[Collection("Benchmarks")]
[Trait("Category", "Timing")]
public sealed class LibraryPerformanceTests
{
    private const int Movies = 120_000;
    private const int Series = 12_000;
    private const int Channels = 57_600;

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static async Task<long> Best(Func<Task<long>> run)
    {
        var a = await run();
        var b = await run();
        return Math.Min(a, b);
    }

    private static Task Laid(Window window, Func<bool> condition, int timeoutMs = 10_000) =>
        TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return condition();
        }, timeoutMs);

    private static ListBox List(Window w, string name) => w.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == name);

    [AvaloniaFact]
    public async Task MoviesPage_AtTheUsersSize()
    {
        using var lib = await TestLibrary.CreateAsync(movies: Movies, series: Series, channels: Channels);
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();

        var open = await Best(async () =>
        {
            lib.Shell.ShowLiveCommand.Execute(null);
            var sw = Stopwatch.StartNew();
            await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
            await Laid(window, () => List(window, "MovieList").GetRealizedContainers().Any(c => c.DataContext is LibraryItem { IsLoaded: true }));
            return sw.ElapsedMilliseconds;
        });
        var page = (MoviesViewModel)lib.Shell.CurrentPage!;
        var list = List(window, "MovieList");

        var scroll = await Best(async () =>
        {
            list.ScrollIntoView(0);
            await Laid(window, () => list.GetRealizedContainers().Any(c => c.DataContext is LibraryItem { Index: 0 }));
            var sw = Stopwatch.StartNew();
            list.ScrollIntoView(page.Items!.Count - 1);
            await Laid(window, () => list.GetRealizedContainers().Any(c => c.DataContext is LibraryItem { IsLoaded: true } i && i.Index == page.Items.Count - 1));
            return sw.ElapsedMilliseconds;
        });
        var realized = list.GetRealizedContainers().Count();

        var category = await Best(async () =>
        {
            var target = page.Categories.First(c => !c.IsPinned && c != page.SelectedCategory);
            var sw = Stopwatch.StartNew();
            page.SelectedCategory = target;
            await Laid(window, () => !page.IsListLoading && list.GetRealizedContainers().Any(c => c.DataContext is LibraryItem { IsLoaded: true }));
            return sw.ElapsedMilliseconds;
        });

        page.SelectedCategory = page.Categories.Single(c => c.Key == LibraryCategoryItem.AllKey);
        await Laid(window, () => !page.IsListLoading);
        var sort = await Best(async () =>
        {
            var next = page.Sorts.First(s => s != page.SelectedSort);
            var sw = Stopwatch.StartNew();
            page.SelectedSort = next;
            await Laid(window, () => !page.IsListLoading && list.GetRealizedContainers().Any(c => c.DataContext is LibraryItem { IsLoaded: true }));
            return sw.ElapsedMilliseconds;
        });

        var filter = await Best(async () =>
        {
            if (page.FilterText.Length > 0) // the first run starts unfiltered: setting "" again arms no timer (review C16)
            {
                page.FilterText = "";
                await lib.Clock.AdvanceAsync(LibraryPageViewModel.FilterDebounce);
                await Laid(window, () => !page.IsListLoading);
            }

            page.FilterText = "mov";
            var sw = Stopwatch.StartNew();
            await lib.Clock.AdvanceAsync(LibraryPageViewModel.FilterDebounce);
            await Laid(window, () => !page.IsListLoading && page.Items!.Query.Filter == "mov");
            return sw.ElapsedMilliseconds;
        });

        var indexOf = await Best(async () =>
        {
            var sw = Stopwatch.StartNew();
            await lib.Shell.Library!.IndexOfAsync(LibraryQuery.All(ItemKind.Movie, LibrarySort.Name), "m" + (Movies - 1), CancellationToken.None);
            return sw.ElapsedMilliseconds;
        });

        Log($"movies open {open} ms, scroll-to-end {scroll} ms ({realized} realized), category {category} ms, sort {sort} ms, filter {filter} ms, IndexOf {indexOf} ms");
        Assert.True(open < 1500, $"open {open} ms");
        Assert.True(scroll < 750, $"scroll {scroll} ms");
        Assert.True(realized <= 40, $"{realized} realized");
        Assert.True(category < 300, $"category {category} ms");
        Assert.True(sort < 500, $"sort {sort} ms");
        Assert.True(filter < 300, $"filter {filter} ms");
        Assert.True(indexOf < 100, $"IndexOf {indexOf} ms");
        window.Close();
    }

    [AvaloniaFact]
    public async Task SeriesFavoritesAndSearch_AtTheUsersSize()
    {
        using var lib = await TestLibrary.CreateAsync(movies: Movies, series: Series, channels: Channels, episodesPerSeason: 50, seasons: 6);
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();

        var seriesOpen = await Best(async () =>
        {
            lib.Shell.ShowLiveCommand.Execute(null);
            var sw = Stopwatch.StartNew();
            await lib.Shell.ShowSeriesCommand.ExecuteAsync(null);
            await Laid(window, () => List(window, "SeriesList").GetRealizedContainers().Any(c => c.DataContext is LibraryItem { IsLoaded: true }));
            return sw.ElapsedMilliseconds;
        });
        var series = (SeriesViewModel)lib.Shell.CurrentPage!;
        await series.Items!.EnsurePageAsync(0);
        var seasons = await Best(async () =>
        {
            series.SelectedItem = series.Items[1];
            await Laid(window, () => series.Detail?.Key == "s1");
            var sw = Stopwatch.StartNew();
            series.SelectedItem = series.Items[0];
            await Laid(window, () => series.Detail is { Key: "s0", Seasons.Count: 6 });
            return sw.ElapsedMilliseconds;
        });

        foreach (var i in Enumerable.Range(0, 2000))
        {
            await lib.Shell.Library!.SetFavoriteAsync(ItemKind.Movie, "m" + i * 50, true, CancellationToken.None);
        }

        var favorites = await Best(async () =>
        {
            lib.Shell.ShowLiveCommand.Execute(null);
            var sw = Stopwatch.StartNew();
            await lib.Shell.ShowFavoritesCommand.ExecuteAsync(null);
            var page = (FavoritesViewModel)lib.Shell.CurrentPage!;
            await Laid(window, () => !page.IsLoading);
            return sw.ElapsedMilliseconds;
        });

        await lib.Shell.SearchIndexer!.WhenIdleAsync();
        var worst = 0L;
        foreach (var text in new[] { "ne", "new", "the matrix", "Ελλ" })
        {
            var t = await Best(async () =>
            {
                var sw = Stopwatch.StartNew();
                await new Zapline.Core.Search.SearchRepository(lib.Db).SearchAsync(text, SearchViewModel.PerGroup, CancellationToken.None);
                return sw.ElapsedMilliseconds;
            });
            Log($"search \"{text}\" {t} ms");
            worst = Math.Max(worst, t);
        }

        Log($"series open {seriesOpen} ms, 300 episodes {seasons} ms, favorites {favorites} ms, worst search {worst} ms");
        Assert.True(seriesOpen < 1000, $"series open {seriesOpen} ms");
        Assert.True(seasons < 200, $"seasons {seasons} ms");
        Assert.True(favorites < 500, $"favorites {favorites} ms");
        Assert.True(worst < 150, $"search {worst} ms");
        window.Close();
    }
}
