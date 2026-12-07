using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>Deviation 5: the library phase, through the real SyncService against fake servers.</summary>
public sealed class LibrarySyncTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static (SyncService Service, Profile Profile, ManualTime Clock) Xtream(TempDir dir, HttpMessageHandler handler)
    {
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var profile = new Profile("x1", "Xt", SourceKind.Xtream, null, "http://xt.example:8080", "UA/1", LiveFormat.Ts, 24);
        store.Add(profile, new ProfileSecrets(null, "alice", "s3cret"));
        var clock = new ManualTime(Now);
        var options = new SyncServiceOptions(Xtream: XtreamResilientSyncTests.Fast);
        return (new SyncService(store, paths, new HttpClient(handler), clock, options), profile, clock);
    }

    private static Task<string> Rows(ProfileDatabase db, string sql) =>
        db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, sql) ?? "");

    [Fact]
    public async Task Xtream_MoviesAndSeries_LandWithTheirState()
    {
        using var dir = new TempDir();
        var (service, profile, _) = Xtream(dir, XtreamLibraryTests.Handler());
        string? swapped = null;
        service.LibrarySwapped += id => swapped = id;
        Assert.True(await service.IsLibraryStaleAsync(profile));

        var result = await service.SyncLibraryAsync(profile, null, default);

        Assert.True(result.Success);
        Assert.Equal((3, 2), (result.Movies, result.Series));
        Assert.Equal("x1", swapped);
        Assert.False(await service.IsLibraryStaleAsync(profile));
        var db = await service.OpenDatabaseAsync(profile);
        Assert.Equal("501|10|Heat|mkv|1995", await Rows(db, "SELECT key || '|' || category_key || '|' || name || '|' || container_ext || '|' || year FROM movies WHERE key = '501'"));
        Assert.Equal("900|20|The Wire|2002", await Rows(db, "SELECT key || '|' || category_key || '|' || name || '|' || year FROM series WHERE key = '900'"));
        Assert.Equal("{\"10\":2,\"11\":1}", await Rows(db, "SELECT value FROM sync_state WHERE name = 'xtream_category_counts_movie'"));
        Assert.DoesNotContain("s3cret", await Rows(db, "SELECT group_concat(value, ' ') FROM sync_state"));
        Assert.DoesNotContain("s3cret", await Rows(db, "SELECT group_concat(stream_url_or_id, ' ') FROM movies"));
    }

    [Fact]
    public async Task SeriesFailing_DoesNotStopMovies_AndKeepsTheOldSeries()
    {
        using var dir = new TempDir();
        var failSeries = false;
        var good = XtreamLibraryTests.Handler();
        var bad = XtreamLibraryTests.Handler(seriesFails: true);
        var (service, profile, clock) = Xtream(dir, new AsyncFakeHandler((r, ct) =>
            failSeries ? bad.Route(r, ct) : good.Route(r, ct)));
        Assert.True((await service.SyncLibraryAsync(profile, null, default)).Success);
        clock.Now = Now.AddDays(2);
        failSeries = true;

        var result = await service.SyncLibraryAsync(profile, null, default);

        Assert.False(result.Success);
        var movies = result.Kinds.Single(k => k.Kind == ItemKind.Movie);
        var series = result.Kinds.Single(k => k.Kind == ItemKind.Series);
        Assert.True(movies.Success);
        Assert.False(series.Success);
        Assert.NotNull(series.Message);
        Assert.DoesNotContain("s3cret", series.Message);
        var db = await service.OpenDatabaseAsync(profile);
        Assert.Equal("2", await Rows(db, "SELECT COUNT(*) FROM series"));
        Assert.Equal(Now.AddDays(2).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            await Rows(db, "SELECT value FROM sync_state WHERE name = 'library_movie_last_success'"));
        Assert.Equal(Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            await Rows(db, "SELECT value FROM sync_state WHERE name = 'library_series_last_success'"));
        Assert.True(await service.IsLibraryStaleAsync(profile));
    }

    /// <summary>Movies fresh, series failed two days later: only the series are due.</summary>
    private static async Task<(SyncService Service, Profile Profile, ManualTime Clock, List<string> Actions)> SeriesFailedLast(TempDir dir)
    {
        var failSeries = false;
        var actions = new List<string>();
        var good = XtreamLibraryTests.Handler();
        var bad = XtreamLibraryTests.Handler(seriesFails: true);
        var (service, profile, clock) = Xtream(dir, new AsyncFakeHandler((r, ct) =>
        {
            lock (actions)
            {
                actions.Add(XtreamFixture.Action(r));
            }

            return failSeries ? bad.Route(r, ct) : good.Route(r, ct);
        }));
        Assert.True((await service.SyncLibraryAsync(profile, null, default)).Success);
        clock.Now = Now.AddDays(2);
        failSeries = true;
        var failed = await service.SyncLibraryAsync(profile, null, default);
        Assert.False(failed.Success);
        return (service, profile, clock, actions);
    }

    [Fact]
    public async Task OnlyTheStaleKind_IsDownloadedAgain()
    {
        using var dir = new TempDir();
        var (service, profile, _, actions) = await SeriesFailedLast(dir);
        Assert.Equal([ItemKind.Series], await service.GetStaleLibraryKindsAsync(profile));
        int Count(string prefix)
        {
            lock (actions)
            {
                return actions.Count(a => a.StartsWith(prefix, StringComparison.Ordinal));
            }
        }

        var vodBefore = Count("get_vod");
        var seriesBefore = Count("get_series");

        var result = await service.SyncLibraryAsync(profile, null, default, [ItemKind.Series]);

        Assert.Equal(vodBefore, Count("get_vod")); // a failing get_series no longer re-downloads every movie
        Assert.True(Count("get_series") > seriesBefore);
        Assert.Equal([ItemKind.Series], result.Kinds.Select(k => k.Kind));
    }

    [Fact]
    public async Task FailedKind_IsNotRetriedAutomaticallyBeforeThreeHours_ButAManualRunIgnoresTheBackoff()
    {
        using var dir = new TempDir();
        var (service, profile, clock, _) = await SeriesFailedLast(dir);

        clock.Now = Now.AddDays(2).AddHours(1);
        Assert.False(await service.IsLibraryStaleAsync(profile, automatic: true));
        Assert.Empty(await service.GetStaleLibraryKindsAsync(profile, automatic: true));
        Assert.True(await service.IsLibraryStaleAsync(profile)); // the manual path
        Assert.Equal([ItemKind.Series], await service.GetStaleLibraryKindsAsync(profile));

        clock.Now = Now.AddDays(2).AddHours(3).AddMinutes(1);
        Assert.Equal([ItemKind.Series], await service.GetStaleLibraryKindsAsync(profile, automatic: true));
    }

    [Fact]
    public async Task M3u_FilesVodEntriesAsMovies_FromTheSamePlaylist()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var file = M3uFixture.WriteFile(dir, M3uFixture.Generate(40, groups: 4, vodEvery: 10));
        var profile = new Profile("p1", "File", SourceKind.M3uFile, file, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        store.Add(profile, ProfileSecrets.None);
        var service = new SyncService(store, paths, new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Status(System.Net.HttpStatusCode.NotFound))), new ManualTime(Now));

        var result = await service.SyncAsync(profile, null, default);

        Assert.True(result.Success, result.Message);
        Assert.Equal((36, 4), (result.Channels, result.Movies));
        var db = await service.OpenDatabaseAsync(profile);
        Assert.Equal("4", await Rows(db, "SELECT COUNT(*) FROM movies"));
        Assert.Equal("0", await Rows(db, "SELECT COUNT(*) FROM movies WHERE stream_url_or_id NOT LIKE '%/movie/{zl:u:0}/{zl:p:0}/%'"));
        Assert.Equal("ts", await Rows(db, "SELECT DISTINCT container_ext FROM movies"));
        Assert.Equal("live|4", await Rows(db, "SELECT 'live|' || COUNT(*) FROM categories WHERE kind = 'live'"));
        Assert.Equal("movie|2", await Rows(db, "SELECT 'movie|' || COUNT(*) FROM categories WHERE kind = 'movie'")); // VOD lines i = 9, 19, 29, 39 sit in groups 1 and 3
        Assert.False(await service.IsLibraryStaleAsync(profile));

        Assert.True((await service.SyncAsync(profile, null, default)).Success); // a re-sync replaces, never duplicates
        Assert.Equal("4|6", await Rows(db, "SELECT (SELECT COUNT(*) FROM movies) || '|' || (SELECT COUNT(*) FROM categories)"));
    }

    private static AsyncFakeHandler WithLive(AsyncFakeHandler library) => new((r, ct) => XtreamFixture.Action(r) switch
    {
        "get_live_categories" => XtreamResilientSyncTests.Json(XtreamFixture.Categories),
        "get_live_streams" => XtreamResilientSyncTests.Json(XtreamFixture.Query(r, "category_id") is { } id
            ? XtreamFixture.StreamsInCategory(id)
            : XtreamFixture.Streams()),
        _ => library.Route(r, ct),
    });

    [Fact]
    public async Task ProviderWithoutVodOrSeries_NullCategoryLists_AreZeroItems_NotAFailure()
    {
        using var dir = new TempDir();
        var (service, profile, _) = Xtream(dir, new AsyncFakeHandler((r, _) => XtreamFixture.Action(r) switch
        {
            "" => XtreamResilientSyncTests.Json(XtreamFixture.Auth()),
            "get_vod_categories" or "get_series_categories" => XtreamResilientSyncTests.Json("null"),
            "get_vod_streams" or "get_series" => XtreamResilientSyncTests.Json("null"),
            _ => XtreamResilientSyncTests.Status(System.Net.HttpStatusCode.NotFound),
        }));

        var result = await service.SyncLibraryAsync(profile, null, default);

        Assert.True(result.Success, string.Join(";", result.Kinds.Select(k => k.Message)));
        Assert.Equal((0, 0), (result.Movies, result.Series));
        Assert.False(await service.IsLibraryStaleAsync(profile)); // not retried every hour
    }

    [Fact]
    public async Task EmptyBodyCategoryList_IsZeroItemsToo()
    {
        using var dir = new TempDir();
        var (service, profile, _) = Xtream(dir, new AsyncFakeHandler((r, _) => XtreamFixture.Action(r) switch
        {
            "" => XtreamResilientSyncTests.Json(XtreamFixture.Auth()),
            "get_vod_categories" or "get_series_categories" => XtreamResilientSyncTests.Json(""),
            _ => XtreamResilientSyncTests.Json("[]"),
        }));

        Assert.True((await service.SyncLibraryAsync(profile, null, default)).Success);
    }

    [Fact]
    public async Task LibraryResync_WithOneFailedCategory_KeepsItsOldRows()
    {
        using var dir = new TempDir();
        var drama = false;
        var good = XtreamLibraryTests.Handler();
        var (service, profile, clock) = Xtream(dir, new AsyncFakeHandler((r, ct) =>
            drama && XtreamFixture.Action(r) == "get_vod_streams" && (XtreamFixture.Query(r, "category_id") is "11" or null)
                ? XtreamResilientSyncTests.Status(System.Net.HttpStatusCode.InternalServerError) // the bulk list and Drama fail
                : good.Route(r, ct)));
        Assert.True((await service.SyncLibraryAsync(profile, null, default)).Success);
        clock.Now = Now.AddDays(2);
        drama = true;

        var result = await service.SyncLibraryAsync(profile, null, default);

        Assert.True(result.Kinds.Single(k => k.Kind == ItemKind.Movie).Success, string.Join(";", result.Kinds.Select(k => k.Message)));
        var db = await service.OpenDatabaseAsync(profile);
        Assert.Equal("501,502,503", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM movies ORDER BY key)"));
        Assert.Equal("10,11", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM categories WHERE kind = 'movie' ORDER BY key)"));
    }

    [Fact]
    public async Task ChannelResync_AfterTheLibraryPhase_KeepsMovieAndSeriesCategoriesAndRows()
    {
        using var dir = new TempDir();
        var (service, profile, clock) = Xtream(dir, WithLive(XtreamLibraryTests.Handler()));
        Assert.True((await service.SyncLibraryAsync(profile, null, default)).Success);

        clock.Now = Now.AddDays(1);
        var channels = await service.SyncAsync(profile, null, default);

        Assert.True(channels.Success, channels.Message);
        var db = await service.OpenDatabaseAsync(profile);
        Assert.Equal("3|2", await Rows(db, "SELECT (SELECT COUNT(*) FROM movies) || '|' || (SELECT COUNT(*) FROM series)"));
        Assert.Equal("movie:10,movie:11,series:20", await Rows(db, """
            SELECT group_concat(kind || ':' || key, ',') FROM (SELECT kind, key FROM categories WHERE kind <> 'live' ORDER BY kind, key)
            """));
        Assert.True(Convert.ToInt32(await Rows(db, "SELECT COUNT(*) FROM channels")) > 0);
    }

    private static AsyncFakeHandler StallOnMovieList(TaskCompletionSource stalled, AsyncFakeHandler library) => new(async (r, ct) =>
    {
        if (XtreamFixture.Action(r) == "get_vod_streams")
        {
            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }

        return await library.Route(r, ct);
    });

    [Fact]
    public async Task CancellingDuringTheLibraryPhase_StopsPromptly_AndLeavesTheOldLibraryAndNoWorkTables()
    {
        using var dir = new TempDir();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stall = false;
        var good = XtreamLibraryTests.Handler();
        var slow = StallOnMovieList(stalled, good);
        var (service, profile, clock) = Xtream(dir, new AsyncFakeHandler((r, ct) => stall ? slow.Route(r, ct) : good.Route(r, ct)));
        Assert.True((await service.SyncLibraryAsync(profile, null, default)).Success);
        clock.Now = Now.AddDays(2);
        stall = true;
        using var cts = new CancellationTokenSource();

        var running = service.SyncLibraryAsync(profile, null, cts.Token);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        var ex = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(ex is null or OperationCanceledException, ex?.ToString());
        var db = await service.OpenDatabaseAsync(profile);
        Assert.Equal("3", await Rows(db, "SELECT COUNT(*) FROM movies"));
        Assert.Equal("0", await Rows(db, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%staging%' OR name LIKE '%\\_sorted' ESCAPE '\\'"));
    }

    [Fact]
    public async Task DeletingTheProfile_DuringTheLibraryPhase_StopsItAndRemovesTheFiles()
    {
        using var dir = new TempDir();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (service, profile, _) = Xtream(dir, StallOnMovieList(stalled, XtreamLibraryTests.Handler()));
        var running = service.SyncLibraryAsync(profile, null, default);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await service.DeleteProfileDataAsync(profile.Id).WaitAsync(TimeSpan.FromSeconds(10));

        var ex = await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(ex is null or OperationCanceledException, ex?.ToString());
        Assert.False(File.Exists(new AppPaths(dir.Path, false).ProfileDatabase(profile.Id)));
    }
}
