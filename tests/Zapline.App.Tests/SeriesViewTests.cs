using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

public sealed class SeriesViewTests
{
    [AvaloniaFact]
    public async Task RendersTheDetailPane_WithSeasonTabsAndEpisodes()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowSeriesCommand.ExecuteAsync(null);
        var page = (SeriesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsListLoading);
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[0];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 2);
        Dispatcher.UIThread.RunJobs();

        var all = window.GetVisualDescendants().ToList();
        Assert.Equal("Series 0000", all.OfType<TextBlock>().First(t => t.Name == "DetailTitle").Text);
        Assert.Equal("Play S1 · E1", all.OfType<TextBlock>().First(t => t.Name == "PlayLabel").Text);
        Assert.Equal(2, all.OfType<ListBox>().First(l => l.Name == "SeasonTabs").ItemCount);
        Assert.Equal(6, all.OfType<ListBox>().First(l => l.Name == "EpisodeList").ItemCount);
        window.Close();
    }

    // Visual review V5: eight seasons and Specials ran off the right edge of the detail pane, clipped.
    [AvaloniaTheory]
    [InlineData(1360)]
    [InlineData(980)]
    public async Task SeasonTabs_WrapInsteadOfRunningOffTheEdge(int width)
    {
        using var lib = await TestLibrary.CreateAsync(seasons: 9, episodesPerSeason: 2);
        var window = new MainWindow { DataContext = lib.Shell, Width = width, Height = 820 };
        window.Show();
        await lib.Shell.ShowSeriesCommand.ExecuteAsync(null);
        var page = (SeriesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsListLoading);
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[0];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 9);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var tabs = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "SeasonTabs");
        for (var i = 0; i < 9; i++)
        {
            var tab = tabs.ContainerFromIndex(i)!;
            Assert.True(tab.TranslatePoint(new Point(tab.Bounds.Width, 0), tabs)!.Value.X <= tabs.Bounds.Width + 0.5, $"tab {i} is clipped");
        }

        window.Close();
    }

    private static async Task<(MainWindow Window, SeriesViewModel Page)> Open(TestLibrary lib)
    {
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowSeriesCommand.ExecuteAsync(null);
        var page = (SeriesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsListLoading);
        await page.Items!.EnsurePageAsync(0);
        page.SelectedItem = page.Items[0];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 2);
        Dispatcher.UIThread.RunJobs();
        return (window, page);
    }

    // Review I2: Enter on the series list continues; Enter on an episode plays that episode.
    [AvaloniaFact]
    public async Task Enter_OnTheSeriesRow_Continues()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, _) = await Open(lib);
        var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "SeriesList");
        Assert.True(list.ContainerFromIndex(0)!.Focus());

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await TestCatalog.SettleAsync();

        Assert.Equal("Episode 1", lib.Player.Loads.Single().Title);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Enter_OnAnEpisodeRow_PlaysThatEpisode()
    {
        using var lib = await TestLibrary.CreateAsync();
        var (window, _) = await Open(lib);
        var episodes = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "EpisodeList");
        episodes.SelectedIndex = 2;
        Dispatcher.UIThread.RunJobs();
        Assert.True(episodes.ContainerFromIndex(2)!.Focus());

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await TestCatalog.SettleAsync();

        Assert.Equal("Episode 3", lib.Player.Loads.Single().Title);
        window.Close();
    }
}
