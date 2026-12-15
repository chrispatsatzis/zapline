using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class SeriesViewModelTests
{
    private static async Task<(TestLibrary Lib, SeriesViewModel Page)> Open(FakeDetails? details = null)
    {
        var lib = await TestLibrary.CreateAsync(details: details);
        await lib.Shell.ShowSeriesCommand.ExecuteAsync(null);
        var page = (SeriesViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => !page.IsListLoading);
        await page.Items!.EnsurePageAsync(0);
        return (lib, page);
    }

    [AvaloniaFact]
    public async Task CachedEpisodes_ShowAtOnce_InSeasonTabs()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        page.SelectedItem = page.Items![0];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 2);

        Assert.Equal(["Season 1", "Season 2"], page.Detail!.Seasons.Select(s => s.Label));
        Assert.Equal(1, page.Detail.SelectedSeason!.Number);
        Assert.Equal(6, page.Detail.Episodes.Count);
        Assert.Equal("E1 · Episode 1", page.Detail.Episodes[0].Heading);
        Assert.Equal("40:00", page.Detail.Episodes[0].DurationText);
        Assert.Equal("Play S1 · E1", page.Detail.PlayText);
    }

    [AvaloniaFact]
    public async Task ContinueFollowsProgress()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        var repo = lib.Shell.Library!;
        await repo.MarkWatchedAsync(ItemKind.Episode, "e0-1-6", "s0", true, CancellationToken.None);
        page.SelectedItem = page.Items![0];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 2);
        Assert.Equal("Continue S2 · E1", page.Detail!.PlayText);
        Assert.Equal(2, page.Detail.SelectedSeason!.Number);

        await repo.SaveProgressAsync(ItemKind.Episode, "e0-1-3", "s0", 600, 2400, CancellationToken.None);
        await page.RefreshDetailAsync();
        Assert.Equal("Continue S1 · E3", page.Detail.PlayText);
        Assert.Equal(0.25, page.Detail.Seasons[0].Episodes[2].Progress);
    }

    [AvaloniaFact]
    public async Task StaleOrMissingEpisodes_AreFetchedOnceAfterSettling()
    {
        var details = new FakeDetails();
        var (lib, page) = await Open(details);
        using var _ = lib;
        page.SelectedItem = page.Items![10]; // s10: no cache
        await lib.Clock.AdvanceAsync(TimeSpan.FromMilliseconds(300));
        await TestCatalog.Until(() => page.Detail?.Episodes.Count == 3);
        Assert.Equal(["s10"], details.SeriesRequests);
    }

    [AvaloniaFact]
    public async Task PlayingAnEpisode_UsesTheShell_AndNextCrossesSeasons()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        page.SelectedItem = page.Items![0];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 2);

        await page.Detail!.Seasons[0].Episodes[5].PlayCommand.ExecuteAsync(null);
        Assert.Equal("Episode 6", lib.Player.Loads[^1].Title);
        await TestCatalog.Until(() => lib.Shell.Vod!.NextTitle == "S2 · E1 · Episode 1");
    }

    [AvaloniaFact]
    public async Task MarkSeasonWatched_UpdatesEveryRow()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        page.SelectedItem = page.Items![1];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 2);

        await page.Detail!.ToggleSeasonWatchedCommand.ExecuteAsync(null);
        Assert.All(page.Detail.Seasons[0].Episodes, e => Assert.True(e.IsWatched));
        Assert.Equal(2, page.Detail.SelectedSeason!.Number); // moves on to where watching continues
        Assert.Equal("Continue S2 · E1", page.Detail.PlayText);
    }

    [AvaloniaFact]
    public async Task ClosingThePlayer_RefreshesEpisodeProgress()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        page.SelectedItem = page.Items![2];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 2);
        await page.Detail!.Episodes[0].PlayCommand.ExecuteAsync(null);
        await lib.Player.RaisePositionAsync(1200, 2400);
        await TestCatalog.Until(() => lib.Shell.Player.Position == 1200);

        await lib.Shell.CloseVodAsync();
        // Closing also refreshes the list, which reselects the row and builds a new Detail: its episodes are empty until
        // they load, so the condition must not index into them.
        await TestCatalog.Until(() => page.Detail?.Episodes.FirstOrDefault()?.Progress == 0.5);
    }

    // Review M4: specials (season 0) never decide "after the last watched", on the page or for Next episode.
    [AvaloniaFact]
    public async Task Specials_DoNotMoveContinue_OrNextEpisode()
    {
        var (lib, page) = await Open();
        using var _ = lib;
        var repo = lib.Shell.Library!;
        var episodes = new List<EpisodeInfo>();
        foreach (var (season, count) in new[] { (1, 3), (2, 3), (0, 1) })
        {
            for (var e = 1; e <= count; e++)
            {
                episodes.Add(new EpisodeInfo($"x{season}-{e}", "s1", season, e, $"Episode {e}", "mp4", 2400, null, null, season * 100 + e));
            }
        }

        await repo.SaveSeriesDetailsAsync(new SeriesDetails("s1", "Plot", null, null, null, null, 1_700_000_001, lib.Clock.GetUtcNow(), episodes),
            CancellationToken.None);
        foreach (var key in new[] { "x1-1", "x1-2", "x1-3", "x2-1", "x2-2", "x0-1" })
        {
            await repo.MarkWatchedAsync(ItemKind.Episode, key, "s1", true, CancellationToken.None);
        }

        page.SelectedItem = page.Items![1];
        await TestCatalog.Until(() => page.Detail?.Seasons.Count == 3);
        Assert.Equal("Continue S2 · E3", page.Detail!.PlayText);

        // Positive control: a regular episode has a next one.
        await page.Detail.Seasons.Single(s => s.Number == 1).Episodes[0].PlayCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => lib.Shell.Vod!.NextTitle == "S1 · E2 · Episode 2");

        // The last regular episode and the (last) special have no "next".
        await page.Detail.Seasons.Single(s => s.Number == 2).Episodes[2].PlayCommand.ExecuteAsync(null);
        await TestCatalog.SettleAsync();
        Assert.Null(lib.Shell.Vod!.NextTitle);
        await page.Detail.Seasons.Single(s => s.Number == 0).Episodes[0].PlayCommand.ExecuteAsync(null);
        await TestCatalog.SettleAsync();
        Assert.Null(lib.Shell.Vod!.NextTitle);
    }
}
