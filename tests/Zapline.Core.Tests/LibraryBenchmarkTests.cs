using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

[Collection("Benchmarks")]
[Trait("Category", "Timing")]
public sealed class LibraryBenchmarkTests
{
    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    [Fact]
    public async Task MigrationCommitsAndIndexOf_AtTheUsersSize()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ZAPLINE_SLOW") == "1", "set ZAPLINE_SLOW=1 for the library benchmark");
        var migrate = long.MaxValue;
        var worstWrite = 0L;
        var swap = 0.0;
        var indexOf = long.MaxValue;
        for (var run = 0; run < 2; run++)
        {
            using var dir = new TempDir();
            var path = dir.File("profile.db");
            LibraryFixture.CreateVersion5(path, channels: 57_600, movies: 120_000, series: 12_000, favorites: 5_000);
            SqliteConnection.ClearAllPools();

            var sw = Stopwatch.StartNew();
            using var db = new ProfileDatabase(path);
            await db.InitializeAsync(); // v5 → v6 (index renames and rebuilds), then the fold/separator checks
            migrate = Math.Min(migrate, sw.ElapsedMilliseconds);

            var writer = new LibraryWriter(db, ItemKind.Movie);
            var commit = Task.Run(async () =>
            {
                await writer.BeginAsync(CancellationToken.None);
                foreach (var category in LibraryFixture.MovieCategories(900))
                {
                    await writer.AddCategoryAsync(category, CancellationToken.None);
                }

                foreach (var movie in LibraryFixture.Movies(120_000, seed: run + 1))
                {
                    await writer.AddMovieAsync(movie, CancellationToken.None);
                }

                await writer.CommitAsync(new LibraryWriter.CommitOptions(), CancellationToken.None);
            });
            var writes = new List<long>();
            while (!commit.IsCompleted)
            {
                var w = Stopwatch.StartNew();
                await db.WriteAsync(conn => ProfileDatabase.Execute(conn,
                    "INSERT OR REPLACE INTO favorites(kind, key, added_at) VALUES('movie', 'm1', 1)"), CancellationToken.None);
                writes.Add(w.ElapsedMilliseconds);
                await Task.Yield();
            }

            await commit;
            worstWrite = Math.Max(worstWrite, writes.DefaultIfEmpty(0).Max());
            swap = Math.Max(swap, writer.LastSwapDuration.TotalMilliseconds);

            // Review I4: the count-before IndexOf at 120k rows, the slowest shapes (Year sort with NULLs, a filter).
            var repo = new LibraryRepository(db, TimeProvider.System);
            var last = "m119999";
            var worstShape = 0L;
            foreach (var query in new[]
                     {
                         LibraryQuery.All(ItemKind.Movie, LibrarySort.Name), LibraryQuery.All(ItemKind.Movie, LibrarySort.Year),
                         LibraryQuery.All(ItemKind.Movie, LibrarySort.Added).WithFilter("film"),
                     })
            {
                var q = Stopwatch.StartNew();
                Assert.True(await repo.IndexOfAsync(query, last, CancellationToken.None) >= 0);
                worstShape = Math.Max(worstShape, q.ElapsedMilliseconds);
            }

            indexOf = Math.Min(indexOf, worstShape); // best of the 2 runs of the worst shape
        }

        Log($"v5→v6 migration {migrate} ms; worst user write during a 120k library commit {worstWrite} ms; swap lock {swap:0} ms; IndexOf (worst shape) {indexOf} ms");
        Assert.True(migrate < 10_000, $"migration {migrate} ms");
        Assert.True(worstWrite < 250, $"write {worstWrite} ms");
        Assert.True(swap < 200, $"swap {swap:0} ms");
        Assert.True(indexOf < 100, $"IndexOf {indexOf} ms");
    }
}
