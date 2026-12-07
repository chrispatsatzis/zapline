using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Search;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>
/// Review I2, I4 and I5: concurrent builders of one kind, swaps during a build, and an indexer stopped before its profile is
/// deleted. Uses <see cref="SearchIndex.AfterBatchForTests"/> (static), so the class stays in one collection and every hook
/// ignores databases other than its own.
/// </summary>
public sealed class SearchIndexRaceTests
{
    private const int Channels = 12_000; // three build batches: 5,000 + 5,000 + 2,000

    private static IEnumerable<ChannelRecord> Named(string word, int count) =>
        Enumerable.Range(0, count).Select(i => CatalogWriterTests.Ch("k" + i, "c", i, $"{word} {i}"));

    private static async Task<ProfileDatabase> NewAsync(TempDir dir, string word = "Alpha", int count = Channels)
    {
        var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)], Named(word, count));
        Assert.True(await SearchIndex.EnsureAsync(db, ItemKind.Movie, default)); // empty, but current: UsedIndex then speaks for live
        Assert.True(await SearchIndex.EnsureAsync(db, ItemKind.Series, default));
        return db;
    }

    private static Task StampAsync(ProfileDatabase db) => db.WriteAsync(conn => MigrationsTests.Exec(conn,
        $"INSERT INTO sync_state(name, value) VALUES('{SearchKeys.Generation(ItemKind.Live)}', hex(randomblob(16))) "
        + "ON CONFLICT(name) DO UPDATE SET value = excluded.value"));

    private static Task<(bool Current, long Rows, long Stages)> IndexStateAsync(ProfileDatabase db) => db.ReadAsync(conn =>
    {
        using var tx = conn.BeginTransaction(deferred: true);
        var current = SearchIndex.IsCurrent(conn, tx, ItemKind.Live);
        var rows = current ? Scalar(conn, tx, "SELECT COUNT(*) FROM search_live") : -1;
        var stages = Scalar(conn, tx, @"SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'search\_live\_stage%' ESCAPE '\'");
        tx.Commit();
        return (current, rows, stages);
    });

    private static long Scalar(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = new SqliteCommand(sql, conn, tx);
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task TwoBuildersOfOneKind_NeverBreakEachOther_NorPublishAPartialIndex()
    {
        using var dir = new TempDir();
        using var db = await NewAsync(dir);
        for (var run = 0; run < 20; run++)
        {
            await StampAsync(db);
            var results = await Task.WhenAll(
                Task.Run(() => SearchIndex.EnsureAsync(db, ItemKind.Live, default)),
                Task.Run(() => SearchIndex.EnsureAsync(db, ItemKind.Live, default)));

            Assert.Equal(1, results.Count(published => published)); // the second waited, then found it current
            var (current, rows, stages) = await IndexStateAsync(db);
            Assert.True(current);
            Assert.Equal(Channels, rows);
            Assert.Equal(0, stages);
        }
    }

    [Fact]
    public async Task ASwapMidBuild_RestartsFromTheNewRows()
    {
        using var dir = new TempDir();
        using var db = await NewAsync(dir);
        var swapped = 0;
        SearchIndex.AfterBatchForTests = async (d, kind) =>
        {
            if (ReferenceEquals(d, db) && kind == ItemKind.Live && Interlocked.Exchange(ref swapped, 1) == 0)
            {
                await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)], Named("Bravo", Channels)); // after batch 1
            }
        };
        try
        {
            Assert.True(await SearchIndex.EnsureAsync(db, ItemKind.Live, default));
        }
        finally
        {
            SearchIndex.AfterBatchForTests = null;
        }

        Assert.Equal(1, swapped);
        Assert.Equal(await LibraryFixture.StateAsync(db, SearchKeys.Generation(ItemKind.Live)),
            await LibraryFixture.StateAsync(db, SearchKeys.Built(ItemKind.Live)));
        var repo = new SearchRepository(db);
        var fresh = await repo.SearchAsync("bravo 11999", 10, default);
        Assert.True(fresh.UsedIndex);
        Assert.Equal("k11999", fresh.Groups.Single().Hits[0].Key);
        var old = await repo.SearchAsync("alpha", 10, default);
        Assert.True(old.UsedIndex);
        Assert.Empty(old.Groups);
        Assert.Equal((true, (long)Channels, 0L), await IndexStateAsync(db));
    }

    [Fact]
    public async Task ASwapBetweenTheLastBatchAndThePublish_NeverPublishesTheStaleStage()
    {
        using var dir = new TempDir();
        using var db = await NewAsync(dir);
        Assert.True(await SearchIndex.EnsureAsync(db, ItemKind.Live, default));
        var built = await LibraryFixture.StateAsync(db, SearchKeys.Built(ItemKind.Live));
        await StampAsync(db);

        var batches = 0;
        SearchIndex.AfterBatchForTests = async (d, kind) =>
        {
            if (ReferenceEquals(d, db) && kind == ItemKind.Live && Interlocked.Increment(ref batches) % 3 == 0)
            {
                await StampAsync(db); // after the last (third) batch of every attempt, before its publish
            }
        };
        bool published;
        try
        {
            published = await SearchIndex.EnsureAsync(db, ItemKind.Live, default);
        }
        finally
        {
            SearchIndex.AfterBatchForTests = null;
        }

        Assert.False(published);
        Assert.Equal(9, batches); // three attempts, each thrown away at its publish
        Assert.Equal(built, await LibraryFixture.StateAsync(db, SearchKeys.Built(ItemKind.Live)));
        var (current, _, stages) = await IndexStateAsync(db);
        Assert.False(current);
        Assert.Equal(0, stages);
        Assert.False((await new SearchRepository(db).SearchAsync("alpha", 10, default)).UsedIndex);
    }

    [Fact]
    public async Task AStoppedIndexer_NeverRecreatesADeletedProfile()
    {
        using var dir = new TempDir();
        var db = await NewAsync(dir, count: 20_000);
        var path = db.Path;
        var indexer = new SearchIndexer(db);
        indexer.Schedule();

        await indexer.StopAsync();
        db.Dispose();
        ProfileDatabase.DeleteFiles(path);
        indexer.Schedule(); // ignored once stopped
        await indexer.WhenIdleAsync();
        indexer.Dispose();

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task AReadAfterDispose_Throws_AndNeverRecreatesTheFile()
    {
        using var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        var path = db.Path;
        db.Dispose();
        ProfileDatabase.DeleteFiles(path);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.ReadAsync(_ => 0));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => new SearchRepository(db).SearchAsync("bbc", 10, default));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task AReaderNeverCreatesTheFile()
    {
        using var dir = new TempDir();
        var path = dir.File("never.db");
        using var db = new ProfileDatabase(path); // not initialized: only the writer creates the file

        await Assert.ThrowsAsync<SqliteException>(() => db.ReadAsync(_ => 0));
        Assert.False(File.Exists(path));
    }
}
