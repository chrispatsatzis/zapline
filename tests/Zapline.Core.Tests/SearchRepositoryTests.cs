using Zapline.Core.Models;
using Zapline.Core.Search;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class SearchRepositoryTests
{
    private static async Task<(TempDir Dir, ProfileDatabase Db)> NewAsync()
    {
        var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db,
            [new CategoryRecord("news", "News", 0), new CategoryRecord("adult", "Adult", 1)],
            [
                CatalogWriterTests.Ch("k1", "news", 0, "BBC One"),
                CatalogWriterTests.Ch("k2", "news", 1, "BBC One HD"),
                CatalogWriterTests.Ch("k3", "news", 2, "One BBC Extra"),
                CatalogWriterTests.Ch("k4", "news", 3, "Ελληνική Τηλεόραση"),
                CatalogWriterTests.Ch("k5", "adult", 4, "BBC Hidden"),
                CatalogWriterTests.Ch("k6", "news", 5, "##### BBC #####"),
                CatalogWriterTests.Ch("k7", "news", 6, "NEAR \"quoted\" - AND (x) ^"),
            ]);
        await LibraryFixture.WriteMoviesAsync(db,
        [
            LibraryFixture.Movie("m1", "films", 0, "The One", year: 2020),
            LibraryFixture.Movie("m2", "films", 1, "One Day", year: 2011),
        ], ("films", "Films"));
        await LibraryFixture.WriteSeriesAsync(db, [LibraryFixture.Series("s1", "tv", 0, "Only One Season", year: 2019)], ("tv", "TV"));
        await db.WriteAsync(conn => MigrationsTests.Exec(conn, "INSERT INTO hidden_categories VALUES('live', 'adult')"));
        return (dir, db);
    }

    private static async Task BuildAllAsync(ProfileDatabase db)
    {
        foreach (var kind in SearchIndex.Kinds)
        {
            await SearchIndex.EnsureAsync(db, kind, default);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindsByPrefix_InEveryKind_ExactFirst_WithoutHiddenOrSeparators(bool indexed)
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            if (indexed)
            {
                await BuildAllAsync(db);
            }

            var results = await new SearchRepository(db).SearchAsync("one", 10, default);

            Assert.Equal(indexed, results.UsedIndex);
            Assert.Equal([ItemKind.Live, ItemKind.Movie, ItemKind.Series], results.Groups.Select(g => g.Kind));
            var channels = results.Groups[0].Hits.Select(h => h.Key).ToArray();
            Assert.Equal(3, channels.Length);
            Assert.DoesNotContain("k5", channels);
            Assert.DoesNotContain("k6", channels);
            Assert.Equal("News", results.Groups[0].Hits[0].CategoryName);
            Assert.Equal(["m2", "m1"], results.Groups[1].Hits.Select(h => h.Key)); // "one day" starts with the query
            Assert.Equal("s1", results.Groups[2].Hits.Single().Key);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactNameComesFirst_AndEveryTokenMustMatch(bool indexed)
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            if (indexed)
            {
                await BuildAllAsync(db);
            }

            var repo = new SearchRepository(db);
            Assert.Equal("k1", (await repo.SearchAsync("bbc one", 10, default)).Groups[0].Hits[0].Key);
            Assert.Equal(["k1", "k2", "k3"], (await repo.SearchAsync("one bbc", 10, default)).Groups[0].Hits.Select(h => h.Key).Order());
            Assert.Equal("k4", (await repo.SearchAsync("ελληνικη", 10, default)).Groups.Single().Hits.Single().Key);
            Assert.Equal(3, (await repo.SearchAsync("bb", 10, default)).Groups[0].Total);
        }
    }

    [Fact]
    public async Task BroadMatches_SkipBm25_ButKeepExactAndStartsWithFirst()
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            await BuildAllAsync(db);

            // Threshold 1: every query with two or more matches takes the broad (no bm25) path.
            var repo = new SearchRepository(db) { BroadMatchThreshold = 1 };
            var one = await repo.SearchAsync("one", 10, default);
            Assert.True(one.UsedIndex);
            Assert.Equal("k3", one.Groups[0].Hits[0].Key); // "one bbc extra" starts with the query
            Assert.Equal(3, one.Groups[0].Total);
            Assert.Equal(["m2", "m1"], one.Groups[1].Hits.Select(h => h.Key));
            Assert.Equal("k1", (await repo.SearchAsync("bbc one", 10, default)).Groups[0].Hits[0].Key); // exact name
            Assert.Equal(["k1", "k2", "k3"], (await repo.SearchAsync("one bbc", 10, default)).Groups[0].Hits.Select(h => h.Key).Order());
        }
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("*")]
    [InlineData("NEAR")]
    [InlineData("-")]
    [InlineData("AND")]
    [InlineData("OR (")]
    [InlineData("quoted\"")]
    [InlineData("^x")]
    public async Task HostileInput_NeverThrows(string input)
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            await BuildAllAsync(db);
            var results = await new SearchRepository(db).SearchAsync(input, 10, default);
            Assert.NotNull(results);
        }
    }

    [Theory]
    [InlineData("bbc\"one", "k1,k2,k3")]
    [InlineData("bbc:one", "k1,k2,k3")]
    [InlineData("(bbc)", "k1,k2,k3")]
    [InlineData("bbc*", "k1,k2,k3")]
    [InlineData("-bbc", "k1,k2,k3")]
    [InlineData("^bbc", "k1,k2,k3")]
    [InlineData("NEAR(bbc one)", "")]
    [InlineData("bbc OR one", "")]
    [InlineData("title:bbc", "")]
    public async Task SearchableHostileInput_ReachesTheIndex_AndIsMatchedLiterally(string input, string expected)
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            await BuildAllAsync(db);
            var results = await new SearchRepository(db).SearchAsync(input, 10, default);
            Assert.True(results.UsedIndex);
            Assert.Equal(expected, string.Join(',', results.Groups.SelectMany(g => g.Hits).Select(h => h.Key).Order(StringComparer.Ordinal)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothPathsMatchWordStarts_NotTheMiddleOfAWord(bool indexed)
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            await CatalogWriterTests.Import(db, [new CategoryRecord("news", "News", 0)],
            [
                CatalogWriterTests.Ch("k1", "news", 0, "BBC One"),
                CatalogWriterTests.Ch("k2", "news", 1, "Sky-News"),
                CatalogWriterTests.Ch("k3", "news", 2, "UK: Channel.Four (HD)"),
            ]);
            if (indexed)
            {
                await BuildAllAsync(db);
            }

            var repo = new SearchRepository(db);
            Assert.Empty((await repo.SearchAsync("bc", 10, default)).Groups); // review M3: once a substring in the fallback
            Assert.Equal("k2", (await repo.SearchAsync("news", 10, default)).Groups.Single().Hits.Single().Key);
            Assert.Equal("k3", (await repo.SearchAsync("four hd", 10, default)).Groups.Single().Hits.Single().Key);
            Assert.Equal("k3", (await repo.SearchAsync("chan", 10, default)).Groups.Single().Hits.Single().Key);
        }
    }

    [Fact]
    public async Task NearIsMatchedLiterally()
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            await BuildAllAsync(db);
            Assert.Equal("k7", (await new SearchRepository(db).SearchAsync("near quoted", 10, default)).Groups.Single().Hits.Single().Key);
        }
    }

    [Fact]
    public async Task AStaleIndexFallsBack_UntilRebuilt()
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            await BuildAllAsync(db);
            Assert.False(await SearchIndex.EnsureAsync(db, ItemKind.Movie, default)); // already current

            await LibraryFixture.WriteMoviesAsync(db, [LibraryFixture.Movie("m9", "films", 0, "Brand New One")], ("films", "Films"));
            var stale = await new SearchRepository(db).SearchAsync("brand", 10, default);
            Assert.False(stale.UsedIndex);
            Assert.Equal("m9", stale.Groups.Single().Hits.Single().Key);

            Assert.True(await SearchIndex.EnsureAsync(db, ItemKind.Movie, default));
            var fresh = await new SearchRepository(db).SearchAsync("brand", 10, default);
            Assert.True(fresh.UsedIndex);
            Assert.Equal("m9", fresh.Groups.Single().Hits.Single().Key);
        }
    }

    [Fact]
    public async Task ShortInput_IsNotSearched()
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            Assert.Empty((await new SearchRepository(db).SearchAsync("o", 10, default)).Groups);
        }
    }

    [Fact]
    public async Task Indexer_BuildsEveryKind_AndCoalesces()
    {
        var (dir, db) = await NewAsync();
        using (dir)
        using (db)
        {
            using var indexer = new SearchIndexer(db);
            var built = new List<string>();
            indexer.IndexBuilt += kind =>
            {
                lock (built)
                {
                    built.Add(kind);
                }

                indexer.Schedule(); // during the pass: coalesces into it, never a second concurrent pass
            };
            indexer.Schedule();
            indexer.Schedule();
            await indexer.WhenIdleAsync();
            Assert.Equal(SearchIndex.Kinds.Order(), built.Order());
            Assert.Equal(3, built.Count);
            Assert.Equal(1, indexer.PassesStarted);
            Assert.True((await new SearchRepository(db).SearchAsync("one", 10, default)).UsedIndex);
        }
    }
}
