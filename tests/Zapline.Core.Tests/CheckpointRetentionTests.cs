using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;
using static Zapline.Core.Tests.CatalogWriterTests;

namespace Zapline.Core.Tests;

/// <summary>
/// A checkpoint of a restarted first sync never makes the catalog the user is browsing smaller (review I1): the live
/// rows of categories that are still loading, or not listed yet, stay until their new copy has arrived.
/// </summary>
public sealed class CheckpointRetentionTests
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
    public async Task Checkpoint_KeepsTheLiveRowsOfCategoriesStillLoading()
    {
        using var dir = new TempDir();
        var (db, repo) = await WithOldCatalog(dir);
        var w = await NewSync(db, [new("a", "A", 0), new("b", "B", 1, Loaded: false), new("c", "C", 2, Loaded: false)]);
        await w.AddChannelAsync(Ch("a1", "a", 0), default);
        await w.MarkCategoryLoadedAsync("a", default);

        Assert.True(await w.CheckpointAsync(default));

        Assert.Equal(["a1"], await Keys(repo, "a"));
        Assert.Equal(["b1", "b2", "b3"], await Keys(repo, "b")); // not reached yet: what the user had stays
        Assert.Equal(["c1"], await Keys(repo, "c"));
        Assert.Equal(5, await repo.CountAsync(ChannelQuery.All, default));
        var tables = await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%_prev'"));
        Assert.Equal(0, tables);
        var indexes = await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM sqlite_master WHERE name='ix_channels_category'"));
        Assert.Equal(1, indexes);
    }


    [Fact]
    public async Task Checkpoint_BelowTheMinimum_PublishesNothing()
    {
        using var dir = new TempDir();
        var (db, repo) = await WithOldCatalog(dir);
        var w = await NewSync(db, [new("a", "A", 0)]);
        await w.AddChannelAsync(Ch("a1", "a", 0), default);

        Assert.False(await w.CheckpointAsync(default, minChannels: 6));

        Assert.Equal(6, await repo.CountAsync(ChannelQuery.All, default));
    }


    [Fact]
    public async Task Checkpoint_WhileTheCategoryListIsIncomplete_AlsoKeepsUnlistedLiveCategories()
    {
        using var dir = new TempDir();
        var (db, repo) = await WithOldCatalog(dir);
        var w = await NewSync(db, [new("a", "A", 0)]);
        await w.AddChannelAsync(Ch("a1", "a", 0), default);

        await w.CheckpointAsync(default, keepUnlisted: true);

        Assert.Equal(["A", "B", "C"], (await repo.GetCategoriesAsync(default)).Select(c => c.Name));
        Assert.Equal(["b1", "b2", "b3"], await Keys(repo, "b"));
    }
}
