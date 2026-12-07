using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;
using static Zapline.Core.Tests.CatalogWriterTests;

namespace Zapline.Core.Tests;

/// <summary>
/// What a sync that could not fetch everything does with the catalog the user already has (review C1, C2, I1):
/// the old rows of a failed category are carried over, a broken category list never drops categories, and a first sync
/// never shows less than the catalog it replaces.
/// </summary>
public sealed class KeepFromLiveTests
{
    private static async Task<(ProfileDatabase Db, CatalogRepository Repo)> WithOldCatalog(TempDir dir)
    {
        var db = await NewDb(dir);
        await Import(db, [new("a", "A", 0), new("b", "B", 1), new("c", "C", 2)],
            [Ch("a1", "a", 0), Ch("a2", "a", 1), Ch("b1", "b", 2), Ch("b2", "b", 3), Ch("b3", "b", 4), Ch("c1", "c", 5)]);
        return (db, new CatalogRepository(db));
    }

    private static async Task<CatalogWriter> NewSync(ProfileDatabase db, IReadOnlyList<CategoryRecord> categories)
    {
        var w = new CatalogWriter(db, 100);
        await w.BeginAsync(default);
        foreach (var c in categories)
        {
            await w.AddCategoryAsync(c, default);
        }

        return w;
    }

    private static async Task<List<string>> Keys(CatalogRepository repo, string category) =>
        (await repo.GetPageAsync(ChannelQuery.ForCategory(category), 0, 100, default)).Select(c => c.Key).ToList();

    [Fact]
    public async Task FailedCategory_WithNothingToKeep_StaysNotLoaded()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var repo = new CatalogRepository(db);
        var w = await NewSync(db, [new("a", "A", 0, Loaded: false), new("b", "B", 1, Loaded: false)]);
        await w.AddChannelAsync(Ch("a1", "a", 0), default);

        var outcome = await w.CommitAsync(new CatalogWriter.CommitOptions(["b"]), default);

