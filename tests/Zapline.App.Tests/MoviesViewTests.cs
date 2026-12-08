using Avalonia.Headless;
using Avalonia.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Controls;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

public sealed class MoviesViewTests
{
    [AvaloniaFact]
    public async Task RendersVirtualizedRows_AndTheDetailPane()
    {
        using var lib = await TestLibrary.CreateAsync(movies: 20_000);
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        var page = (MoviesViewModel)lib.Shell.CurrentPage!;
        var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "MovieList");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any());

        Assert.InRange(list.GetRealizedContainers().Count(), 5, 30);
        Assert.InRange(page.Items!.PagesRequested, 1, 2);
        page.SelectedItem = page.Items[0];
        await TestCatalog.Until(() => page.Detail is not null);
        Dispatcher.UIThread.RunJobs();
        var title = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "DetailTitle");
        Assert.Equal("Movie 00000", title.Text);
        Assert.Contains(window.GetVisualDescendants().OfType<PosterImage>(), p => p.Name == "DetailPoster");
        window.Close();
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static async Task<(MainWindow Window, MoviesViewModel Page, ListBox List)> OpenWithRowFocused(TestLibrary lib, int index)
    {
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        var page = (MoviesViewModel)lib.Shell.CurrentPage!;
        var list = Find<ListBox>(window, "MovieList");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any());
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[index];
        await TestCatalog.Until(() => page.Detail?.Key == "m" + index);
        Dispatcher.UIThread.RunJobs();
        Assert.True(list.ContainerFromIndex(index)!.Focus());
        return (window, page, list);
    }

    // Visual review V4: a filtered list kept the old pixel offset and opened from the middle.
    [AvaloniaFact]
    public async Task ANewList_StartsAtItsTop()
    {
        using var lib = await TestLibrary.CreateAsync(movies: 2_000);
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        var page = (MoviesViewModel)lib.Shell.CurrentPage!;
        var list = Find<ListBox>(window, "MovieList");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any());
        list.Scroll!.Offset = new Vector(0, 3_000);
        window.UpdateLayout();
        Assert.True(list.Scroll.Offset.Y > 0);

        page.FilterText = "Movie 001";
        await lib.Clock.AdvanceAsync(LibraryPageViewModel.FilterDebounce);
        await TestCatalog.Until(() => !page.IsListLoading && page.Items!.Query.Filter == "Movie 001");
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        Assert.Equal(0, list.Scroll.Offset.Y);
        window.Close();
    }

    // Review I2: the ListBox consumed Enter before the page's handler saw it.
    [AvaloniaFact]
    public async Task Enter_OnAMovieRow_Plays()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, _, _) = await OpenWithRowFocused(lib, 2);

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await TestCatalog.SettleAsync();

        Assert.Single(lib.Player.Loads);
        window.Close();
    }

    [AvaloniaFact]
    public async Task S_OnAMovieRow_TogglesTheFavorite()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, page, _) = await OpenWithRowFocused(lib, 2);

        window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.None);
        await TestCatalog.Until(() => page.Detail?.IsFavorite == true); // set once the favorite is saved
        window.Close();
    }

    // Review I3: Esc closes the player view; the keyboard must be back in the list (arrows, Enter and S keep working).
    [AvaloniaFact]
    public async Task Esc_FromThePlayerView_PutsTheFocusBackInTheList()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, page, list) = await OpenWithRowFocused(lib, 2);

        var before = page.Detail;
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await TestCatalog.Until(() => lib.Shell.Player.IsVodView);
        Dispatcher.UIThread.RunJobs();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await TestCatalog.Until(() => !lib.Shell.Player.IsVodView);
        // Closing saves, then refreshes the list, which reselects the row and builds a new Detail: an S pressed before
        // that would toggle the old one, and the new one shows the row as it was read.
        await TestCatalog.Until(() => page.Detail is { } d && d != before);
        await TestCatalog.Until(() => !page.IsListLoading);
        await TestCatalog.SettleAsync();
        Dispatcher.UIThread.RunJobs();

        var focused = window.FocusManager?.GetFocusedElement() as Visual;
        Assert.True(focused is not null && list.IsVisualAncestorOf(focused), $"focus is on {focused?.GetType().Name ?? "nothing"}");

        // And the keys work again without a click: S toggles the favorite of the selected movie.
        window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.None);
        await TestCatalog.Until(() => page.Detail?.IsFavorite == true); // set once the favorite is saved
        window.Close();
    }

    // Review M6: a long plot has "More"; the watched button's accessible name follows its label.
    [AvaloniaFact]
    public async Task Detail_HasPlotMore_AndTheWatchedButtonNameFollowsTheState()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, page, _) = await OpenWithRowFocused(lib, 2);
        await lib.Shell.Library!.SaveMovieDetailsAsync(new MovieDetails("m2", string.Join(' ', Enumerable.Repeat("A long plot sentence.", 80)), null, null, null,
            null, null, null, lib.Clock.GetUtcNow()), CancellationToken.None);
        await page.RefreshAsync();
        await TestCatalog.Until(() => page.Detail?.Plot is not null);
        Dispatcher.UIThread.RunJobs();

        var plot = Find<TextBlock>(window, "PlotText");
        var more = Find<Button>(window, "PlotMore");
        Assert.Equal(8, plot.MaxLines);
        more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, plot.MaxLines);
        Assert.Equal("Less", more.Content);

        var watched = Find<Button>(window, "WatchedButton");
        Assert.Equal("Mark as watched", Avalonia.Automation.AutomationProperties.GetName(watched));
        await page.Detail!.ToggleWatchedCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Mark as unwatched", Avalonia.Automation.AutomationProperties.GetName(watched));
        window.Close();
    }

    // Review M5: the detail column has a reading width and the backdrop keeps its 16:9 aspect (capped).
    [AvaloniaTheory]
    [InlineData(980, 600)]
    [InlineData(2560, 1440)]
    public async Task DetailPane_KeepsAReadingWidth_AndABackdropAspect(int width, int height)
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = width, Height = height };
        window.Show();
        await lib.Shell.ShowMoviesCommand.ExecuteAsync(null);
        var page = (MoviesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsListLoading);
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[1];
        await TestCatalog.Until(() => page.Detail is not null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var title = Find<TextBlock>(window, "DetailTitle");
        Assert.True(title.Bounds.Width <= 880, $"title column {title.Bounds.Width}");
        var backdrop = window.GetVisualDescendants().OfType<PosterImage>().First(p => p.Name != "DetailPoster" && ReferenceEquals(p.DataContext, page.Detail));
        var expected = Math.Clamp(Math.Min(backdrop.Bounds.Width, 880) * 9 / 16, 160, 360);
        Assert.True(Math.Abs(backdrop.Bounds.Height - expected) <= 3, $"backdrop {backdrop.Bounds.Size}, expected height {expected}");
        Assert.True(backdrop.Bounds.Width / backdrop.Bounds.Height < 4, $"backdrop {backdrop.Bounds.Size}");
        window.Close();
    }
}
