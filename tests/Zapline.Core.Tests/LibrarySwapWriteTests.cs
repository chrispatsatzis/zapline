using System.Diagnostics;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>
/// Review I1: a library commit never holds the single writer for long. The sorted copy, the replaced table's drop and the
/// swap all run in short writes, so a user write (a favorite) gets through during the whole commit.
/// </summary>
[Collection("Benchmarks")]
public sealed class LibrarySwapWriteTests
{
    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    /// <summary>
    /// GitHub's Windows runners stalled a single user write for 290 to 790 ms (17 ms on an M4), as long as the stalls these
    /// budgets catch, so there the worst write is printed only.
    /// </summary>
    internal static readonly bool AssertWriteStalls = !(OperatingSystem.IsWindows() &&
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase));

    internal static async Task<(long WorstWrite, int Writes, TimeSpan Swap)> CommitWithAWriterAsync(ProfileDatabase db, int movies, int seed)
    {
        var writer = new LibraryWriter(db, ItemKind.Movie);
        var commit = Task.Run(async () =>
        {
            await writer.BeginAsync(CancellationToken.None);
            for (var c = 0; c < 300; c++)
            {
                await writer.AddCategoryAsync(new CategoryRecord("mc" + c, "Movies " + c, c, Kind: ItemKind.Movie), CancellationToken.None);
            }

            for (var i = 0; i < movies; i++)
            {
                await writer.AddMovieAsync(LibraryFixture.Movie("m" + i, "mc" + (i % 300), i, $"Film {seed} {i}",
                    year: i % 10 == 0 ? null : 1950 + i % 75, added: 1_700_000_000 + i), CancellationToken.None);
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
        return (writes.DefaultIfEmpty(0).Max(), writes.Count, writer.LastSwapDuration);
    }

    [Fact]
    public async Task AUserWriteGetsThrough_DuringA30kLibraryCommit()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CommitWithAWriterAsync(db, 30_000, seed: 1); // the second commit also drops a 30k-row table with five indexes

        var worst = long.MaxValue;
        var swap = TimeSpan.MaxValue;
        var count = 0;
        for (var run = 0; run < 2; run++) // best of 2 (common.md)
        {
            var (w, n, s) = await CommitWithAWriterAsync(db, 30_000, seed: run + 2);
            worst = Math.Min(worst, w);
            swap = s < swap ? s : swap;
            count = n;
        }

        Log($"30k library commit: {count} user writes, worst {worst} ms; swap lock {swap.TotalMilliseconds:0.0} ms");
        Assert.True(count > 0);
        if (AssertWriteStalls)
        {
            Assert.True(worst < 250, $"a user write waited {worst} ms during the commit");
        }

        Assert.Equal("0", await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE tbl_name IN ('movies_old', 'movies_staging', 'movies_sorted')").ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
}
