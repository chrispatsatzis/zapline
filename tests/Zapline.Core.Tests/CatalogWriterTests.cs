using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class CatalogWriterTests
{
    internal static ChannelRecord Ch(string key, string cat, int sort, string? name = null, int? number = null) =>
        new(key, cat, number, name ?? key.ToUpperInvariant(), null, "http://h/" + key, null, null, null, sort);

    internal static async Task<ProfileDatabase> NewDb(TempDir dir)
    {
        var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();
        return db;
    }

    internal static async Task Import(ProfileDatabase db, IEnumerable<CategoryRecord> cats, IEnumerable<ChannelRecord> chans, int batch = 5000)
    {
        var w = new CatalogWriter(db, batch);
        await w.BeginAsync(default);
        foreach (var c in cats)
        {
            await w.AddCategoryAsync(c, default);
        }

        foreach (var c in chans)
        {
            await w.AddChannelAsync(c, default);
        }

        await w.CommitAsync(default);
    }

    [Fact]
    public async Task Commit_SwapsCatalog_AndDropsStaging()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        await Import(db, [new("a", "A", 0)], [Ch("x", "a", 0), Ch("y", "a", 1)]);
        await Import(db, [new("b", "B", 0)], [Ch("z", "b", 0)], batch: 1);

        var repo = new CatalogRepository(db);
        var page = await repo.GetPageAsync(ChannelQuery.All, 0, 10, default);
        var tables = await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%staging%'"));
        var index = await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name='ix_channels_category'"));

        Assert.Equal(["z"], page.Select(c => c.Key));
        Assert.Equal(0, tables);
        Assert.Equal(1, index);
    }

    [Fact]
    public async Task Numbers_DefaultToSortPlusOne_ProviderNumberWins()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        await Import(db, [new("a", "A", 0)], [Ch("x", "a", 0), Ch("y", "a", 1, number: 500)]);

        var page = await new CatalogRepository(db).GetPageAsync(ChannelQuery.All, 0, 10, default);

        Assert.Equal([1, 500], page.Select(c => c.Number));
    }

    [Fact]
    public async Task Abort_LeavesLiveCatalogUntouched()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        await Import(db, [new("a", "A", 0)], [Ch("x", "a", 0)]);

        var w = new CatalogWriter(db, 1);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("b", "B", 0), default);
        await w.AddChannelAsync(Ch("z", "b", 0), default);
        await w.AbortAsync();

        var page = await new CatalogRepository(db).GetPageAsync(ChannelQuery.All, 0, 10, default);
        Assert.Equal(["x"], page.Select(c => c.Key));
        Assert.Equal(0, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%staging%'")));
    }

    [Fact]
    public async Task ReaderDuringSync_SeesOldCatalog()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        await Import(db, [new("a", "A", 0)], [Ch("x", "a", 0)]);

        var w = new CatalogWriter(db, 2);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("b", "B", 0), default);
        for (var i = 0; i < 5; i++)
        {
            await w.AddChannelAsync(Ch("n" + i, "b", i), default); // batches of 2 are committed to staging
        }

        var repo = new CatalogRepository(db);
        Assert.Equal(1, await repo.CountAsync(ChannelQuery.All, default));
        await w.CommitAsync(default);
        Assert.Equal(5, await repo.CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task Favorites_SurviveRefresh_OrphanHiddenThenRestored()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var repo = new CatalogRepository(db);
        await Import(db, [new("a", "A", 0)], [Ch("x", "a", 0), Ch("y", "a", 1)]);
        await repo.SetFavoriteAsync("x", true, default);
        await repo.SetFavoriteAsync("y", true, default);
        await repo.RecordHistoryAsync("x", DateTimeOffset.UnixEpoch.AddSeconds(10), default);

        await Import(db, [new("a", "A", 0)], [Ch("x", "a", 0)]);
        var favs = await repo.GetPageAsync(new(ChannelListKind.Favorites), 0, 10, default);
        Assert.Equal(["x"], favs.Select(c => c.Key));
        Assert.Equal(1, await repo.CountAsync(new(ChannelListKind.Recent), default));

        await Import(db, [new("a", "A", 0)], [Ch("x", "a", 0), Ch("y", "a", 1)]);
        favs = await repo.GetPageAsync(new(ChannelListKind.Favorites), 0, 10, default);
        Assert.Equal(["x", "y"], favs.Select(c => c.Key));
    }

    [Fact]
    public async Task DuplicateKeys_AreNotCounted()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var w = new CatalogWriter(db, batchSize: 2);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "A", 0), default);
        await w.AddCategoryAsync(new("a", "A again", 1), default);
        foreach (var c in new[] { Ch("x", "a", 0), Ch("x", "a", 1), Ch("y", "a", 2), Ch("y", "a", 3), Ch("z", "a", 4) })
        {
            await w.AddChannelAsync(c, default);
        }

        await w.CommitAsync(default);

        Assert.Equal(3, w.ChannelsWritten);
        Assert.Equal(1, w.CategoriesWritten);
        Assert.Equal(3, await new CatalogRepository(db).CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task ArrivalOrder_DoesNotChangeTheStoredOrder_Numbers_OrIds()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var channels = new[]
        {
            Ch("a", "c", 10), Ch("b", "c", 20, number: 77), Ch("c", "c", 30), Ch("d", "c", 40), Ch("e", "c", 50, number: 3),
        };

        await Import(db, [new("c", "C", 0)], channels.Reverse(), batch: 2);
        var reversed = await Dump(db);
        await Import(db, [new("c", "C", 0)], channels);
        var inOrder = await Dump(db);

        Assert.Equal(inOrder, reversed);
        Assert.Equal(["1:a:1", "2:b:77", "3:c:3", "4:d:4", "5:e:3"], inOrder); // id:key:number; the numberless ones take their rank
    }

    private static Task<List<string>> Dump(ProfileDatabase db) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, key, number FROM channels ORDER BY id";
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
        {
            list.Add($"{r.GetInt64(0)}:{r.GetString(1)}:{r.GetInt64(2)}");
        }

        return list;
    });

    [Fact]
    public async Task ADuplicateStream_KeepsTheCopyWithTheLowestSortKey_WhicheverArrivesFirst()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var late = Ch("dup", "b", 2_000, name: "From B");
        var early = Ch("dup", "a", 1_000, name: "From A");

        await Import(db, [new("a", "A", 0), new("b", "B", 1)], [late, Ch("z", "b", 2_001), early], batch: 1);

        var page = await new CatalogRepository(db).GetPageAsync(ChannelQuery.All, 0, 10, default);
        Assert.Equal([("dup", "From A", "a"), ("z", "Z", "b")], page.Select(c => (c.Key, c.Name, c.CategoryKey)));
        Assert.Equal(2, await new CatalogRepository(db).CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task CategoriesAnnouncedAsNotLoaded_BecomeLoadedWhenMarked_OrAtTheEnd()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var repo = new CatalogRepository(db);
        var w = new CatalogWriter(db);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "A", 0, Loaded: false), default);
        await w.AddCategoryAsync(new("b", "B", 1, Loaded: false), default);
        await w.AddCategoryAsync(new("c", "C", 2), default);
        await w.AddChannelAsync(Ch("x", "a", 0), default);

        await w.CheckpointAsync(default);
        Assert.Equal([false, false, true], (await repo.GetCategoriesAsync(default)).Select(c => c.Loaded));

        await w.MarkCategoryLoadedAsync("b", default);
        await w.CheckpointAsync(default);
        Assert.Equal([false, true, true], (await repo.GetCategoriesAsync(default)).Select(c => c.Loaded));

        await w.CommitAsync(default);
        Assert.Equal([true, true, true], (await repo.GetCategoriesAsync(default)).Select(c => c.Loaded));
        Assert.Equal(new Dictionary<string, int> { ["a"] = 1 }, await repo.GetCategoryCountsAsync(default));
    }
}