        var cats = await repo.GetCategoriesAsync(default);
        Assert.True(cats.Single(c => c.Key == "a").Loaded);
        Assert.False(cats.Single(c => c.Key == "b").Loaded); // not "empty": not loaded
        Assert.Equal((0, 1, 1, 2), (outcome.KeptCategories, outcome.NotLoadedCategories, outcome.Channels, outcome.Categories));
    }

    [Fact]
    public async Task FailedCategory_OnARefresh_KeepsItsOldChannels_AndStaysLoaded()
    {
        using var dir = new TempDir();
        var (db, repo) = await WithOldCatalog(dir);
        var w = await NewSync(db, [new("a", "A", 0, Loaded: false), new("b", "B", 1, Loaded: false), new("c", "C", 2, Loaded: false)]);
        await w.AddChannelAsync(Ch("a1", "a", 0), default); // a lost a channel on the provider: the refresh knows
        await w.AddChannelAsync(Ch("c1", "c", 5), default);
        await w.AddChannelAsync(Ch("c9", "c", 6), default);
        // b was never fetched

        var outcome = await w.CommitAsync(new CatalogWriter.CommitOptions(["b"]), default);

        Assert.Equal(["a1"], await Keys(repo, "a"));
        Assert.Equal(["b1", "b2", "b3"], await Keys(repo, "b")); // the last catalog's copy, in its order
        Assert.Equal(["c1", "c9"], await Keys(repo, "c"));
        var cats = await repo.GetCategoriesAsync(default);
        Assert.All(cats, c => Assert.True(c.Loaded));
        Assert.Equal((1, 0, 6, 3), (outcome.KeptCategories, outcome.NotLoadedCategories, outcome.Channels, outcome.Categories));
        Assert.Equal(6, await repo.CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task FailedCategory_WithAPartialFetch_GetsTheOldChannelsToo_AfterTheNewOnes()
    {
        using var dir = new TempDir();
        var (db, repo) = await WithOldCatalog(dir);
        var w = await NewSync(db, [new("a", "A", 0), new("b", "B", 1, Loaded: false)]);
        await w.AddChannelAsync(Ch("b9", "b", 1_001_000_001), default); // the one channel b delivered before it broke off
        await w.AddChannelAsync(Ch("a1", "a", 0), default);

        await w.CommitAsync(new CatalogWriter.CommitOptions(["b"]), default);

        Assert.Equal(["b9", "b1", "b2", "b3"], await Keys(repo, "b"));
    }

    [Fact]
    public async Task BrokenCategoryList_OnARefresh_BringsBackTheCategoriesItNeverSaw()
    {
        using var dir = new TempDir();
        var (db, repo) = await WithOldCatalog(dir);
        var w = await NewSync(db, [new("a", "A", 0)]); // the list broke off after the first category
        await w.AddChannelAsync(Ch("a1", "a", 0), default);
        await w.AddChannelAsync(Ch("c7", "c", 1), default); // the bulk list still delivered a channel of c: filed as "Other (c)"
        await w.AddCategoryAsync(new("c", "Other (c)", 1), default);

        var outcome = await w.CommitAsync(new CatalogWriter.CommitOptions(CategoryListIncomplete: true), default);

        var cats = await repo.GetCategoriesAsync(default);
        Assert.Equal(["A", "B", "C"], cats.Select(c => c.Name)); // B back with its name, C with its real name again, in the old order
        Assert.Equal(["b1", "b2", "b3"], await Keys(repo, "b"));
        Assert.Equal(["c7"], await Keys(repo, "c")); // the stand-in had its channels: nothing resurrected on top of them
        Assert.Equal(1, outcome.KeptCategories);
    }

    [Fact]
    public async Task BrokenCategoryList_OnAFirstSync_RestoresNothingAndStaysConsistent()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var repo = new CatalogRepository(db);
        var w = await NewSync(db, [new("a", "A", 0)]);
        await w.AddChannelAsync(Ch("a1", "a", 0), default);

        var outcome = await w.CommitAsync(new CatalogWriter.CommitOptions(CategoryListIncomplete: true), default);

        Assert.Equal(["A"], (await repo.GetCategoriesAsync(default)).Select(c => c.Name));
        Assert.Equal((0, 0), (outcome.KeptCategories, outcome.NotLoadedCategories));
    }

    [Fact]
    public async Task Commit_RecordsItsStateInTheSameTransaction()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var repo = new CatalogRepository(db);
        var w = await NewSync(db, [new("a", "A", 0)]);
        await w.AddChannelAsync(Ch("a1", "a", 0), default);
        await w.AddChannelAsync(Ch("a2", "a", 1), default);

        await w.CommitAsync(new CatalogWriter.CommitOptions(
            State: o => [new("last_success", "2026-12-05T00:00:00.0000000+00:00"), new("last_result", $"kept={o.KeptCategories}")],
            CategoryCountsKey: "counts"), default);

        Assert.Equal("2026-12-05T00:00:00.0000000+00:00", await repo.GetStateAsync("last_success", default));
        Assert.Equal("kept=0", await repo.GetStateAsync("last_result", default));
        Assert.Equal("{\"a\":2}", await repo.GetStateAsync("counts", default));
    }

    // ----- through the sync service ---------------------------------------------------------------------------

    private static AsyncFakeHandler Server(int categories, Func<string, bool> failing) =>
        new((r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath == "/get.php")
            {
                return Task.FromResult(FakeHttpHandler.Status(HttpStatusCode.NotFound));
            }

            return XtreamFixture.Action(r) switch
            {
                "" => Task.FromResult(XtreamFixture.Json(XtreamFixture.Auth())),
                "get_live_categories" => Task.FromResult(XtreamFixture.Json(Catalog.Categories(categories))),
                "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id =>
                    Task.FromResult(failing(id) ? FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable) : XtreamFixture.Json(Catalog.CategoryBody(id, 5))),
                _ => Task.FromResult(FakeHttpHandler.Status(HttpStatusCode.InternalServerError)),
            };
        });

    private static XtreamResilientSyncTests_Opts Opts => new();

    private sealed class XtreamResilientSyncTests_Opts
    {
        public Zapline.Core.Sources.Xtream.XtreamSyncOptions Options { get; } =
            new(2, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(20), BreakerPause: TimeSpan.FromMilliseconds(10),
                RetryPassPause: TimeSpan.FromMilliseconds(5), StreamWorkersAfter: TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task Refresh_WithFailingCategories_KeepsTheLastCatalogsRows_AndRecordsSuccess()
    {
        using var dir = new TempDir();
        var down = new HashSet<string>();
        var (service, profile) = PartialCatalogTests.Setup(dir, Server(6, id => down.Contains(id)), new CheckpointPolicy(), Opts.Options);
        Assert.True((await service.SyncAsync(profile, null, default)).Success);
        var repo = await service.OpenRepositoryAsync(profile);
        var before = await service.GetLastSuccessAsync(profile);
        await Task.Delay(5);
        down.Add("2");
        down.Add("5");

        var result = await service.SyncAsync(profile, null, default);

        Assert.True(result.Success);
        Assert.False(result.Incomplete);
        Assert.Equal(2, result.KeptCategories);
        Assert.Equal(0, result.NotLoadedCategories);
        Assert.Equal(30, await repo.CountAsync(ChannelQuery.All, default)); // nothing lost
        Assert.All(await repo.GetCategoriesAsync(default), c => Assert.True(c.Loaded));
        Assert.True(await service.GetLastSuccessAsync(profile) > before);
        Assert.Equal(2, (await service.GetLastResultAsync(profile))!.KeptCategories);
    }

    [Fact]
    public async Task FirstSync_WithFailingCategories_CommitsButIsNotASuccess()
    {
        using var dir = new TempDir();
        var (service, profile) = PartialCatalogTests.Setup(dir, Server(6, id => id is "2" or "5"), new CheckpointPolicy(), Opts.Options);

        var result = await service.SyncAsync(profile, null, default);

        Assert.True(result.Success);
        Assert.True(result.Incomplete);
        Assert.Equal(2, result.NotLoadedCategories);
        var repo = await service.OpenRepositoryAsync(profile);
        Assert.Equal(20, await repo.CountAsync(ChannelQuery.All, default)); // browsable
        var cats = await repo.GetCategoriesAsync(default);
        Assert.Equal(["2", "5"], cats.Where(c => !c.Loaded).Select(c => c.Key));
        Assert.Null(await service.GetLastSuccessAsync(profile)); // so the next start (or Retry) syncs again
        Assert.True(await service.IsStaleAsync(profile));
        Assert.True((await service.GetLastResultAsync(profile))!.Incomplete);
    }

    [Fact]
    public async Task Retry_AfterAnIncompleteFirstSync_CompletesIt()
    {
        using var dir = new TempDir();
        var down = new HashSet<string> { "2" };
        var (service, profile) = PartialCatalogTests.Setup(dir, Server(4, id => down.Contains(id)), new CheckpointPolicy(), Opts.Options);
        Assert.True((await service.SyncAsync(profile, null, default)).Incomplete);
        down.Clear();

        var result = await service.SyncAsync(profile, null, default);

        Assert.False(result.Incomplete);
        Assert.NotNull(await service.GetLastSuccessAsync(profile));
        var repo = await service.OpenRepositoryAsync(profile);
        Assert.All(await repo.GetCategoriesAsync(default), c => Assert.True(c.Loaded));
        Assert.Equal(20, await repo.CountAsync(ChannelQuery.All, default));
    }
}
