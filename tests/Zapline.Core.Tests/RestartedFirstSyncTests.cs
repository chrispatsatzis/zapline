using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;
using static Zapline.Core.Tests.CatalogWriterTests;

namespace Zapline.Core.Tests;

/// <summary>
/// A first sync that was abandoned leaves a partial catalog behind; the sync that restarts it must never make what the
/// user can browse smaller (I1), must publish what it has when it fails or is cancelled (I2), and must save the account
/// pairs before it publishes URLs that refer to them (I3).
/// </summary>
public sealed class RestartedFirstSyncTests
{
    private static AsyncFakeHandler SlowServer(int categories, int delayMs, Func<string, bool>? failing = null, Action<int>? served = null)
    {
        var count = 0;
        return new(async (r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath == "/get.php")
            {
                return FakeHttpHandler.Status(HttpStatusCode.NotFound);
            }

            switch (XtreamFixture.Action(r))
            {
                case "":
                    return XtreamFixture.Json(XtreamFixture.Auth());
                case "get_live_categories":
                    return XtreamFixture.Json(Catalog.Categories(categories));
                case "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id:
                    await Task.Delay(delayMs, ct);
                    served?.Invoke(Interlocked.Increment(ref count));
                    return failing?.Invoke(id) == true
                        ? FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable)
                        : XtreamFixture.Json(Catalog.CategoryBody(id, 5));
                default:
                    return FakeHttpHandler.Status(HttpStatusCode.InternalServerError);
            }
        });
    }

    private static readonly Zapline.Core.Sources.Xtream.XtreamSyncOptions Quick =
        new(1, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(20), RetryPassPause: TimeSpan.FromMilliseconds(5), StreamWorkersAfter: TimeSpan.FromHours(1));

    /// <summary>What an abandoned first sync leaves: the given categories complete (5 channels each, the ids the fake server uses), no last_success.</summary>
    private static async Task SeedAbandoned(SyncService service, Profile profile, params int[] categories)
    {
        var repo = await service.OpenRepositoryAsync(profile);
        await Import(repo.Database, categories.Select((c, i) => new CategoryRecord(c.ToString(System.Globalization.CultureInfo.InvariantCulture), "Cat " + c, i)),
            categories.SelectMany((c, ci) => Enumerable.Range(1, 5).Select(i =>
                Ch((c * 1000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    c.ToString(System.Globalization.CultureInfo.InvariantCulture), ci * 5 + i - 1))));
        Assert.Null(await service.GetLastSuccessAsync(profile)); // Import swaps; it records no success
    }

    private static CheckpointPolicy Eager => new(1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(80), 5, TimeSpan.Zero, 0);

    [Fact]
    public async Task RestartedFirstSync_NeverPublishesLessThanTheCatalogItReplaces()
    {
        using var dir = new TempDir();
        var (service, profile) = PartialCatalogTests.Setup(dir, SlowServer(10, 30), Eager, Quick);
        await SeedAbandoned(service, profile, 1, 2, 3, 4); // 20 channels already browsable
        var repo = await service.OpenRepositoryAsync(profile);
        var seen = new List<int>();
        service.CatalogSwapped += _ => seen.Add(repo.CountAsync(ChannelQuery.All, default).GetAwaiter().GetResult());

        var result = await service.SyncAsync(profile, null, default);

        Assert.True(result.Success);
        Assert.All(seen, n => Assert.True(n >= 20, "a publish showed " + n + " channels: " + string.Join(",", seen)));
        Assert.Equal(50, await repo.CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task RestartedFirstSync_KeepsTheLiveRowsOfCategoriesItHasNotReached()
    {
        using var dir = new TempDir();
        var (service, profile) = PartialCatalogTests.Setup(dir, SlowServer(10, 30), Eager, Quick);
        await SeedAbandoned(service, profile, 8, 9, 10); // the abandoned run got to the end of the list first (say, parallel workers)
        var repo = await service.OpenRepositoryAsync(profile);
        var swaps = new List<(int Total, int InEight)>();
        service.CatalogSwapped += _ => swaps.Add((
            repo.CountAsync(ChannelQuery.All, default).GetAwaiter().GetResult(),
            repo.CountAsync(ChannelQuery.ForCategory("8"), default).GetAwaiter().GetResult()));

        await service.SyncAsync(profile, null, default);

        Assert.NotEmpty(swaps);
        Assert.All(swaps, s => Assert.Equal(5, s.InEight)); // category 8 was complete before and is never shown empty meanwhile
        Assert.All(swaps, s => Assert.True(s.Total >= 15));
    }

    [Fact]
    public async Task FailedFirstSync_PublishesWhatItHad_BeforeAbortingStaging()
    {
        using var dir = new TempDir();
        // Category 4 onwards answers with a hard failure of the whole login: AuthFailed aborts the sync mid-way.
        var calls = 0;
        var handler = new AsyncFakeHandler(async (r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath == "/get.php")
            {
                return FakeHttpHandler.Status(HttpStatusCode.NotFound);
            }

            switch (XtreamFixture.Action(r))
            {
                case "":
                    return XtreamFixture.Json(XtreamFixture.Auth());
                case "get_live_categories":
                    return XtreamFixture.Json(Catalog.Categories(8));
                case "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id:
                    await Task.Delay(20, ct);
                    return Interlocked.Increment(ref calls) > 3
                        ? throw new InvalidOperationException("provider exploded") // not a SourceException: the generic failure path
                        : XtreamFixture.Json(Catalog.CategoryBody(id, 5));
                default:
                    return FakeHttpHandler.Status(HttpStatusCode.InternalServerError);
            }
        });
        // A policy that never checkpoints on its own: only the final one can have published anything.
        var (service, profile) = PartialCatalogTests.Setup(dir, handler,
            new CheckpointPolicy(1_000_000, TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1), 1_000_000, TimeSpan.FromHours(1), 0), Quick);

        var result = await service.SyncAsync(profile, null, default);

        Assert.False(result.Success);
        var repo = await service.OpenRepositoryAsync(profile);
        Assert.Equal(15, await repo.CountAsync(ChannelQuery.All, default)); // the three finished categories
        var cats = await repo.GetCategoriesAsync(default);
        Assert.Equal(["1", "2", "3"], cats.Where(c => c.Loaded).Select(c => c.Key));
        Assert.All(cats.Where(c => !c.Loaded), c => Assert.Equal(0, c.ChannelCount)); // pending, not "empty"
        Assert.True(await service.IsStaleAsync(profile));
    }

    [Fact]
    public async Task CancelledFirstSync_PublishesWhatItHad_EvenBeforeAnyCheckpoint()
    {
        using var dir = new TempDir();
        using var cts = new CancellationTokenSource();
        var (service, profile) = PartialCatalogTests.Setup(dir, SlowServer(12, 20, served: n =>
            {
                if (n == 4)
                {
                    cts.Cancel(); // after the fourth category was received, with no checkpoint ever due
                }
            }),
            new CheckpointPolicy(1_000_000, TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1), 1_000_000, TimeSpan.FromHours(1), 0), Quick);
        var repo = await service.OpenRepositoryAsync(profile);

        var result = await service.SyncAsync(profile, null, cts.Token);

        Assert.Equal(SyncErrorKind.Cancelled, result.Error);
        Assert.True(await repo.CountAsync(ChannelQuery.All, default) >= 15);
        Assert.True(await service.IsStaleAsync(profile));
    }

    [Fact]
    public async Task CancelledRestart_NeverReplacesALargerCatalogWithASmallerOne()
    {
        using var dir = new TempDir();
        var (service, profile) = PartialCatalogTests.Setup(dir, SlowServer(12, 40),
            new CheckpointPolicy(1_000_000, TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1), 1_000_000, TimeSpan.FromHours(1), 0), Quick);
        await SeedAbandoned(service, profile, 1, 2, 3, 4, 5, 6, 7, 8); // 40 browsable channels
        var repo = await service.OpenRepositoryAsync(profile);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)); // after about two categories

        var result = await service.SyncAsync(profile, null, cts.Token);

        Assert.Equal(SyncErrorKind.Cancelled, result.Error);
        Assert.Equal(40, await repo.CountAsync(ChannelQuery.All, default)); // the final checkpoint was not worth publishing
    }

    // ----- I3 -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task PartialM3uCatalog_HasItsAccountPairsSaved_BeforeItIsPublished()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var file = Path.Combine(dir.Path, "list.m3u");
        await File.WriteAllTextAsync(file, "#EXTM3U\n" + string.Concat(Enumerable.Range(1, 40).Select(i =>
            $"#EXTINF:-1 group-title=\"G\",Channel {i}\nhttp://xt.example:8080/live/alice/s3cret/{1000 + i}.ts\n")));
        var profile = new Profile("pm", "M3U", SourceKind.M3uFile, file, null, "UA/1", LiveFormat.Ts, 24);
        store.Add(profile, ProfileSecrets.None);
        using var service = new SyncService(store, paths, new HttpClient(), TimeProvider.System,
            new SyncServiceOptions(new CheckpointPolicy(5, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 5, TimeSpan.Zero, 0)));
        var pairsAtSwap = new List<int>();
        service.CatalogSwapped += id => pairsAtSwap.Add(store.GetSecrets(store.Profiles.Single(p => p.Id == id)).StreamCredentials?.Count ?? 0);

        var result = await service.SyncAsync(profile, null, default);

        Assert.True(result.Success);
        Assert.True(pairsAtSwap.Count >= 2, "expected partial publishes before the end: " + pairsAtSwap.Count);
        Assert.All(pairsAtSwap, n => Assert.Equal(1, n)); // never published without the pair its URLs point at
    }
}
