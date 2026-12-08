using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class EpgWriterTests
{
    internal static readonly long T0 = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    internal static ChannelRecord Live(string key, string name, string? epgId = null, int sort = 0, string cat = "a") =>
        new(key, cat, null, name, null, "http://h/" + key, epgId, null, null, sort);

    internal static XmltvProgramme P(string id, int hour, string title) => new(id, T0 + hour * 3600, T0 + (hour + 1) * 3600, title, null);

    internal static async Task<EpgWriter.Outcome> Guide(ProfileDatabase db, (string Id, string[] Names)[] channels, IEnumerable<XmltvProgramme> programmes,
        bool keepUnseen = false, long keepFrom = 0, int batch = 5000)
    {
        var w = new EpgWriter(db, batch);
        await w.BeginAsync(default);
        foreach (var (id, names) in channels)
        {
            await w.AddChannelAsync(new XmltvChannel(id, names), default);
        }

        foreach (var p in programmes)
        {
            await w.AddProgrammeAsync(p, default);
        }

        return await w.CommitAsync(new EpgWriter.CommitOptions(keepUnseen, keepFrom,
            o => [new("epg_test", o.Programmes.ToString(System.Globalization.CultureInfo.InvariantCulture))]), default);
    }

    internal static Task<Dictionary<string, string>> Map(ProfileDatabase db) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT channel_key, xmltv_id FROM channel_epg_map";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, string>();
        while (r.Read())
        {
            map[r.GetString(0)] = r.GetString(1);
        }

        return map;
    });

    [Fact]
    public async Task Import_Swaps_MatchesByIdThenName_AndRecordsState()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)],
        [
            Live("k1", "Anything", epgId: "bbc1.uk", sort: 0),
            Live("k2", "UK: BBC Two HD", sort: 1),
            Live("k3", "Das Erste", epgId: "DASERSTE.DE", sort: 2),
            Live("k4", "Nothing Matches", sort: 3),
            Live("k5", "##### UK #####", sort: 4),
        ]);

        var outcome = await Guide(db,
            [("bbc1.uk", ["BBC One"]), ("bbc2.uk", ["BBC Two"]), ("daserste.de", ["ARD"]), ("other", ["Other"])],
            [P("bbc1.uk", 0, "News"), P("bbc2.uk", 0, "Film"), P("daserste.de", 0, "Tagesschau")], batch: 1);

        Assert.Equal(new Dictionary<string, string> { ["k1"] = "bbc1.uk", ["k2"] = "bbc2.uk", ["k3"] = "daserste.de" }, await Map(db));
        Assert.Equal((3, 4, 3), (outcome.Programmes, outcome.Channels, outcome.MatchedChannels));
        Assert.Equal(0, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%staging%'")));
        Assert.Equal("3", await new CatalogRepository(db).GetStateAsync("epg_test", default));
    }

    [Fact]
    public async Task SharedName_PrefersTheGuideChannelWithProgrammes()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)], [Live("k", "Sky News")]);

        await Guide(db, [("a.empty", ["Sky News"]), ("z.full", ["Sky News HD"])], [P("z.full", 0, "Headlines")]);

        Assert.Equal("z.full", (await Map(db))["k"]);
    }

    [Fact]
    public async Task CatalogSwapAndCheckpoint_RecomputeTheMap()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)], [Live("k1", "Unrelated")]);
        await Guide(db, [("rai1.it", ["Rai 1"])], [P("rai1.it", 0, "TG1")]);
        Assert.Empty(await Map(db));

        var w = new CatalogWriter(db, 1);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "A", 0), default);
        await w.AddChannelAsync(Live("k2", "IT: Rai 1 FHD"), default);
        await w.CheckpointAsync(default);
        Assert.Equal("rai1.it", (await Map(db))["k2"]);

        await w.CommitAsync(default);
        Assert.Equal("rai1.it", (await Map(db))["k2"]);
    }

    [Fact]
    public async Task Map_LargerThanOneWriteBatch_IsPublishedWhole_AndTheOldProgrammesAreDropped()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        var channels = Enumerable.Range(0, 1201).Select(i => Live($"k{i}", $"Channel {i}", epgId: $"g{i}", sort: i)).ToArray();
        await CatalogWriterTests.Import(db, [new("a", "A", 0)], channels);

        var outcome = await Guide(db, Enumerable.Range(0, 1201).Select(i => ($"g{i}", new[] { $"Channel {i}" })).ToArray(), [P("g0", 0, "Show")]);

        Assert.Equal(1201, (await Map(db)).Count); // three 500-row write batches, one publish
        Assert.Equal(1201, outcome.MatchedChannels);
        Assert.Equal(0L, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('programmes_old', 'programmes_staging')")));
    }

    [Fact]
    public async Task KeepUnseen_KeepsChannelsTheCutFileNeverReached()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)], [Live("ka", "A", epgId: "a"), Live("kb", "B", epgId: "b", sort: 1)]);
        await Guide(db, [("a", ["A"]), ("b", ["B"])], [P("a", 0, "Old A"), P("b", -30, "Expired B"), P("b", 0, "Old B")]);

        var outcome = await Guide(db, [("a", ["A"]), ("b", ["B"])], [P("a", 0, "New A")], keepUnseen: true, keepFrom: T0 - 3600);

        var titles = await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn,
            "SELECT group_concat(title, ',') FROM (SELECT title FROM programmes ORDER BY xmltv_id, start_utc)"));
        Assert.Equal("New A,Old B", titles);
        Assert.Equal(1, outcome.KeptChannels);
        Assert.Equal("b", (await Map(db))["kb"]);
        // the kept channel's count follows the programmes that survived the retention cut (2 before, 1 kept)
        Assert.Equal(1L, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT programme_count FROM epg_channels WHERE xmltv_id = 'b'")));
    }

    [Fact]
    public async Task DatabaseWithIncrementalAutoVacuum_GivesTheOldGuidePagesBackAfterASwap()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "PRAGMA auto_vacuum = INCREMENTAL;\nVACUUM;"));
        Assert.Equal(2L, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA auto_vacuum")));
        var channels = new[] { ("a", new[] { "A" }) };
        var programmes = Enumerable.Range(0, 3000).Select(i => P("a", i, new string('x', 200) + i));
        await Guide(db, channels, programmes);

        await Guide(db, channels, programmes); // the first guide's table is dropped: its pages are free

        Assert.Equal(0L, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA freelist_count")));
    }

    [Fact]
    public async Task DatabaseWithoutAutoVacuum_IsNotVacuumedBehindTheUsersBack()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        Assert.Equal(0L, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA auto_vacuum")));
        var channels = new[] { ("a", new[] { "A" }) };
        var programmes = Enumerable.Range(0, 3000).Select(i => P("a", i, new string('x', 200) + i));
        await Guide(db, channels, programmes);

        await Guide(db, channels, programmes);

        Assert.True(await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "PRAGMA freelist_count")) > 0); // no full VACUUM is run
    }

    [Fact]
    public async Task ARecomputeThatThrows_AfterACommittedCatalogSwap_DoesNotFailTheSwap_AndIsReported()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)], [Live("k1", "Rai 1")]);
        await Guide(db, [("rai1.it", ["Rai 1"])], [P("rai1.it", 0, "TG1")]);
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn,
            "CREATE TRIGGER boom BEFORE INSERT ON channel_epg_map BEGIN SELECT RAISE(ABORT, 'boom'); END"));
        var reported = new List<Exception>();
        BackgroundFailures.Sink = (_, ex) => reported.Add(ex);
        try
        {
            await CatalogWriterTests.Import(db, [new("a", "A", 0)], [Live("k2", "Rai 1 HD")]); // the swap itself commits

            Assert.Single(reported);
            Assert.Equal(1L, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM channels WHERE key = 'k2'")));
        }
        finally
        {
            BackgroundFailures.Sink = null;
        }
    }

    [Fact]
    public async Task Programmes_RoundTripTextExactly_NullAndEmptyDescriptions_LongAndNonAsciiValues_AndDuplicatesAreIgnored()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        var longTitle = new string('é', 700); // 1400 UTF-8 bytes: past the stack buffer
        var emoji = "Fußball 😀 日本語";
        var programmes = new[]
        {
            new XmltvProgramme("a", T0, T0 + 3600, emoji, "with description"),
            new XmltvProgramme("a", T0 + 3600, T0 + 7200, longTitle, null),
            new XmltvProgramme("a", T0 + 7200, T0 + 10800, "empty", ""),
            new XmltvProgramme("a", T0, T0 + 3600, "duplicate start", "ignored"),
        };

        var outcome = await Guide(db, [("a", ["A"])], programmes, batch: 3); // the duplicate lands in the second batch... and in the first

        Assert.Equal(3, outcome.Programmes);
        var rows = await db.ReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT title, description, end_utc FROM programmes ORDER BY start_utc";
            using var r = cmd.ExecuteReader();
            var list = new List<(string, string?, long)>();
            while (r.Read())
            {
                list.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetInt64(2)));
            }

            return list;
        });
        Assert.Equal([(emoji, "with description", T0 + 3600), (longTitle, null, T0 + 7200), ("empty", "", T0 + 10800)], rows);
    }

    [Fact]
    public async Task AFailingInsert_ThrowsFromTheFlush_RollsBack_AndLeavesTheDatabaseUsable()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await Guide(db, [("a", ["A"])], [P("a", 0, "Kept")]);
        var w = new EpgWriter(db, 2);
        await w.BeginAsync(default);
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn,
            "CREATE TRIGGER boom BEFORE INSERT ON programmes_staging WHEN NEW.title = 'bad' BEGIN SELECT RAISE(ABORT, 'boom'); END"));
        await w.AddProgrammeAsync(P("a", 1, "good"), default);

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(async () => await w.AddProgrammeAsync(P("a", 2, "bad"), default));
        await w.AbortAsync();

        Assert.Equal("Kept", await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, "SELECT group_concat(title) FROM programmes")));
        await Guide(db, [("a", ["A"])], [P("a", 3, "After")]); // the single writer is not left inside a transaction or with a live statement
        Assert.Equal("After", await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, "SELECT group_concat(title) FROM programmes")));
    }

    [Fact]
    public async Task ACancelledFlush_RollsBack_AndLeavesTheDatabaseUsable()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        var w = new EpgWriter(db, 1);
        await w.BeginAsync(default);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await w.AddProgrammeAsync(P("a", 0, "x"), cts.Token));
        await w.AbortAsync();

        await Guide(db, [("a", ["A"])], [P("a", 1, "Fine")]);
        Assert.Equal("Fine", await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, "SELECT group_concat(title) FROM programmes")));
    }

    [Fact]
    public async Task Begin_DropsAProgrammesOldLeftByACrashedImport()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "CREATE TABLE programmes_old(x INTEGER)"));

        await new EpgWriter(db).BeginAsync(default);

        Assert.Equal(0L, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name = 'programmes_old'")));
    }

    [Fact]
    public async Task Abort_LeavesTheLiveGuide()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await Guide(db, [("a", ["A"])], [P("a", 0, "Kept")]);

        var w = new EpgWriter(db, 1);
        await w.BeginAsync(default);
        await w.AddProgrammeAsync(P("a", 1, "Lost"), default);
        await w.AbortAsync();

        Assert.Equal("Kept", await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, "SELECT group_concat(title) FROM programmes")));
        Assert.Equal(0, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%staging%'")));
    }

    [Fact]
    public async Task AcceptSet_ByIdOrByAnyNameKey()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)], [Live("k1", "x", epgId: "CNN.us"), Live("k2", "DE: ZDF HD", sort: 1)]);

        var accept = await EpgMap.LoadAcceptSetAsync(db, default);

        Assert.True(accept.Accepts(new XmltvChannel("cnn.us", ["Whatever"])));
        Assert.True(accept.Accepts(new XmltvChannel("zdf.de", ["ZDF"])));
        Assert.False(accept.Accepts(new XmltvChannel("arte.fr", ["Arte"])));
        Assert.True(accept.WantsId("CNN.US"));
    }
}
