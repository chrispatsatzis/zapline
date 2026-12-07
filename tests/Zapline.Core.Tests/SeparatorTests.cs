using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;
using static Zapline.Core.Tests.CatalogWriterTests;

namespace Zapline.Core.Tests;

/// <summary>Provider "## HEADING ##" rows are flagged at import and hidden from every list, count and zap, but still take their number.</summary>
public sealed class SeparatorTests
{
    private static async Task<(TempDir Dir, ProfileDatabase Db, CatalogRepository Repo)> Seed()
    {
        var dir = new TempDir();
        var db = await NewDb(dir);
        await Import(db,
            [new("news", "News", 0), new("sport", "Sport", 1)],
            [
                Ch("sep1", "news", 0, "## NEWS ᴴᴰ ##"), Ch("bbc", "news", 1, "BBC News"), Ch("cnn", "news", 2, "CNN"),
                Ch("sep2", "sport", 3, "===== SPORTS ====="), Ch("sky", "sport", 4, "Sky Sports"), Ch("hits", "sport", 5, "#1 Hits"),
            ]);
        return (dir, db, new CatalogRepository(db));
    }

    [Fact]
    public async Task Import_FlagsSeparators_AndKeepsTheirNumbers()
    {
        var (dir, db, _) = await Seed();
        using var _d = dir;

        var rows = await db.ReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, number, is_separator FROM channels ORDER BY sort";
            using var r = cmd.ExecuteReader();
            var list = new List<(string, int, int)>();
            while (r.Read())
            {
                list.Add((r.GetString(0), r.GetInt32(1), r.GetInt32(2)));
            }

            return list;
        });

        Assert.Equal([("sep1", 1, 1), ("bbc", 2, 0), ("cnn", 3, 0), ("sep2", 4, 1), ("sky", 5, 0), ("hits", 6, 0)], rows);
    }

    [Fact]
    public async Task Lists_Counts_AndCategories_ExcludeSeparators_NumbersUnchanged()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        var all = await repo.GetPageAsync(ChannelQuery.All, 0, 50, default);
        Assert.Equal([("bbc", 2), ("cnn", 3), ("sky", 5), ("hits", 6)], all.Select(c => (c.Key, c.Number)));
        Assert.Equal(4, await repo.CountAsync(ChannelQuery.All, default));
        Assert.Equal(["sky", "hits"], (await repo.GetPageAsync(ChannelQuery.ForCategory("sport"), 0, 50, default)).Select(c => c.Key));
        Assert.Equal(2, await repo.CountAsync(ChannelQuery.ForCategory("sport"), default));
        Assert.Equal([("news", 2), ("sport", 2)], (await repo.GetCategoriesAsync(default)).Select(c => (c.Key, c.ChannelCount)));
        Assert.Equal(-1, await repo.IndexOfAsync(ChannelQuery.All, "sep1", default));
        Assert.Equal(2, await repo.IndexOfAsync(ChannelQuery.All, "sky", default));
    }

    [Fact]
    public async Task Search_NeverFindsSeparators()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Equal(0, await repo.CountAsync(ChannelQuery.All.WithFilter("sports ="), default));
        Assert.Equal(["sky"], (await repo.GetPageAsync(ChannelQuery.All.WithFilter("sports"), 0, 10, default)).Select(c => c.Key));
        Assert.Empty(await repo.GetPageAsync(ChannelQuery.All.WithFilter("news ᴴᴰ"), 0, 10, default));
    }

    [Fact]
    public async Task FavoritesAndRecent_IgnoreSeparatorsSilently()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;
        await repo.SetFavoriteAsync("sep1", true, default);
        await repo.SetFavoriteAsync("bbc", true, default);
        await repo.RecordHistoryAsync("sep2", DateTimeOffset.UnixEpoch.AddSeconds(5), default);
        await repo.RecordHistoryAsync("cnn", DateTimeOffset.UnixEpoch.AddSeconds(1), default);

        Assert.Equal(["bbc"], (await repo.GetPageAsync(new(ChannelListKind.Favorites), 0, 50, default)).Select(c => c.Key));
        Assert.Equal(1, await repo.CountAsync(new(ChannelListKind.Favorites), default));
        Assert.Equal(["cnn"], (await repo.GetPageAsync(new(ChannelListKind.Recent), 0, 50, default)).Select(c => c.Key));
        Assert.Equal(1, await repo.CountAsync(new(ChannelListKind.Recent), default));
    }

    [Fact]
    public async Task NumberEntry_AndPlayLookup_SkipSeparators()
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Null(await repo.GetChannelByNumberAsync(1, default));
        Assert.Equal("bbc", (await repo.GetChannelByNumberAsync(2, default))!.Key);
        Assert.Null(await repo.GetChannelAsync("sep1", default));
        Assert.NotNull(await repo.GetChannelAsync("bbc", default));
    }

    [Fact]
    public async Task SyncResultCounts_ExcludeSeparators()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var w = new CatalogWriter(db);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "A", 0), default);
        await w.AddChannelAsync(Ch("s", "a", 0, "## A ##"), default);
        await w.AddChannelAsync(Ch("x", "a", 1), default);

        var outcome = await w.CommitAsync(default);

        Assert.Equal(1, outcome.Channels);
        Assert.Equal(1, await w.CountLiveChannelsAsync(default));
    }

    [Fact]
    public async Task KeptRowsKeepTheirFlag()
    {
        using var dir = new TempDir();
        var db = await NewDb(dir);
        var repo = new CatalogRepository(db);
        await Import(db, [new("a", "A", 0), new("b", "B", 1)], [Ch("a1", "a", 0, "## A ##"), Ch("a2", "a", 1), Ch("b1", "b", 2)]);
        var w = new CatalogWriter(db, 100);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "A", 0, Loaded: false), default);
        await w.AddCategoryAsync(new("b", "B", 1, Loaded: false), default);
        await w.AddChannelAsync(Ch("b1", "b", 2), default);

        await w.CommitAsync(new CatalogWriter.CommitOptions(["a"]), default); // a failed: its old rows are carried over

        Assert.Equal(["a2"], (await repo.GetPageAsync(ChannelQuery.ForCategory("a"), 0, 50, default)).Select(c => c.Key));
        Assert.Equal(1, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT is_separator FROM channels WHERE key='a1'")));
    }

    [Fact]
    public async Task Version3Catalog_IsBackfilledOnce_WhenOpened()
    {
        using var dir = new TempDir();
        using (var conn = new SqliteConnection($"Data Source={dir.File("p.db")}"))
        {
            conn.Open();
            MigrationsTests.Exec(conn, Migrations.ChannelsTableV3Sql("channels") + """
                ;
                CREATE TABLE categories(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, key TEXT NOT NULL, name TEXT NOT NULL,
                  sort INTEGER NOT NULL, loaded INTEGER NOT NULL DEFAULT 1, UNIQUE(kind, key));
                CREATE TABLE favorites(kind TEXT NOT NULL, key TEXT NOT NULL, added_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE history(kind TEXT NOT NULL, key TEXT NOT NULL, watched_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE hidden_categories(kind TEXT NOT NULL, key TEXT NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE sync_state(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE channel_prefs(kind TEXT NOT NULL, key TEXT NOT NULL, aspect TEXT NOT NULL, PRIMARY KEY(kind, key));
                INSERT INTO categories(kind, key, name, sort) VALUES('live', 'a', 'A', 0);
                INSERT INTO channels(key, category_key, number, name, search_name, stream_url_or_id, sort)
                  VALUES('s', 'a', 1, '#### 4K ####', '#### 4k ####', '1', 0),
                        ('c', 'a', 2, 'CNN', 'cnn', '2', 1),
                        ('h', 'a', 3, '#1 Hits', '#1 hits', '3', 2);
                INSERT INTO favorites VALUES('live', 's', 1);
                PRAGMA user_version = 3;
                """);
        }

        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        var repo = new CatalogRepository(db);
        Assert.Equal(["c", "h"], (await repo.GetPageAsync(ChannelQuery.All, 0, 50, default)).Select(c => c.Key));
        Assert.Equal(0, await repo.CountAsync(new(ChannelListKind.Favorites), default));
        Assert.Equal(6, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA user_version")));
        Assert.Equal(SeparatorFlags.Version, await repo.GetStateAsync("separator_version", default));
    }

    [Fact]
    public async Task Backfill_DoesNotRunAgain_OnceRecorded()
    {
        using var dir = new TempDir();
        var path = dir.File("p.db");
        using (var db = new ProfileDatabase(path))
        {
            await db.InitializeAsync();
            await Import(db, [new("a", "A", 0)], [Ch("a1", "a", 0)]);
            await db.WriteAsync(conn => MigrationsTests.Exec(conn, "UPDATE channels SET is_separator = 1")); // a marker only a rerun would undo
        }

        using var again = new ProfileDatabase(path);
        await again.InitializeAsync();

        Assert.Equal(1, await again.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT is_separator FROM channels")));
    }
}
