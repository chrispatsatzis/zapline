using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class DetailServiceTests
{
    private static readonly Profile Xtream = new("p", "X", SourceKind.Xtream, null, XtreamFixture.Server, "UA/1", LiveFormat.Ts, 24);
    private static readonly ProfileSecrets Secrets = new(null, "alice", "s3cret");
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10); // review M12: a regression fails instead of hanging the run

    private sealed class GateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> route) : HttpMessageHandler
    {
        public int InFlight;
        public int MaxInFlight;
        public int Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            var now = Interlocked.Increment(ref InFlight);
            MaxInFlight = Math.Max(MaxInFlight, now);
            try
            {
                return await route(request).WaitAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref InFlight);
            }
        }
    }

    private static async Task<(TempDir, ProfileDatabase, LibraryRepository, FakeTimeProvider)> NewAsync()
    {
        var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        return (dir, db, new LibraryRepository(db, time), time);
    }

    [Fact]
    public async Task FetchMovie_StoresAndReturns_AndStalenessFollowsTheRefreshInterval()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var handler = new GateHandler(_ => Task.FromResult(FakeHttpHandler.Text(XtreamFixture.VodInfo, "application/json")));
            using var service = new DetailService(repo, Xtream, () => Secrets, new HttpClient(handler), time);

            var d = await service.FetchMovieAsync("501", default).WaitAsync(Guard);
            Assert.Equal(8160, d.DurationSeconds);
            Assert.Equal(d, await repo.GetMovieDetailsAsync("501", default));
            Assert.False(service.IsStale(d));
            time.Advance(TimeSpan.FromHours(25));
            Assert.True(service.IsStale(d));
        }
    }

    [Fact]
    public async Task ANewerFetchCancelsTheOlder_OneInFlight()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var handler = new GateHandler(r => r.RequestUri!.Query.Contains("vod_id=1", StringComparison.Ordinal)
                ? first.Task
                : Task.FromResult(FakeHttpHandler.Text(XtreamFixture.VodInfo, "application/json")));
            using var service = new DetailService(repo, Xtream, () => Secrets, new HttpClient(handler), time);

            var older = service.FetchMovieAsync("1", default);
            await TestWait.UntilAsync(() => handler.Count == 1);
            var newer = service.FetchMovieAsync("2", default);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => older.WaitAsync(Guard));
            Assert.Equal(8160, (await newer.WaitAsync(Guard)).DurationSeconds);
            Assert.Equal(1, handler.MaxInFlight);
        }
    }

    [Fact]
    public async Task ServerErrors_BackOff_ThenRecover()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var status = HttpStatusCode.TooManyRequests;
            var handler = new GateHandler(_ => Task.FromResult(status == HttpStatusCode.OK
                ? FakeHttpHandler.Text(XtreamFixture.VodInfo, "application/json")
                : FakeHttpHandler.Status(status)));
            using var service = new DetailService(repo, Xtream, () => Secrets, new HttpClient(handler), time);

            await Assert.ThrowsAsync<DetailUnavailableException>(() => service.FetchMovieAsync("1", default).WaitAsync(Guard));
            await Assert.ThrowsAsync<DetailUnavailableException>(() => service.FetchMovieAsync("1", default).WaitAsync(Guard));
            Assert.Equal(1, handler.Count); // the second call never reached the server

            status = HttpStatusCode.OK;
            time.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(8160, (await service.FetchMovieAsync("1", default).WaitAsync(Guard)).DurationSeconds);
        }
    }

    [Fact]
    public async Task UnreadableCredentials_SayCredentialsNeeded()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            using var service = new DetailService(repo, Xtream, () => throw new CryptographicException(), new HttpClient(new FakeHttpHandler(_ => throw new InvalidOperationException())), time);
            var ex = await Assert.ThrowsAsync<DetailUnavailableException>(() => service.FetchMovieAsync("1", default).WaitAsync(Guard));
            Assert.Equal(SyncResult.Describe(SyncErrorKind.CredentialsNeeded), ex.Message);
        }
    }

    [Fact]
    public async Task FetchSeries_StoresEpisodes_AndLastModifiedMakesItStale()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var handler = new GateHandler(_ => Task.FromResult(FakeHttpHandler.Text(XtreamFixture.SeriesInfo, "application/json")));
            using var service = new DetailService(repo, Xtream, () => Secrets, new HttpClient(handler), time);
            var series = new SeriesInfo("77", "Show", "c", null, null, null, 1700000500);

            var d = await service.FetchSeriesAsync(series, default).WaitAsync(Guard);
            Assert.Equal(3, (await repo.GetSeriesDetailsAsync("77", default))!.Episodes.Count);
            Assert.False(service.IsStale(d, series));
            Assert.True(service.IsStale(d, series with { LastModified = 1700000999 }));
        }
    }

    [Fact]
    public async Task BackOff_DoublesFromFiveSeconds_UpToFiveMinutes()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var handler = new GateHandler(_ => Task.FromResult(FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable)));
            using var service = new DetailService(repo, Xtream, () => Secrets, new HttpClient(handler), time);
            foreach (var seconds in new[] { 5, 10, 20, 40, 80, 160, 300, 300 })
            {
                var before = handler.Count;
                await Assert.ThrowsAsync<DetailUnavailableException>(() => service.FetchMovieAsync("1", default).WaitAsync(Guard));
                Assert.Equal(before + 1, handler.Count);

                time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
                await Assert.ThrowsAsync<DetailUnavailableException>(() => service.FetchMovieAsync("1", default).WaitAsync(Guard));
                Assert.Equal(before + 1, handler.Count); // still blocked a moment before the back-off ends
                time.Advance(TimeSpan.FromMilliseconds(1));
            }
        }
    }

    [Theory]
    [InlineData(null, "pw", XtreamFixture.Server)]
    [InlineData("", "pw", XtreamFixture.Server)]
    [InlineData("u", null, XtreamFixture.Server)]
    [InlineData("u", "pw", null)]
    public async Task EmptyCredentialsOrNoServer_SayCredentialsNeeded_WithoutARequest(string? user, string? pass, string? server)
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var handler = new GateHandler(_ => Task.FromResult(FakeHttpHandler.Text(XtreamFixture.VodInfo, "application/json")));
            using var service = new DetailService(repo, Xtream with { XtreamServer = server }, () => new ProfileSecrets(null, user, pass),
                new HttpClient(handler), time);
            var ex = await Assert.ThrowsAsync<DetailUnavailableException>(() => service.FetchMovieAsync("1", default).WaitAsync(Guard));
            Assert.Equal(SyncResult.Describe(SyncErrorKind.CredentialsNeeded), ex.Message);
            Assert.Equal(0, handler.Count);
        }
    }

    [Fact]
    public async Task AfterDispose_FetchesThrow()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var handler = new GateHandler(_ => Task.FromResult(FakeHttpHandler.Text(XtreamFixture.VodInfo, "application/json")));
            var service = new DetailService(repo, Xtream, () => Secrets, new HttpClient(handler), time);
            service.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => service.FetchMovieAsync("1", default).WaitAsync(Guard));
            Assert.Equal(0, handler.Count);
        }
    }

    [Fact]
    public async Task SeriesDetails_KeepTheListsLastModified_SoAPanelThatDisagreesIsNotAlwaysStale()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            var handler = new GateHandler(_ => Task.FromResult(FakeHttpHandler.Text(XtreamFixture.SeriesInfo, "application/json")));
            using var service = new DetailService(repo, Xtream, () => Secrets, new HttpClient(handler), time);
            var series = new SeriesInfo("77", "Show", "c", null, null, null, 1700000999); // get_series_info says 1700000500

            var d = await service.FetchSeriesAsync(series, default).WaitAsync(Guard);
            Assert.Equal(1700000999, d.LastModified);
            Assert.False(service.IsStale(d, series));
        }
    }

    [Fact]
    public void M3uProfiles_HaveNoDetailApi()
    {
        var m3u = Xtream with { Kind = SourceKind.M3uFile, XtreamServer = null };
        using var service = new DetailService(null!, m3u, () => ProfileSecrets.None, new HttpClient(), TimeProvider.System);
        Assert.False(service.HasDetailApi);
    }
}
