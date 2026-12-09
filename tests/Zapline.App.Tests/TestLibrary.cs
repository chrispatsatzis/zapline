using Zapline.App.Services;
using Zapline.App.ViewModels;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.App.Tests;

/// <summary>A test catalog with a movie and series library (written directly, no server) and a shell over a FakePlayer.</summary>
internal sealed class TestLibrary : IDisposable
{
    private TestLibrary(TestCatalog cat, ShellViewModel shell, FakePlayer player, TestClock clock)
    {
        Cat = cat;
        Shell = shell;
        Player = player;
        Clock = clock;
    }

    public TestCatalog Cat { get; }

    public ShellViewModel Shell { get; }

    public FakePlayer Player { get; }

    public TestClock Clock { get; }

    public FakeDetails? Details { get; private init; }

    public ProfileDatabase Db => Shell.Library!.Database;

    public static async Task<TestLibrary> CreateAsync(int movies = 500, int series = 50, int episodesPerSeason = 6, int seasons = 2,
        int channels = 200, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? http = null, FakeDetails? details = null,
        Func<IAppUpdater>? updater = null)
    {
        var clock = new TestClock();
        // One fake client for both the sync service and the shell (review C14): nothing reaches the network.
        var client = http is null ? TestHttp.Client() : new HttpClient(new FakeHttpHandler(http));
        var cat = await TestCatalog.CreateAsync(channels, groups: 5, sync: true, http: client, time: clock);
        var db = await cat.Sync.OpenDatabaseAsync(cat.Profile);

        var movieWriter = new LibraryWriter(db, ItemKind.Movie);
        await movieWriter.BeginAsync(CancellationToken.None);
        for (var i = 0; i < 5; i++)
        {
            await movieWriter.AddCategoryAsync(new CategoryRecord("mc" + i, "Movies " + i, i, true, ItemKind.Movie), CancellationToken.None);
        }

        for (var i = 0; i < movies; i++)
        {
            await movieWriter.AddMovieAsync(new MovieRecord("m" + i, "mc" + (i % 5), $"Movie {i:D5}", $"http://img.test/p/{i}.jpg",
                1980 + i % 45, i % 4 == 0 ? null : 5 + i % 50 / 10.0, "mkv", "http://vod.test/movie/" + i + ".mkv", null, null,
                1_700_000_000 + i, i), CancellationToken.None);
        }

        await movieWriter.CommitAsync(new LibraryWriter.CommitOptions(), CancellationToken.None);

        var seriesWriter = new LibraryWriter(db, ItemKind.Series);
        await seriesWriter.BeginAsync(CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            await seriesWriter.AddCategoryAsync(new CategoryRecord("sc" + i, "Series " + i, i, true, ItemKind.Series), CancellationToken.None);
        }

        for (var i = 0; i < series; i++)
        {
            await seriesWriter.AddSeriesAsync(new SeriesRecord("s" + i, "sc" + (i % 3), $"Series {i:D4}", null, 2000 + i % 20, 7.0,
                1_700_000_000 + i, i), CancellationToken.None);
        }

        await seriesWriter.CommitAsync(new LibraryWriter.CommitOptions(), CancellationToken.None);

        var repo = new LibraryRepository(db, clock);
        for (var s = 0; s < Math.Min(series, 3); s++)
        {
            var episodes = new List<EpisodeInfo>();
            for (var season = 1; season <= seasons; season++)
            {
                for (var e = 1; e <= episodesPerSeason; e++)
                {
                    episodes.Add(new EpisodeInfo($"e{s}-{season}-{e}", "s" + s, season, e, $"Episode {e}", "mp4", 2400, null, null, season * 100 + e));
                }
            }

            await repo.SaveSeriesDetailsAsync(new SeriesDetails("s" + s, "Plot", null, null, null, null, 1_700_000_000 + s, clock.GetUtcNow(),
                episodes), CancellationToken.None);
        }

        var player = new FakePlayer();
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(player, null, time: clock), client, clock,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)),
            updates: updater is null ? null : new UpdatesViewModel(updater, cat.Store, clock, TimeSpan.Zero));

        // M3U-file test profile: episode URLs come from the seam, not from Xtream credentials (review C4).
        shell.EpisodeTarget = (_, _, e) => new Zapline.Core.Sources.StreamTarget("http://vod.test/series/" + e.Key + ".mp4", null, null);
        if (details is not null)
        {
            details.Time = clock;
            shell.DetailsOverride = () => details;
        }

        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Library is not null && shell.Live is { IsListLoading: false });
        return new TestLibrary(cat, shell, player, clock) { Details = details };
    }

    public static VodItem Movie(int i, double? start = null) => new(ItemKind.Movie, "m" + i, null, $"Movie {i:D5}", null, null,
        new Zapline.Core.Sources.StreamTarget("http://vod.test/movie/" + i + ".mkv", null, null), start);

    public void Dispose()
    {
        Shell.Dispose();
        Cat.Dispose();
    }
}
