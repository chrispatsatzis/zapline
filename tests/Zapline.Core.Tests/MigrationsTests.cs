using Microsoft.Data.Sqlite;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class MigrationsTests
{
    [Fact]
    public async Task NewDatabase_HasTheLatestSchemaVersion()
    {
        using var dir = new TempDir();
        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        var (version, names) = await db.ReadAsync(conn =>
        {
            var v = Scalar<long>(conn, "PRAGMA user_version");
            var list = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table','index') AND name NOT LIKE 'sqlite_%'";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(r.GetString(0));
            }

            return (v, list);
        });

        Assert.Equal(6, version);
        foreach (var expected in new[]
                 {
                     "categories", "channels", "favorites", "history", "hidden_categories", "sync_state", "channel_prefs",
                     "ix_channels_category", "ix_channels_number", "ix_channels_sort",
                 })
        {
            Assert.Contains(expected, names);
        }
    }

    [Fact]
    public async Task Reopen_IsIdempotentAndKeepsData()
    {
        using var dir = new TempDir();
        using var first = new ProfileDatabase(dir.File("p.db"));
        await first.InitializeAsync();
        await first.WriteAsync(conn => Exec(conn, "INSERT INTO favorites(kind,key,added_at) VALUES('live','k',1)"));
        first.Dispose();

        using var second = new ProfileDatabase(dir.File("p.db"));
        await second.InitializeAsync();
        var count = await second.ReadAsync(conn => Scalar<long>(conn, "SELECT COUNT(*) FROM favorites"));

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Pragmas_WalAndBusyTimeout()
    {
        using var dir = new TempDir();
        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        var (mode, timeout) = await db.ReadAsync(conn =>
            (Scalar<string>(conn, "PRAGMA journal_mode"), Scalar<long>(conn, "PRAGMA busy_timeout")));

        Assert.Equal("wal", mode);
        Assert.Equal(5000, timeout);
    }

    [Fact]
    public async Task Version1Database_GainsTheCategoryLoadedColumn_AsLoaded()
    {
        using var dir = new TempDir();
        using (var conn = new SqliteConnection($"Data Source={dir.File("p.db")}"))
        {
            conn.Open();
            Exec(conn, Migrations.ChannelsTableV3Sql("channels") + """
                ;
                CREATE TABLE categories(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, key TEXT NOT NULL, name TEXT NOT NULL,
                  sort INTEGER NOT NULL, UNIQUE(kind, key));
                CREATE TABLE sync_state(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO categories(kind, key, name, sort) VALUES('live', 'a', 'A', 0);
                PRAGMA user_version = 1;
                """);
        }

        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        var (version, loaded) = await db.ReadAsync(conn =>
            (Scalar<long>(conn, "PRAGMA user_version"), Scalar<long>(conn, "SELECT loaded FROM categories WHERE key='a'")));
        Assert.Equal(6, version);
        Assert.Equal(1, loaded); // an existing catalog is complete
    }

    [Fact]
    public async Task Version2Database_GainsChannelPrefs_AndKeepsItsData()
    {
        using var dir = new TempDir();
        using (var conn = new SqliteConnection($"Data Source={dir.File("p.db")}"))
        {
            conn.Open();
            Exec(conn, Migrations.ChannelsTableV3Sql("channels") + """
                ;
                CREATE TABLE favorites(kind TEXT NOT NULL, key TEXT NOT NULL, added_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE sync_state(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE categories(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, key TEXT NOT NULL, name TEXT NOT NULL,
                  sort INTEGER NOT NULL, loaded INTEGER NOT NULL DEFAULT 1, UNIQUE(kind, key));
                INSERT INTO favorites(kind, key, added_at) VALUES('live', 'k', 1);
                PRAGMA user_version = 2;
                """);
        }

        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        var (version, favorites, prefs) = await db.ReadAsync(conn => (
            Scalar<long>(conn, "PRAGMA user_version"),
            Scalar<long>(conn, "SELECT COUNT(*) FROM favorites"),
            Scalar<long>(conn, "SELECT COUNT(*) FROM channel_prefs")));
        Assert.Equal((6, 1, 0), (version, favorites, prefs));
    }

    [Fact]
    public async Task Version3Database_KeepsItsAspectPrefs_AndGainsFilmMode()
    {
        using var dir = new TempDir();
        using (var conn = new SqliteConnection($"Data Source={dir.File("p.db")}"))
        {
            conn.Open();
            Exec(conn, Migrations.ChannelsTableV3Sql("channels") + """
                ;
                CREATE TABLE categories(id INTEGER PRIMARY KEY, kind TEXT NOT NULL, key TEXT NOT NULL, name TEXT NOT NULL,
                  sort INTEGER NOT NULL, loaded INTEGER NOT NULL DEFAULT 1, UNIQUE(kind, key));
                CREATE TABLE favorites(kind TEXT NOT NULL, key TEXT NOT NULL, added_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE history(kind TEXT NOT NULL, key TEXT NOT NULL, watched_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE hidden_categories(kind TEXT NOT NULL, key TEXT NOT NULL, PRIMARY KEY(kind, key));
                CREATE TABLE sync_state(name TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE channel_prefs(kind TEXT NOT NULL, key TEXT NOT NULL, aspect TEXT NOT NULL, PRIMARY KEY(kind, key));
                INSERT INTO channel_prefs VALUES('live', 'k', '4:3');
                PRAGMA user_version = 3;
                """);
        }

        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        var repo = new Zapline.Core.Storage.CatalogRepository(db);
        Assert.Equal("4:3", await repo.GetAspectAsync("k", default));
        Assert.False(await repo.GetFilmModeAsync("k", default));
        await repo.SetFilmModeAsync("k", true, default);
        Assert.True(await repo.GetFilmModeAsync("k", default));
        Assert.Equal("4:3", await repo.GetAspectAsync("k", default));
    }

    [Fact]
    public async Task NewerSchema_Throws()
    {
        using var dir = new TempDir();
        using (var conn = new SqliteConnection($"Data Source={dir.File("p.db")}"))
        {
            conn.Open();
            Exec(conn, "PRAGMA user_version = 99");
        }

        using var db = new ProfileDatabase(dir.File("p.db"));
        await Assert.ThrowsAsync<SchemaTooNewException>(db.InitializeAsync);
    }

    [Fact]
    public async Task Writes_AreSerialized()
    {
        using var dir = new TempDir();
        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();
        var active = 0;
        var maxActive = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => db.WriteAsync(_ =>
        {
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            Thread.Sleep(20);
            Interlocked.Decrement(ref active);
        })));

        Assert.Equal(1, maxActive);
    }

    [Fact]
    public async Task InitializeTwice_DoesNotLeakOrReplaceTheWriter()
    {
        using var dir = new TempDir();
        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();
        var first = await db.WriteAsync(conn => conn);

        await db.InitializeAsync();

        Assert.Same(first, await db.WriteAsync(conn => conn));
    }

    [Fact]
    public async Task WriteAfterDispose_Throws()
    {
        using var dir = new TempDir();
        var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();
        db.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.WriteAsync(_ => { }));
        await Assert.ThrowsAsync<ObjectDisposedException>(db.InitializeAsync);
    }

    [Fact]
    public async Task ThrowingCallback_RollsBackItsOpenTransaction()
    {
        using var dir = new TempDir();
        using var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.WriteAsync(conn =>
        {
            Exec(conn, "BEGIN");
            Exec(conn, "INSERT INTO favorites(kind,key,added_at) VALUES('live','lost',1)");
            throw new InvalidOperationException("boom");
        }));

        await db.WriteAsync(conn =>
        {
            Exec(conn, "BEGIN"); // would fail with "cannot start a transaction within a transaction"
            Exec(conn, "INSERT INTO favorites(kind,key,added_at) VALUES('live','kept',1)");
            Exec(conn, "COMMIT");
        });

        var keys = await db.ReadAsync(conn => Scalar<string>(conn, "SELECT group_concat(key) FROM favorites"));
        Assert.Equal("kept", keys);
    }

    [Theory]
    [InlineData("Ελληνικά ÉCOLE Ñu", "ελληνικα ecole nu")]
    [InlineData("  BBC  One HD ", "bbc  one hd")]
    [InlineData("ΟΔΟΣ ΟΔος", "οδοσ οδοσ")]
    public void TextFold_FoldsCaseAndDiacritics(string input, string expected) =>
        Assert.Equal(expected, TextFold.Fold(input));

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value
               && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    internal static T Scalar<T>(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (T)Convert.ChangeType(cmd.ExecuteScalar()!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
