using System.Diagnostics;
using Zapline.Core.Models;
using Zapline.Core.Search;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>The user's scale: 57k channels, 120k movies, 12k series. Query timings are best of 3 (review I2).</summary>
[Collection("Benchmarks")]
[Trait("Category", "Timing")]
public sealed class SearchBenchmarkTests(ITestOutputHelper output)
{
    private static readonly string[] Words =
    [
        "news", "sport", "cinema", "kids", "world", "one", "two", "plus", "max", "gold", "action", "drama", "family", "the", "return",
        "night", "day", "love", "war", "star", "ελληνική", "россия", "música", "deutsch", "français", "arena", "premier", "classic",
    ];

    private static string Name(int i, string prefix) =>
        $"{prefix} {Words[i % Words.Length]} {Words[(i / 7) % Words.Length]} {i}";

    [Fact]
    public async Task SearchStaysFast_AtTheUsersScale()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        var cats = Enumerable.Range(0, 900).Select(i => new CategoryRecord("c" + i, "Category " + i, i));
        await CatalogWriterTests.Import(db, cats, Enumerable.Range(0, 57_000).Select(i => CatalogWriterTests.Ch("k" + i, "c" + (i % 900), i, Name(i, "UK:"))));
        await LibraryFixture.WriteMoviesAsync(db,
            // Worst case for broad prefixes: two thirds start with "Film" ("fi"), one third with "The" ("th"), like real VOD lists.
            Enumerable.Range(0, 120_000).Select(i => LibraryFixture.Movie("m" + i, "mc" + (i % 300), i, Name(i, i % 3 == 0 ? "The" : "Film"),
                year: 1950 + i % 75)),
            Enumerable.Range(0, 300).Select(i => ("mc" + i, "Movies " + i)).ToArray());
        await LibraryFixture.WriteSeriesAsync(db,
            Enumerable.Range(0, 12_000).Select(i => LibraryFixture.Series("s" + i, "sc" + (i % 100), i, Name(i, "Show"))),
            Enumerable.Range(0, 100).Select(i => ("sc" + i, "Series " + i)).ToArray());

        var repo = new SearchRepository(db);
        var fallback = await Best(() => repo.SearchAsync("cinema night", 50, default));

        var build = Stopwatch.StartNew();
        var building = Task.Run(async () =>
        {
            foreach (var kind in SearchIndex.Kinds)
            {
                await SearchIndex.EnsureAsync(db, kind, default);
            }
        });
        var worstWrite = 0.0;
        var writes = 0;
        while (!building.IsCompleted)
        {
            var sw = Stopwatch.StartNew();
            await db.WriteAsync(conn => MigrationsTests.Exec(conn, $"INSERT OR REPLACE INTO favorites VALUES('live', 'k{writes % 100}', {writes})"));
            worstWrite = Math.Max(worstWrite, sw.Elapsed.TotalMilliseconds);
            writes++;
            await Task.Yield();
        }

        await building;
        output.WriteLine($"index build (all kinds): {build.ElapsedMilliseconds} ms; {writes} user writes during it, worst {worstWrite:0.0} ms");

        var three = new[] { "cinema", "the return", "ελληνικ", "classic 42", "sport arena" };
        var threeMs = 0.0;
        foreach (var q in three)
        {
            var ms = await Best(() => repo.SearchAsync(q, 50, default));
            output.WriteLine($"'{q}': {ms:0.0} ms");
            threeMs = Math.Max(threeMs, ms);
        }

        var twoMs = 0.0;
        foreach (var q in new[] { "ni", "fi", "th" }) // "fi"/"th" hit ~67 % / ~33 % of the movies: the broad worst case
        {
            var ms = await Best(() => repo.SearchAsync(q, 50, default));
            output.WriteLine($"'{q}' (2 chars): {ms:0.0} ms");
            twoMs = Math.Max(twoMs, ms);
        }

        output.WriteLine($"LIKE fallback 'cinema night': {fallback:0.0} ms");

        var fi = await repo.SearchAsync("fi", 50, default);
        Assert.Equal(SearchRepository.CountCap, fi.Groups.Single(g => g.Kind == ItemKind.Movie).Total);
        Assert.True(fi.Groups.Single(g => g.Kind == ItemKind.Movie).TotalCapped);

        Assert.True((await repo.SearchAsync("cinema", 50, default)).UsedIndex);

        // Review M13: the republish (its publish write drops the existing 120k-row movie index) and a 120k library commit
        // (sorted copy, swap and the replaced table's drop, review I1), each with a user writer alongside. Printed only.
        await db.WriteAsync(conn => MigrationsTests.Exec(conn,
            $"UPDATE sync_state SET value = 'restamped' WHERE name = '{SearchKeys.Generation(ItemKind.Movie)}'"));
        var republish = Task.Run(() => SearchIndex.EnsureAsync(db, ItemKind.Movie, default));
        var republishWorst = 0.0;
        while (!republish.IsCompleted)
        {
            var sw = Stopwatch.StartNew();
            await db.WriteAsync(conn => MigrationsTests.Exec(conn, "INSERT OR REPLACE INTO favorites VALUES('movie', 'm1', 1)"));
            republishWorst = Math.Max(republishWorst, sw.Elapsed.TotalMilliseconds);
            await Task.Yield();
        }

        Assert.True(await republish);
        output.WriteLine($"movie index republish: worst user write {republishWorst:0.0} ms");
        var (libraryWorst, libraryWrites, swap) = await LibrarySwapWriteTests.CommitWithAWriterAsync(db, 120_000, seed: 7);
        output.WriteLine($"120k library commit: {libraryWrites} user writes, worst {libraryWorst} ms; swap lock {swap.TotalMilliseconds:0.0} ms");

        // Wall-clock budgets depend on machine load, so like the other benchmarks they are asserted only with ZAPLINE_SLOW=1 (a shared
        // CI runner stalled a write for 991 ms, past the 3x headroom). The timings are printed above on every run, and the index,
        // count-cap and republish checks run everywhere. The stall and fallback budgets (250 / 300 ms) are asserted with 3x headroom.
        if (Environment.GetEnvironmentVariable("ZAPLINE_SLOW") == "1")
        {
            Assert.True(threeMs <= 50, $"{threeMs:0.0} ms");
            Assert.True(twoMs <= 150, $"{twoMs:0.0} ms");
            Assert.True(worstWrite <= 750, $"a user write waited {worstWrite:0.0} ms during the index build (budget 250 ms)");
            Assert.True(fallback <= 900, $"LIKE fallback {fallback:0.0} ms (budget 300 ms)");
        }
    }

    internal static async Task<double> Best<T>(Func<Task<T>> action)
    {
        var best = double.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            await action();
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
        }

        return best;
    }
}
