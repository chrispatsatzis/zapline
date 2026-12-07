using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Search;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class SchemaV6Tests
{
    private static readonly string[] MovieIndexesA =
        ["ix_movies_added_a", "ix_movies_category_a", "ix_movies_name_a", "ix_movies_sort_a", "ix_movies_year_a"];

    [Fact]
    public async Task NewDatabase_IsVersion6_WithUserDataCachesAndGenerationIndexes()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);

        Assert.Equal(6, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA user_version")));
        var tables = await db.ReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read())
            {
                list.Add(r.GetString(0));
            }

            return list;
        });
        foreach (var t in new[] { "resume", "watched", "movie_details", "series_details", "episodes", "epg_overrides" })
        {
            Assert.Contains(t, tables);
        }

        Assert.Equal(MovieIndexesA, await LibraryFixture.IndexNamesAsync(db, "movies"));
        Assert.Equal(["ix_series_category_a", "ix_series_modified_a", "ix_series_name_a", "ix_series_sort_a", "ix_series_year_a"],
            await LibraryFixture.IndexNamesAsync(db, "series"));
    }

    [Fact]
    public async Task Version5Database_UpgradesAndKeepsEveryRow()
    {
        using var dir = new TempDir();
        var path = dir.File("p.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            Migrations.Apply(conn, target: 5);
            MigrationsTests.Exec(conn, """
                INSERT INTO categories(kind, key, name, sort, loaded) VALUES('live', 'c1', 'News', 0, 1), ('movie', 'm1', 'Films', 0, 1);
                INSERT INTO channels(key, category_key, number, name, search_name, stream_url_or_id, sort, is_separator)
                  VALUES('k1', 'c1', 1, 'One', 'one', 'u1', 0, 0), ('k2', 'c1', 2, 'Two', 'two', 'u2', 1, 0);
                INSERT INTO favorites VALUES('live', 'k1', 1), ('movie', 'x1', 2);
                INSERT INTO history VALUES('live', 'k2', 3);
                INSERT INTO channel_prefs(kind, key, aspect, film) VALUES('live', 'k1', '4:3', 1);
                INSERT INTO hidden_categories VALUES('live', 'c9');
                INSERT INTO sync_state VALUES('last_sync_success', '123');
                INSERT INTO movies(key, category_key, name, search_name, stream_url_or_id, sort) VALUES('x1', 'm1', 'Film', 'film', 'x1', 0);
                INSERT INTO series(key, category_key, name, search_name, sort) VALUES('s1', 'm1', 'Show', 'show', 0);
                INSERT INTO epg_channels VALUES('g1', 'One', 'one', 3);
                INSERT INTO epg_channel_names VALUES('one', 'g1');
                INSERT INTO programmes VALUES('g1', 100, 200, 'News', NULL);
                INSERT INTO channel_epg_map VALUES('k1', 'g1');
                """);
        }

        SqliteConnection.ClearAllPools();
        using var db = new ProfileDatabase(path);
        await db.InitializeAsync();

        var counts = await db.ReadAsync(conn => new[]
        {
            "categories", "channels", "favorites", "history", "channel_prefs", "hidden_categories", "movies", "series",
            "epg_channels", "epg_channel_names", "programmes", "channel_epg_map",
        }.ToDictionary(t => t, t => MigrationsTests.Scalar<long>(conn, $"SELECT COUNT(*) FROM {t}")));

        Assert.Equal(6, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA user_version")));
        Assert.Equal(new Dictionary<string, long>
        {
            ["categories"] = 2, ["channels"] = 2, ["favorites"] = 2, ["history"] = 1, ["channel_prefs"] = 1, ["hidden_categories"] = 1,
            ["movies"] = 1, ["series"] = 1, ["epg_channels"] = 1, ["epg_channel_names"] = 1, ["programmes"] = 1,
            ["channel_epg_map"] = 1,
        }, counts);

        // sync_state is not counted: InitializeAsync's TextFold/SeparatorFlags stamps (and Task 3's search_gen_live) add rows.
        Assert.Equal("123", await db.ReadAsync(conn =>
            MigrationsTests.Scalar<string>(conn, "SELECT value FROM sync_state WHERE name = 'last_sync_success'")));
        Assert.Equal(MovieIndexesA, await LibraryFixture.IndexNamesAsync(db, "movies"));
    }

    [Fact]
    public void Step5_StillCreatesTheV5IndexNames()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        Migrations.Apply(conn, target: 5);
        Assert.Equal(1L, MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_movies_category'"));
        Assert.Equal(1L, MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_series_category'"));
    }

    [Fact]
    public async Task LibraryCommits_AlternateIndexGenerations_AndStampTheSearchGeneration()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);

        await LibraryFixture.WriteMoviesAsync(db, [LibraryFixture.Movie("a", "c", 0)], ("c", "C"));
        var first = await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Movie));
        Assert.Equal(MovieIndexesA.Select(n => n[..^1] + "b").Order(StringComparer.Ordinal), await LibraryFixture.IndexNamesAsync(db, "movies"));

        await LibraryFixture.WriteMoviesAsync(db, [LibraryFixture.Movie("a", "c", 0)], ("c", "C"));
        var second = await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Movie));
        Assert.Equal(MovieIndexesA, await LibraryFixture.IndexNamesAsync(db, "movies"));

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Null(await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Series)));
    }

    [Fact]
    public async Task CatalogCommit_StampsTheLiveSearchGeneration()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)], [CatalogWriterTests.Ch("k1", "c", 0)]);
        var first = await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Live));
        await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)], [CatalogWriterTests.Ch("k1", "c", 0)]);
        var second = await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Live));

        Assert.NotNull(first);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task CatalogCheckpoint_StampsTheLiveSearchGeneration()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)], [CatalogWriterTests.Ch("k1", "c", 0)]);
        var first = await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Live));
        var w = new CatalogWriter(db);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new CategoryRecord("c", "C", 0), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("k2", "c", 0), default);

        Assert.True(await w.CheckpointAsync(default));
        var second = await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Live));
        await w.AbortAsync();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task SeparatorRecheck_ThatChangesRows_StampsTheLiveSearchGeneration()
    {
        using var dir = new TempDir();
        string? first;
        using (var db = await CatalogWriterTests.NewDb(dir))
        {
            await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)], [CatalogWriterTests.Ch("k1", "c", 0, "##### BBC #####")]);
            await db.WriteAsync(conn => MigrationsTests.Exec(conn,
                "UPDATE channels SET is_separator = 0; DELETE FROM sync_state WHERE name = 'separator_version';"));
            first = await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Live));
        }

        using var reopened = await CatalogWriterTests.NewDb(dir);
        Assert.NotEqual(first, await LibraryFixture.StateAsync(reopened, SearchKeys.Generation(ItemKind.Live)));
        Assert.Equal(1, await reopened.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT is_separator FROM channels WHERE key = 'k1'")));
    }

    [Fact]
    public async Task LibraryCommits_PruneDetailCachesOfVanishedTitles_ButNeverUserProgress()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await LibraryFixture.WriteMoviesAsync(db, [LibraryFixture.Movie("keep", "c", 0), LibraryFixture.Movie("gone", "c", 1)], ("c", "C"));
        await LibraryFixture.WriteSeriesAsync(db, [LibraryFixture.Series("s-keep", "c", 0), LibraryFixture.Series("s-gone", "c", 1)], ("c", "C"));
        await db.WriteAsync(conn => MigrationsTests.Exec(conn, """
            INSERT INTO movie_details(key, fetched_at) VALUES('keep', 1), ('gone', 1);
            INSERT INTO series_details(series_key, fetched_at) VALUES('s-keep', 1), ('s-gone', 1);
            INSERT INTO episodes(key, series_key, season, episode, title, sort) VALUES('e1', 's-keep', 1, 1, 'A', 0), ('e2', 's-gone', 1, 1, 'B', 0);
            INSERT INTO resume(kind, key, parent_key, position_s, duration_s, updated_at) VALUES('movie', 'gone', NULL, 100, 1000, 1), ('episode', 'e2', 's-gone', 50, 600, 1);
            INSERT INTO watched(kind, key, parent_key, watched_at) VALUES('movie', 'gone', NULL, 1);
            """));

        await LibraryFixture.WriteMoviesAsync(db, [LibraryFixture.Movie("keep", "c", 0)], ("c", "C"));
        await LibraryFixture.WriteSeriesAsync(db, [LibraryFixture.Series("s-keep", "c", 0)], ("c", "C"));

        Assert.Equal(1, await LibraryFixture.CountAsync(db, "movie_details"));
        Assert.Equal(1, await LibraryFixture.CountAsync(db, "series_details"));
        Assert.Equal(1, await LibraryFixture.CountAsync(db, "episodes"));
        Assert.Equal(2, await LibraryFixture.CountAsync(db, "resume"));
        Assert.Equal(1, await LibraryFixture.CountAsync(db, "watched"));
    }
}
