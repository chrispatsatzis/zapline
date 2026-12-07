using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class LibraryWriterTests
{
    internal static MovieRecord Movie(string key, string category, long sort, string? name = null) =>
        new(key, category, name ?? "Movie " + key, null, 2001, 7.5, "mkv", key, null, null, 1700000000, sort);

    private static async Task<ProfileDatabase> Open(TempDir dir)
    {
        var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("live1", "Live One", 0)], [EpgWriterTests.Live("c1", "Channel 1", cat: "live1")]);
        return db;
    }

    private static async Task<LibraryWriter.Outcome> Movies(ProfileDatabase db, IEnumerable<CategoryRecord> cats, IEnumerable<MovieRecord> movies,
        LibraryWriter.CommitOptions? options = null)
    {
        var w = new LibraryWriter(db, ItemKind.Movie, batchSize: 2);
        await w.BeginAsync(default);
        foreach (var c in cats)
        {
            await w.AddCategoryAsync(c with { Kind = ItemKind.Movie }, default);
        }

        foreach (var m in movies)
        {
            await w.AddMovieAsync(m, default);
        }

        return await w.CommitAsync(options ?? new LibraryWriter.CommitOptions(), default);
    }

    private static Task<string> Rows(ProfileDatabase db, string sql) =>
        db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, sql) ?? "");

    [Fact]
    public async Task Swap_ReplacesOnlyItsKind_AndKeepsTheLowestSortCopy()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);

        var outcome = await Movies(db, [new("a", "Action", 0), new("d", "Drama", 1)],
            [Movie("1", "a", 5), Movie("2", "d", 1), Movie("1", "d", 9, "Later copy"), Movie("3", "a", 0)]);

        Assert.Equal((3, 2), (outcome.Items, outcome.Categories));
        Assert.Equal("3,2,1", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM movies ORDER BY sort)"));
        Assert.Equal("Movie 1|a", await Rows(db, "SELECT name || '|' || category_key FROM movies WHERE key = '1'"));
        Assert.Equal("movie 3", await Rows(db, "SELECT search_name FROM movies WHERE key = '3'"));
        Assert.Equal("live:live1,movie:a,movie:d", await Rows(db, "SELECT group_concat(kind || ':' || key, ',') FROM (SELECT * FROM categories ORDER BY kind, sort)"));
        Assert.Equal("1", await Rows(db, "SELECT COUNT(*) FROM channels"));

        await Movies(db, [new("x", "Comedy", 0)], [Movie("9", "x", 0)]);

        Assert.Equal("live:live1,movie:x", await Rows(db, "SELECT group_concat(kind || ':' || key, ',') FROM (SELECT * FROM categories ORDER BY kind, sort)"));
        Assert.Equal("9", await Rows(db, "SELECT group_concat(key) FROM movies"));
    }

    [Fact]
    public async Task FailedAndUnlistedCategories_KeepTheirRows()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await Movies(db, [new("a", "Action", 0), new("d", "Drama", 1), new("k", "Kids", 2)], [Movie("1", "a", 0), Movie("2", "d", 1), Movie("3", "k", 2)]);

        await Movies(db, [new("a", "Action", 0), new("d", "Drama", 1)], [Movie("4", "a", 0)], new LibraryWriter.CommitOptions(FailedCategories: ["d"]));
        Assert.Equal("2,4", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM movies ORDER BY key)"));

        await Movies(db, [new("a", "Action", 0)], [Movie("5", "a", 0)], new LibraryWriter.CommitOptions(KeepUnlisted: true));
        Assert.Equal("2,5", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM movies ORDER BY key)"));
        Assert.Equal("a,d", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM categories WHERE kind = 'movie' ORDER BY key)"));
    }

    [Fact]
    public async Task FailedCategoryWithNoOldCopy_StaysNotLoaded_AndOneWithAnOldCopyKeepsItsFlag()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await Movies(db, [new("a", "Action", 0)], [Movie("1", "a", 0)]);

        await Movies(db, [new("a", "Action", 0), new("d", "Drama", 1)], [Movie("2", "d", 0)], new LibraryWriter.CommitOptions(FailedCategories: ["a", "d"]));

        Assert.Equal("a:1,d:0", await Rows(db, "SELECT group_concat(key || ':' || loaded, ',') FROM (SELECT key, loaded FROM categories WHERE kind = 'movie' ORDER BY key)"));
        Assert.Equal("1,2", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM movies ORDER BY key)")); // a's old row, d's partial row
    }

    [Fact]
    public async Task UnlistedCategoryRun_GivesTheOtherStandInsTheirRealNamesBack()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await Movies(db, [new("a", "Action", 0), new("d", "Drama", 1)], [Movie("1", "a", 0), Movie("2", "d", 0)]);

        // the category list broke off: "d" only arrives as the stand-in its movies were filed under
        await Movies(db, [new("a", "Action", 0), new("d", "Other (d)", 1)], [Movie("3", "d", 0)], new LibraryWriter.CommitOptions(KeepUnlisted: true));

        Assert.Equal("Action,Drama", await Rows(db, "SELECT group_concat(name, ',') FROM (SELECT name FROM categories WHERE kind = 'movie' ORDER BY sort)"));
    }

    [Fact]
    public async Task Begin_RemovesALeftoverSortedCopy_AndCommitLeavesNoWorkTablesBehind()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "CREATE TABLE movies_sorted(x INTEGER)"));

        await Movies(db, [new("a", "Action", 0)], [Movie("1", "a", 0)]);

        Assert.Equal("0", await Rows(db, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%\\_sorted' ESCAPE '\\' OR name LIKE '%staging%'"));
    }

    [Fact]
    public async Task TheReplacedTableIsDroppedAfterTheSwap_AndALeftoverOneNeverBlocksTheNextCommit()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await Movies(db, [new("a", "Action", 0)], [Movie("1", "a", 0)]);
        await Movies(db, [new("a", "Action", 0)], [Movie("2", "a", 0)]);
        Assert.Equal("0", await Rows(db, "SELECT COUNT(*) FROM sqlite_master WHERE tbl_name = 'movies_old'"));

        // A crash between a swap and its cleanup: the replaced table is still there, with the other generation's index names.
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, """
            CREATE TABLE movies_old(id INTEGER PRIMARY KEY, key TEXT, category_key TEXT, sort INTEGER);
            INSERT INTO movies_old(key, category_key, sort) VALUES('x', 'a', 0);
            """));
        var live = await Rows(db, "SELECT substr(name, -1) FROM sqlite_master WHERE name LIKE 'ix_movies_category_%' AND tbl_name = 'movies'");
        var other = live == "a" ? "b" : "a";
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, $"CREATE INDEX ix_movies_category_{other} ON movies_old(category_key, sort)"));

        await Movies(db, [new("a", "Action", 0)], [Movie("3", "a", 0), Movie("4", "a", 1), Movie("5", "a", 2)]);

        Assert.Equal("3,4,5", await Rows(db, "SELECT group_concat(key, ',') FROM (SELECT key FROM movies ORDER BY id)"));
        Assert.Equal(other, await Rows(db, "SELECT substr(name, -1) FROM sqlite_master WHERE name LIKE 'ix_movies_category_%' AND tbl_name = 'movies'"));
        Assert.Equal("0", await Rows(db, "SELECT COUNT(*) FROM sqlite_master WHERE tbl_name IN ('movies_old', 'movies_staging', 'movies_sorted')"));
    }

    [Fact]
    public async Task TheSortedCopy_KeepsProviderOrder_AcrossCopyBatchesAndTiedSortKeys()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await Movies(db, [new("a", "Action", 0), new("d", "Drama", 1)], Enumerable.Range(0, 100).Select(i => Movie("old" + i, "d", 10_000 + i)));

        // 12,000 new rows (three copy batches) arriving in reverse order, the kept Drama rows (their old sort keys tie with
        // new rows), and one more row sharing a sort key across the first batch boundary.
        var w = new LibraryWriter(db, ItemKind.Movie);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "Action", 0, Kind: ItemKind.Movie), default);
        foreach (var i in Enumerable.Range(0, 12_000).Reverse())
        {
            await w.AddMovieAsync(Movie("n" + i, "a", i), default);
        }

        await w.AddMovieAsync(Movie("tie", "a", 4999), default);
        await w.CommitAsync(new LibraryWriter.CommitOptions(FailedCategories: ["d"]), default);

        Assert.Equal("12101", await Rows(db, "SELECT COUNT(*) FROM movies"));
        Assert.Equal("0", await Rows(db, "SELECT COUNT(*) FROM movies a JOIN movies b ON b.id = a.id + 1 WHERE b.sort < a.sort"));
        Assert.Equal("1", await Rows(db, "SELECT MIN(id) = 1 AND MAX(id) = 12101 FROM movies"));
    }

    [Fact]
    public async Task Series_HaveTheirOwnTable_AndStateIsRecordedWithTheSwap()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await Movies(db, [new("a", "Action", 0)], [Movie("1", "a", 0)]);
        var w = new LibraryWriter(db, ItemKind.Series);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new CategoryRecord("s", "Crime", 0, Kind: ItemKind.Series), default);
        await w.AddSeriesAsync(new SeriesRecord("900", "s", "The Wire", null, 2002, 9.3, 1690000000, 0), default);

        await w.CommitAsync(new LibraryWriter.CommitOptions(State: o => [new("library_series_last_success", "x" + o.Items)],
            CategoryCountsKey: "xtream_category_counts_series"), default);

        Assert.Equal("1|1", await Rows(db, "SELECT (SELECT COUNT(*) FROM movies) || '|' || (SELECT COUNT(*) FROM series)"));
        Assert.Equal("x1", await Rows(db, "SELECT value FROM sync_state WHERE name = 'library_series_last_success'"));
        Assert.Equal("{\"s\":1}", await Rows(db, "SELECT value FROM sync_state WHERE name = 'xtream_category_counts_series'"));
        Assert.Equal("live:live1,movie:a,series:s", await Rows(db, "SELECT group_concat(kind || ':' || key, ',') FROM (SELECT * FROM categories ORDER BY kind)"));
    }

    [Fact]
    public async Task Abort_LeavesTheLiveLibrary()
    {
        using var dir = new TempDir();
        using var db = await Open(dir);
        await Movies(db, [new("a", "Action", 0)], [Movie("1", "a", 0)]);
        var w = new LibraryWriter(db, ItemKind.Movie, batchSize: 1);
        await w.BeginAsync(default);
        await w.AddMovieAsync(Movie("2", "a", 0), default);

        await w.AbortAsync();

        Assert.Equal("1", await Rows(db, "SELECT group_concat(key) FROM movies"));
        Assert.Equal("0", await Rows(db, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%staging%'"));
    }
}
