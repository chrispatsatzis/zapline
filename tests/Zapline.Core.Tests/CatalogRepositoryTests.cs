using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;
using static Zapline.Core.Tests.CatalogWriterTests;

namespace Zapline.Core.Tests;

public sealed class CatalogRepositoryTests
{
    private static async Task<(TempDir Dir, ProfileDatabase Db, CatalogRepository Repo)> Seed()
    {
        var dir = new TempDir();
        var db = await NewDb(dir);
        await Import(db,
            [new("news", "News", 0), new("sport", "Sport", 1), new("adult", "Adult", 2)],
            [
                Ch("bbc", "news", 0, "BBC News"), Ch("cnn", "news", 1, "CNN"), Ch("tf1", "news", 2, "TF1 Télé"),
                Ch("sky", "sport", 3, "Sky Sports 100%"), Ch("bt", "sport", 4, "BT_Sport"),
                Ch("xx", "adult", 5, "XX"),
            ]);
        return (dir, db, new CatalogRepository(db));
    }

    [Fact]
    public async Task Categories_WithCounts_InProviderOrder_HiddenOmitted()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;
        await repo.SetCategoryHiddenAsync("adult", true, default);

        var cats = await repo.GetCategoriesAsync(default);

        Assert.Equal([("news", 3), ("sport", 2)], cats.Select(c => (c.Key, c.ChannelCount)));
    }

    [Fact]
    public async Task Paging_AndCategoryFilter()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Equal(["cnn", "tf1"], (await repo.GetPageAsync(ChannelQuery.All, 1, 2, default)).Select(c => c.Key));
        Assert.Equal(["sky", "bt"], (await repo.GetPageAsync(ChannelQuery.ForCategory("sport"), 0, 50, default)).Select(c => c.Key));
        Assert.Equal(2, await repo.CountAsync(ChannelQuery.ForCategory("sport"), default));
    }

    [Fact]
    public async Task Filter_FoldsDiacritics_AndEscapesWildcards()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Equal(["tf1"], (await repo.GetPageAsync(ChannelQuery.All.WithFilter("TELE"), 0, 10, default)).Select(c => c.Key));
        Assert.Equal(["sky"], (await repo.GetPageAsync(ChannelQuery.All.WithFilter("100%"), 0, 10, default)).Select(c => c.Key));
        Assert.Equal(["bt"], (await repo.GetPageAsync(ChannelQuery.All.WithFilter("t_s"), 0, 10, default)).Select(c => c.Key));
        Assert.Equal(0, await repo.CountAsync(ChannelQuery.All.WithFilter("\\"), default));
    }

    [Fact]
    public async Task Hidden_ExcludedFromAll_KeptInFavorites()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;
        await repo.SetFavoriteAsync("xx", true, default);
        await repo.SetCategoryHiddenAsync("adult", true, default);

        Assert.DoesNotContain("xx", (await repo.GetPageAsync(ChannelQuery.All, 0, 50, default)).Select(c => c.Key));
        var fav = Assert.Single(await repo.GetPageAsync(new(ChannelListKind.Favorites), 0, 50, default));
        Assert.True(fav.IsFavorite);
        Assert.True(await repo.IsFavoriteAsync("xx", default));
        Assert.False(await repo.IsFavoriteAsync("bbc", default));
    }

    [Fact]
    public async Task Recent_NewestFirst_LimitedTo50()
    {
        var (dir, db, repo) = await Seed();
        using var _d = dir;
        var many = Enumerable.Range(0, 60).Select(i => Ch("r" + i, "news", 10 + i)).ToList();
        await Import(db, [new("news", "News", 0)], many);
        for (var i = 0; i < 60; i++)
        {
            await repo.RecordHistoryAsync("r" + i, DateTimeOffset.UnixEpoch.AddSeconds(i), default);
        }

        var recent = await repo.GetPageAsync(new(ChannelListKind.Recent), 0, 100, default);

        Assert.Equal(50, recent.Count);
        Assert.Equal("r59", recent[0].Key);
        Assert.Equal(50, await repo.CountAsync(new(ChannelListKind.Recent), default));
    }

    [Fact]
    public async Task IndexOf_ByNumber_AndPlayInfo()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Equal(1, await repo.IndexOfAsync(ChannelQuery.ForCategory("sport"), "bt", default));
        Assert.Equal(-1, await repo.IndexOfAsync(ChannelQuery.ForCategory("sport"), "bbc", default));
        var byNumber = await repo.GetChannelByNumberAsync(4, default);
        Assert.Equal("sky", byNumber?.Key);
        var info = await repo.GetChannelAsync("bbc", default);
        Assert.Equal("http://h/bbc", info?.Stream);
    }

    [Fact]
    public async Task SyncState_RoundTrips()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Null(await repo.GetStateAsync("last_success", default));
        await repo.SetStateAsync("last_success", "2026-12-04T10:00:00Z", default);
        Assert.Equal("2026-12-04T10:00:00Z", await repo.GetStateAsync("last_success", default));
    }

    [Fact]
    public async Task TiedSortKeys_PageAndIndexOfAgree()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        await Import(db, [new("a", "A", 0)], Enumerable.Range(0, 30).Select(i => Ch("k" + i, "a", 0)));
        var repo = new CatalogRepository(db);

        var all = new List<string>();
        for (var offset = 0; offset < 30; offset += 7)
        {
            all.AddRange((await repo.GetPageAsync(ChannelQuery.All, offset, 7, default)).Select(c => c.Key));
        }

        Assert.Equal(30, all.Distinct().Count());
        for (var i = 0; i < all.Count; i++)
        {
            Assert.Equal(i, await repo.IndexOfAsync(ChannelQuery.All, all[i], default));
        }
    }

    [Fact]
    public async Task GetPage_ClampsNegativeOffsetAndLimit()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Equal(2, (await repo.GetPageAsync(ChannelQuery.All, -5, 2, default)).Count);
        Assert.Empty(await repo.GetPageAsync(ChannelQuery.All, 0, -3, default));
    }

    [Fact]
    public async Task FilmModePref_SavesLoadsAndDeletes_IndependentOfTheAspectPref()
    {
        var (dir, db, repo) = await Seed();
        using var _d = dir;
        Assert.False(await repo.GetFilmModeAsync("bbc", default));

        await repo.SetFilmModeAsync("bbc", true, default);
        await repo.SetFilmModeAsync("cnn", true, default);
        Assert.True(await repo.GetFilmModeAsync("bbc", default));
        Assert.Null(await repo.GetAspectAsync("bbc", default)); // a film-only row has no aspect

        await repo.SetAspectAsync("bbc", "4:3", default);
        Assert.True(await repo.GetFilmModeAsync("bbc", default));
        await repo.SetAspectAsync("bbc", null, default); // Auto: the row stays, it still holds film mode
        Assert.Null(await repo.GetAspectAsync("bbc", default));
        Assert.True(await repo.GetFilmModeAsync("bbc", default));

        await repo.SetFilmModeAsync("bbc", false, default); // nothing left to remember: no row
        Assert.False(await repo.GetFilmModeAsync("bbc", default));
        Assert.True(await repo.GetFilmModeAsync("cnn", default));
        Assert.Equal(1, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM channel_prefs")));

        await repo.SetAspectAsync("cnn", "16:9", default);
        await repo.SetFilmModeAsync("cnn", false, default); // the aspect pref keeps the row
        Assert.Equal("16:9", await repo.GetAspectAsync("cnn", default));
        Assert.False(await repo.GetFilmModeAsync("cnn", default));
    }

    [Fact]
    public async Task AspectPref_SavesLoadsOverwritesAndDeletes()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;
        Assert.Null(await repo.GetAspectAsync("bbc", default));

        await repo.SetAspectAsync("bbc", "original", default);
        await repo.SetAspectAsync("cnn", "4:3", default);
        Assert.Equal("original", await repo.GetAspectAsync("bbc", default));

        await repo.SetAspectAsync("bbc", "21:9", default); // overwrite, no duplicate row
        Assert.Equal("21:9", await repo.GetAspectAsync("bbc", default));
        Assert.Equal("4:3", await repo.GetAspectAsync("cnn", default));

        await repo.SetAspectAsync("bbc", null, default); // Auto deletes the row
        Assert.Null(await repo.GetAspectAsync("bbc", default));
        var rows = await repo.Database.ReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM channel_prefs";
            return Convert.ToInt64(cmd.ExecuteScalar());
        });
        Assert.Equal(1, rows);
    }
}
