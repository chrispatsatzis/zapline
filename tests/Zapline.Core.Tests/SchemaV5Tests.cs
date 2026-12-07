using System.Globalization;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class SchemaV5Tests
{
    [Fact]
    public async Task NewDatabase_HasTheGuideAndLibraryTables()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);

        var names = await db.ReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table','index')";
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read())
            {
                list.Add(r.GetString(0));
            }

            return list;
        });

        Assert.Equal(6, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA user_version")));
        foreach (var expected in new[]
                 {
                     "movies", "series", "epg_channels", "epg_channel_names", "programmes", "channel_epg_map",
                     "ix_movies_category_a", "ix_series_category_a",
                 })
        {
            Assert.Contains(expected, names);
        }
    }

    [Fact]
    public async Task Version4Database_UpgradesAndKeepsItsRows()
    {
        using var dir = new TempDir();
        using (var conn = new SqliteConnection($"Data Source={dir.File("p.db")}"))
        {
            conn.Open();
            MigrationsTests.Exec(conn, Migrations.ChannelsTableSql("channels") + """
                ;
                CREATE TABLE categories(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, key TEXT NOT NULL, name TEXT NOT NULL,
                  sort INTEGER NOT NULL, loaded INTEGER NOT NULL DEFAULT 1, UNIQUE(kind, key));
                CREATE TABLE favorites(kind TEXT NOT NULL, key TEXT NOT NULL, added_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE history(kind TEXT NOT NULL, key TEXT NOT NULL, watched_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE hidden_categories(kind TEXT NOT NULL, key TEXT NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE sync_state(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE channel_prefs(kind TEXT NOT NULL, key TEXT NOT NULL, aspect TEXT NOT NULL, film INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(kind, key));
                INSERT INTO favorites VALUES('live', 'k', 1);
                INSERT INTO channel_prefs VALUES('live', 'k', '4:3', 1);
                INSERT INTO categories(kind, key, name, sort) VALUES('live', 'a', 'A', 0);
                INSERT INTO channels(key, category_key, number, name, search_name, logo, stream_url_or_id, epg_id, ua, referrer, sort, is_separator)
                  VALUES('k', 'a', 7, 'Rai 1', 'rai 1', NULL, 'http://h/k', 'rai1.it', NULL, NULL, 0, 0),
                        ('sep', 'a', 8, '##### UK #####', '##### uk #####', NULL, 'http://h/sep', NULL, NULL, NULL, 1, 1);
                PRAGMA user_version = 4;
                """);
        }

        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        var (channels, epgId, separators) = await db.ReadAsync(conn => (
            MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM channels"),
            MigrationsTests.Scalar<string>(conn, "SELECT epg_id FROM channels WHERE key = 'k'"),
            MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM channels WHERE is_separator = 1")));
        Assert.Equal((2L, "rai1.it", 1L), (channels, epgId, separators));
        var (version, favorites, prefs, categories) = await db.ReadAsync(conn => (
            MigrationsTests.Scalar<long>(conn, "PRAGMA user_version"),
            MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM favorites"),
            MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM channel_prefs"),
            MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM categories")));
        Assert.Equal((6L, 1L, 1L, 1L), (version, favorites, prefs, categories));
    }

    [Fact]
    public async Task LiveCommitAndCheckpoint_KeepMovieAndSeriesCategories()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await db.WriteAsync(conn => MigrationsTests.Exec(conn, """
            INSERT INTO categories(kind, key, name, sort, loaded) VALUES('movie', 'm1', 'Action', 0, 1);
            INSERT INTO categories(kind, key, name, sort, loaded) VALUES('series', 's1', 'Drama', 0, 1);
            """));

        await CatalogWriterTests.Import(db, [new("a", "A", 0)], [CatalogWriterTests.Ch("x", "a", 0)]);
        var w = new CatalogWriter(db, 1);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("b", "B", 0), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("y", "b", 0), default);
        Assert.True(await w.CheckpointAsync(default));
        var outcome = await w.CommitAsync(new CatalogWriter.CommitOptions(null, false), default);

        var kinds = await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn,
            "SELECT group_concat(kind || ':' || key, ',') FROM (SELECT kind, key FROM categories ORDER BY kind, key)"));
        Assert.Equal("live:b,movie:m1,series:s1", kinds);
        Assert.Equal(1, outcome.Categories);
    }

    [Fact]
    public async Task CheckpointKeepingUnlistedCategories_AlsoKeepsMovieAndSeriesCategories()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await db.WriteAsync(conn => MigrationsTests.Exec(conn, """
            INSERT INTO categories(kind, key, name, sort, loaded) VALUES('movie', 'm1', 'Action', 0, 1);
            INSERT INTO categories(kind, key, name, sort, loaded) VALUES('series', 's1', 'Drama', 0, 1);
            """));
        await CatalogWriterTests.Import(db, [new("a", "A", 0), new("c", "C", 1)], [CatalogWriterTests.Ch("x", "a", 0), CatalogWriterTests.Ch("z", "c", 0)]);

        var w = new CatalogWriter(db, 1);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("b", "B", 0), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("y", "b", 0), default);
        Assert.True(await w.CheckpointAsync(default, keepUnlisted: true));

        var kinds = await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn,
            "SELECT group_concat(kind || ':' || key, ',') FROM (SELECT kind, key FROM categories ORDER BY kind, key)"));
        Assert.Equal("live:a,live:b,live:c,movie:m1,series:s1", kinds); // the unlisted live categories and the other kinds both survive
    }

    [Fact]
    public void Progress_NamesWhatItCounts_AndTheTotalSize()
    {
        var inv = CultureInfo.InvariantCulture;
        var p = new SyncProgress(SyncPhase.Downloading, 412_000, 12 * 1_048_576, 80 * 1_048_576, "Getting the TV guide", Noun: "programmes");

        Assert.Equal("Getting the TV guide · 12.0 MB of 80.0 MB · 412,000 programmes", SyncProgressText.Format(p, inv));
    }
}
