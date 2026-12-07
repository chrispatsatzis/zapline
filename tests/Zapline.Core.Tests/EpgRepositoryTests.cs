using Zapline.Core.Epg;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class EpgRepositoryTests
{
    private static readonly DateTimeOffset Noon = DateTimeOffset.FromUnixTimeSeconds(EpgWriterTests.T0);

    /// <summary>The caller disposes the database (<c>using var db = …</c>), so the TempDir can be deleted.</summary>
    private static async Task<(EpgRepository Repo, ProfileDatabase Db)> Setup(TempDir dir)
    {
        var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)],
            [EpgWriterTests.Live("k1", "One", epgId: "one"), EpgWriterTests.Live("k2", "Two", epgId: "two", sort: 1), EpgWriterTests.Live("k3", "Three", sort: 2)]);
        await EpgWriterTests.Guide(db, [("one", ["One"]), ("two", ["Two"])],
        [
            EpgWriterTests.P("one", -1, "Before"), EpgWriterTests.P("one", 0, "Noon"), EpgWriterTests.P("one", 1, "After"),
            EpgWriterTests.P("two", 1, "Later on two"),
            new XmltvProgramme("one", EpgWriterTests.T0 + 1800, EpgWriterTests.T0 + 2400, "Overlap", "Short"),
        ]);
        return (new EpgRepository(db), db);
    }

    [Fact]
    public async Task Now_ForABatch_LatestStartWins_GapsAndUnmappedAbsent()
    {
        using var dir = new TempDir();
        var (repo, db) = await Setup(dir);
        using var _db = db;

        var now = await repo.GetNowAsync(["k1", "k2", "k3"], Noon.AddMinutes(35), default);

        Assert.Equal(["k1"], now.Keys);
        Assert.Equal("Overlap", now["k1"].Title);
        Assert.Equal("Noon", (await repo.GetNowAsync(["k1"], Noon.AddMinutes(5), default))["k1"].Title);
    }

    [Fact]
    public async Task NowNext_AndAGap()
    {
        using var dir = new TempDir();
        var (repo, db) = await Setup(dir);
        using var _db = db;

        var one = await repo.GetNowNextAsync("k1", Noon.AddMinutes(5), default);
        var two = await repo.GetNowNextAsync("k2", Noon.AddMinutes(5), default);

        Assert.Equal(("Noon", "Overlap"), (one.Now?.Title, one.Next?.Title));
        Assert.Null(two.Now);
        Assert.Equal("Later on two", two.Next?.Title);
    }

    [Fact]
    public async Task ScheduleAndWindow_IncludeWhatStartedBefore()
    {
        using var dir = new TempDir();
        var (repo, db) = await Setup(dir);
        using var _db = db;

        var schedule = await repo.GetScheduleAsync("k1", Noon.AddMinutes(30), Noon.AddHours(3), default);
        var window = await repo.GetWindowAsync(["k1", "k2", "k3"], Noon.AddMinutes(30), Noon.AddHours(1).AddMinutes(1), default);

        Assert.Equal(["Noon", "Overlap", "After"], schedule.Select(p => p.Title));
        Assert.Equal(["Noon", "Overlap", "After"], window["k1"].Select(p => p.Title));
        Assert.Equal(["Later on two"], window["k2"].Select(p => p.Title));
        Assert.False(window.ContainsKey("k3"));
    }

    [Fact]
    public async Task Offset_ShiftsQueriesAndResults()
    {
        using var dir = new TempDir();
        var (repo, db) = await Setup(dir);
        using var _db = db;
        repo.Offset = TimeSpan.FromHours(1);

        var now = (await repo.GetNowAsync(["k1"], Noon.AddMinutes(65), default))["k1"];

        Assert.Equal(("Noon", Noon.AddHours(1), Noon.AddHours(2)), (now.Title, now.Start, now.End));
        Assert.Equal(0.25, now.Progress(Noon.AddMinutes(75)), 3);
    }

    [Fact]
    public async Task Offset_ShiftsScheduleAndWindowQueriesAndResults()
    {
        using var dir = new TempDir();
        var (repo, db) = await Setup(dir);
        using var _db = db;
        repo.Offset = TimeSpan.FromHours(1);

        // stored (source UTC): Before -1h, Noon 0h, Overlap 0:30-0:40, After +1h; shown +1h later each
        var schedule = await repo.GetScheduleAsync("k1", Noon.AddHours(1), Noon.AddHours(3), default);
        var window = (await repo.GetWindowAsync(["k1", "k2"], Noon.AddHours(1), Noon.AddHours(3), default));

        Assert.Equal(["Noon", "Overlap", "After"], schedule.Select(p => p.Title));
        Assert.Equal([Noon.AddHours(1), Noon.AddMinutes(90), Noon.AddHours(2)], schedule.Select(p => p.Start));
        Assert.Equal(["Noon", "Overlap", "After"], window["k1"].Select(p => p.Title));
        Assert.Equal([Noon.AddHours(1), Noon.AddMinutes(90), Noon.AddHours(2)], window["k1"].Select(p => p.Start));
        Assert.Equal([Noon.AddHours(2)], window["k2"].Select(p => p.Start));
    }

    [Fact]
    public async Task HasProgrammes()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        Assert.False(await new EpgRepository(db).HasProgrammesAsync(default));
        using var other = new TempDir();
        var (repo, otherDb) = await Setup(other);
        using var _db = otherDb;
        Assert.True(await repo.HasProgrammesAsync(default));
    }
}
