using Microsoft.Extensions.Time.Testing;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class LibraryRepositoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(TempDir Dir, ProfileDatabase Db, LibraryRepository Repo, FakeTimeProvider Time)> NewAsync()
    {
        var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        await LibraryFixture.WriteMoviesAsync(db,
        [
            LibraryFixture.Movie("m1", "drama", 0, "Zebra Days", year: 2001, added: 100),
            LibraryFixture.Movie("m2", "drama", 1, "Ålborg Nights", year: null, added: 300),
            LibraryFixture.Movie("m3", "comedy", 2, "apple pie", year: 2020, added: null),
            LibraryFixture.Movie("m4", "comedy", 3, "Mango 100%", year: 1999, added: 200),
            LibraryFixture.Movie("m5", "kids", 4, "Kids Film", year: 2010, added: 50),
        ], ("drama", "Drama"), ("comedy", "Comedy"), ("kids", "Kids"));
        await LibraryFixture.WriteSeriesAsync(db,
        [
            LibraryFixture.Series("s1", "tv", 0, "Show One", year: 2015, modified: 10),
            LibraryFixture.Series("s2", "tv", 1, "Show Two", year: 2018, modified: 20),
        ], ("tv", "TV"));
        var time = new FakeTimeProvider(T0);
        return (dir, db, new LibraryRepository(db, time), time);
    }

    private static async Task<string[]> Keys(LibraryRepository repo, LibraryQuery q) =>
        (await repo.GetPageAsync(q, 0, 100, default)).Select(r => r.Key).ToArray();

    [Fact]
    public async Task Categories_InProviderOrder_WithCounts_WithoutHidden()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            await repo.SetCategoryHiddenAsync(ItemKind.Movie, "kids", true, default);
            var cats = await repo.GetCategoriesAsync(ItemKind.Movie, default);
            Assert.Equal(["drama:2", "comedy:2"], cats.Select(c => $"{c.Key}:{c.ChannelCount}"));
            var rows = await repo.GetHiddenCategoryRowsAsync(ItemKind.Movie, default);
            Assert.Equal(["drama:False", "comedy:False", "kids:True"], rows.Select(r => $"{r.Key}:{r.Hidden}"));
        }
    }

    [Fact]
    public async Task Sorts_PutEmptyValuesLast()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            Assert.Equal(["m1", "m2", "m3", "m4", "m5"], await Keys(repo, LibraryQuery.All(ItemKind.Movie)));
            Assert.Equal(["m2", "m3", "m5", "m4", "m1"], await Keys(repo, LibraryQuery.All(ItemKind.Movie, LibrarySort.Name))); // ålborg folds to alborg
            Assert.Equal(["m3", "m5", "m1", "m4", "m2"], await Keys(repo, LibraryQuery.All(ItemKind.Movie, LibrarySort.Year)));
            Assert.Equal(["m2", "m4", "m1", "m5", "m3"], await Keys(repo, LibraryQuery.All(ItemKind.Movie, LibrarySort.Added)));
            Assert.Equal(["m3", "m4"], await Keys(repo, LibraryQuery.ForCategory(ItemKind.Movie, "comedy", LibrarySort.Name)));
            Assert.Equal(["s2", "s1"], await Keys(repo, LibraryQuery.All(ItemKind.Series, LibrarySort.Added)));
        }
    }

    [Fact]
    public async Task All_HidesHiddenCategories_FavoritesKeepThem_InAddedOrder()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            await repo.SetFavoriteAsync(ItemKind.Movie, "m5", true, default);
            time.Advance(TimeSpan.FromSeconds(1));
            await repo.SetFavoriteAsync(ItemKind.Movie, "m1", true, default);
            await repo.SetCategoryHiddenAsync(ItemKind.Movie, "kids", true, default);

            Assert.DoesNotContain("m5", await Keys(repo, LibraryQuery.All(ItemKind.Movie)));
            Assert.Equal(["m5", "m1"], await Keys(repo, LibraryQuery.Favorites(ItemKind.Movie)));
            Assert.True((await repo.GetPageAsync(LibraryQuery.Favorites(ItemKind.Movie), 0, 10, default))[0].IsFavorite);
            Assert.True(await repo.IsFavoriteAsync(ItemKind.Movie, "m1", default));
            Assert.Equal(4, await repo.CountAsync(LibraryQuery.All(ItemKind.Movie), default));
        }
    }

    [Fact]
    public async Task Filter_MatchesFoldedNames_AndEscapesWildcards()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            Assert.Equal(["m2"], await Keys(repo, LibraryQuery.All(ItemKind.Movie).WithFilter("ALBORG")));
            Assert.Equal(["m4"], await Keys(repo, LibraryQuery.All(ItemKind.Movie).WithFilter("100%")));
            Assert.Empty(await Keys(repo, LibraryQuery.All(ItemKind.Movie).WithFilter("_")));
        }
    }

    [Fact]
    public async Task IndexOf_AgreesWithThePage()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            // Every sort (NULL years/added times included) and the filtered form: the count-before SQL must agree with the pages.
            foreach (var sort in Enum.GetValues<LibrarySort>())
            {
                foreach (var q in new[] { LibraryQuery.All(ItemKind.Movie, sort), LibraryQuery.All(ItemKind.Movie, sort).WithFilter("movie") })
                {
                    var keys = await Keys(repo, q);
                    for (var i = 0; i < keys.Length; i++)
                    {
                        Assert.Equal(i, await repo.IndexOfAsync(q, keys[i], default));
                    }
                }
            }

            var all = LibraryQuery.All(ItemKind.Movie, LibrarySort.Year);
            Assert.Equal(-1, await repo.IndexOfAsync(all, "nope", default));
        }
    }

    [Fact]
    public async Task Progress_FollowsTheThresholds()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            Assert.Equal(ProgressOutcome.Cleared, await repo.SaveProgressAsync(ItemKind.Movie, "m1", null, 20, 1000, default));
            Assert.Null(await repo.GetResumeAsync(ItemKind.Movie, "m1", default));

            Assert.Equal(ProgressOutcome.Saved, await repo.SaveProgressAsync(ItemKind.Movie, "m1", null, 400, 1000, default));
            Assert.Equal(400, (await repo.GetResumeAsync(ItemKind.Movie, "m1", default))!.PositionSeconds);
            var row = (await repo.GetPageAsync(LibraryQuery.All(ItemKind.Movie), 0, 1, default))[0];
            Assert.Equal(0.4, row.Progress!.Value, 3);

            Assert.Equal(ProgressOutcome.Watched, await repo.SaveProgressAsync(ItemKind.Movie, "m1", null, 950, 1000, default));
            Assert.Null(await repo.GetResumeAsync(ItemKind.Movie, "m1", default));
            Assert.True((await repo.GetPageAsync(LibraryQuery.All(ItemKind.Movie), 0, 1, default))[0].Watched);

            await repo.MarkWatchedAsync(ItemKind.Movie, "m1", null, false, default);
            Assert.False((await repo.GetPageAsync(LibraryQuery.All(ItemKind.Movie), 0, 1, default))[0].Watched);
        }
    }

    [Fact]
    public async Task MarkWatchedMany_WritesEveryKey_InOneWrite_AndClearsTheirResume()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            await repo.SaveProgressAsync(ItemKind.Episode, "e1", "s", 600, 2400, CancellationToken.None);
            await repo.MarkWatchedManyAsync(ItemKind.Episode, ["e1", "e2", "e3"], "s", true, CancellationToken.None);

            var progress = await repo.GetEpisodeProgressAsync("s", CancellationToken.None);
            Assert.Equal(["e1", "e2", "e3"], progress.Watched.Order());
            Assert.Empty(progress.Resume);
        }
    }

    [Fact]
    public async Task ContinueWatching_MostRecentFirst_SeriesByTheirLatestEpisode()
    {
        var (dir, db, repo, time) = await NewAsync();
        using (dir)
        using (db)
        {
            await repo.SaveSeriesDetailsAsync(new SeriesDetails("s1", null, null, null, null, null, 10, T0,
                [new EpisodeInfo("e11", "s1", 1, 1, "Pilot", "mkv", 1500, null, null, 0), new EpisodeInfo("e12", "s1", 1, 2, "Two", "mkv", 1500, null, null, 1)]), default);
            await repo.SaveSeriesDetailsAsync(new SeriesDetails("s2", null, null, null, null, null, 20, T0,
                [new EpisodeInfo("e21", "s2", 2, 5, "Five", "mkv", 1500, null, null, 0)]), default);

            await repo.SaveProgressAsync(ItemKind.Movie, "m3", null, 100, 1000, default);
            time.Advance(TimeSpan.FromMinutes(1));
            await repo.SaveProgressAsync(ItemKind.Movie, "m1", null, 100, 1000, default);
            await repo.SaveProgressAsync(ItemKind.Episode, "e21", "s2", 100, 1500, default);
            time.Advance(TimeSpan.FromMinutes(1));
            await repo.SaveProgressAsync(ItemKind.Episode, "e12", "s1", 100, 1500, default);

            Assert.Equal(["m1", "m3"], await Keys(repo, LibraryQuery.Continue(ItemKind.Movie)));
            var series = await repo.GetPageAsync(LibraryQuery.Continue(ItemKind.Series), 0, 10, default);
            Assert.Equal(["s1:S1 · E2", "s2:S2 · E5"], series.Select(s => $"{s.Key}:{s.Note}"));

            var progress = await repo.GetEpisodeProgressAsync("s1", default);
            Assert.Equal(100, progress.Resume["e12"].PositionSeconds);
            await repo.SaveProgressAsync(ItemKind.Episode, "e11", "s1", 1450, 1500, default);
            Assert.Contains("e11", (await repo.GetEpisodeProgressAsync("s1", default)).Watched);
        }
    }

    [Fact]
    public async Task DetailCaches_RoundTrip_AndEpisodesAreReplaced()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            var movie = new MovieDetails("m1", "Plot", "A, B", "Dir", "Drama", 5400, "http://img/b.jpg", "2001-05-01", T0);
            await repo.SaveMovieDetailsAsync(movie, default);
            Assert.Equal(movie, await repo.GetMovieDetailsAsync("m1", default));

            await repo.SaveSeriesDetailsAsync(new SeriesDetails("s1", "P", null, null, null, null, 10, T0,
                [new EpisodeInfo("b", "s1", 2, 1, "B", null, null, null, null, 1), new EpisodeInfo("a", "s1", 1, 1, "A", null, null, null, null, 0)]), default);
            await repo.SaveSeriesDetailsAsync(new SeriesDetails("s1", "P2", null, null, null, null, 11, T0,
                [new EpisodeInfo("c", "s1", 1, 1, "C", null, null, null, null, 0)]), default);
            var details = await repo.GetSeriesDetailsAsync("s1", default);
            Assert.Equal("P2", details!.Plot);
            Assert.Equal(["c"], details.Episodes.Select(e => e.Key));
        }
    }

    [Fact]
    public async Task PlayInfos_ReadTheRows()
    {
        var (dir, db, repo, _) = await NewAsync();
        using (dir)
        using (db)
        {
            var m = await repo.GetMovieAsync("m4", default);
            Assert.Equal(("Mango 100%", "comedy", "mkv", "m4"), (m!.Name, m.CategoryKey, m.ContainerExt, m.Stream));
            Assert.Contains("stream redacted", m.ToString(), StringComparison.Ordinal);
            Assert.Equal("Show Two", (await repo.GetSeriesAsync("s2", default))!.Name);
            Assert.Null(await repo.GetMovieAsync("nope", default));
        }
    }
}
