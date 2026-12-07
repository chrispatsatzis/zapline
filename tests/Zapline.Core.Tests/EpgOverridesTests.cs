using Microsoft.Data.Sqlite;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class EpgOverridesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 20, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// Three channels; a guide with "one" (automatic match for ch1), "two" (no programmes) and "three" (automatic match for
    /// ch3, named "Three" so the name rule finds it).
    /// </summary>
    private static async Task<ProfileDatabase> Seed(TempDir dir)
    {
        var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)],
            [CatalogWriterTests.Ch("ch1", "c", 1, "One"), CatalogWriterTests.Ch("ch2", "c", 2, "Second"), CatalogWriterTests.Ch("ch3", "c", 3, "Three")]);
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, $"""
            INSERT INTO epg_channels(xmltv_id, display_name, normalized_name, programme_count) VALUES
              ('one', 'One', '{EpgNames.Normalize("One")}', 2), ('two', 'Two HD', '{EpgNames.Normalize("Two HD")}', 0),
              ('three', 'Three', '{EpgNames.Normalize("Three")}', 1);
            INSERT INTO epg_channel_names(normalized_name, xmltv_id) VALUES ('one', 'one'), ('twohd', 'two'), ('three', 'three');
            INSERT INTO programmes(xmltv_id, start_utc, end_utc, title) VALUES
              ('one', {Now.AddMinutes(-30).ToUnixTimeSeconds()}, {Now.AddMinutes(30).ToUnixTimeSeconds()}, 'One News'),
              ('three', {Now.AddMinutes(-10).ToUnixTimeSeconds()}, {Now.AddMinutes(50).ToUnixTimeSeconds()}, 'Three Film');
            """), CancellationToken.None);
        await EpgMap.RecomputeAsync(db, null, CancellationToken.None);
        return db;
    }

    private static Task<string?> Mapped(ProfileDatabase db, string key) =>
        db.ReadAsync(conn => MigrationsTests.Scalar<string?>(conn, $"SELECT xmltv_id FROM channel_epg_map WHERE channel_key = '{key}'"), CancellationToken.None);

    [Fact]
    public async Task Set_ReplacesTheMatchAtOnce_NoGuideRemovesIt_ClearReturnsToAutomatic()
    {
        using var dir = new TempDir();
        using var db = await Seed(dir);
        var overrides = new EpgOverrides(db);
        Assert.Equal("one", await Mapped(db, "ch1"));

        await overrides.SetAsync("ch1", "three", Now, CancellationToken.None);
        Assert.Equal("three", await Mapped(db, "ch1"));
        Assert.Equal(new GuideMatch("ch1", "three", "Three", IsManual: true, HasProgrammes: true), await overrides.GetAsync("ch1", CancellationToken.None));

        await overrides.SetAsync("ch1", null, Now, CancellationToken.None);
        Assert.Null(await Mapped(db, "ch1"));
        Assert.Equal(new GuideMatch("ch1", null, null, IsManual: true, HasProgrammes: false), await overrides.GetAsync("ch1", CancellationToken.None));

        await overrides.ClearAsync("ch1", CancellationToken.None);
        Assert.Equal("one", await Mapped(db, "ch1"));
        Assert.False((await overrides.GetAsync("ch1", CancellationToken.None)).IsManual);
    }

    [Fact]
    public async Task Overrides_SurviveRecomputesAndCatalogSwaps_MissingIdsFallBack()
    {
        using var dir = new TempDir();
        using var db = await Seed(dir);
        var overrides = new EpgOverrides(db);
        await overrides.SetAsync("ch2", "two", Now, CancellationToken.None);
        await overrides.SetAsync("ch3", "gone", Now, CancellationToken.None); // not in the guide

        await CatalogWriterTests.Import(db, [new CategoryRecord("c", "C", 0)],
            [CatalogWriterTests.Ch("ch1", "c", 1, "One"), CatalogWriterTests.Ch("ch2", "c", 2, "Second"), CatalogWriterTests.Ch("ch3", "c", 3, "Three")]);
        await EpgMap.RecomputeAsync(db, null, CancellationToken.None);

        Assert.Equal("two", await Mapped(db, "ch2"));
        Assert.Equal("three", await Mapped(db, "ch3")); // automatic, while "gone" is missing
        var kept = await overrides.GetAsync("ch3", CancellationToken.None);
        Assert.True(kept.IsManual);
        Assert.True(kept.ChoiceMissing); // review M7: the shown match is the automatic one, not the choice
        Assert.False((await overrides.GetAsync("ch2", CancellationToken.None)).ChoiceMissing);
    }

    [Fact]
    public async Task Search_AQueryOfOnlyNoiseWords_FallsBackToTheDisplayName()
    {
        using var dir = new TempDir();
        using var db = await Seed(dir);
        var found = await new EpgOverrides(db).SearchGuideChannelsAsync("HD", Now, 50, CancellationToken.None);

        Assert.Equal(["two"], found.Select(c => c.XmltvId));
    }

    [Fact]
    public async Task OverrideIds_JoinTheAcceptSet()
    {
        using var dir = new TempDir();
        using var db = await Seed(dir);
        await new EpgOverrides(db).SetAsync("ch2", "two", Now, CancellationToken.None);
        var accept = await EpgMap.LoadAcceptSetAsync(db, CancellationToken.None);

        Assert.True(accept.Accepts(new XmltvChannel("two", ["Totally Different Name"])));
    }

    [Fact]
    public async Task Search_ProgrammesFirst_WithNowTitles_AndFoldedTokens()
    {
        using var dir = new TempDir();
        using var db = await Seed(dir);
        var overrides = new EpgOverrides(db);

        var all = await overrides.SearchGuideChannelsAsync("", Now, 50, CancellationToken.None);
        Assert.Equal(["one", "three", "two"], all.Select(c => c.XmltvId));
        Assert.Equal("One News", all[0].NowTitle);

        var hd = await overrides.SearchGuideChannelsAsync("tw H", Now, 50, CancellationToken.None);
        Assert.Equal(["two"], hd.Select(c => c.XmltvId));
        Assert.Empty(await overrides.SearchGuideChannelsAsync("%", Now, 50, CancellationToken.None));
    }

    [Fact]
    public async Task Search_NowTitles_FollowTheGuideTimeOffset()
    {
        using var dir = new TempDir();
        using var db = await Seed(dir);
        var epg = new EpgRepository(db) { Offset = TimeSpan.FromHours(2) };
        var overrides = new EpgOverrides(db, epg);

        // Shown times are stored + 2 h: at the shown "now" the stored programme of two hours ago is on, so "One News" is not.
        var early = await overrides.SearchGuideChannelsAsync("one", Now, 50, CancellationToken.None);
        Assert.Null(early.Single().NowTitle);

        // Two hours later on the shown clock, the stored "now" is the seeded one again.
        var later = await overrides.SearchGuideChannelsAsync("one", Now.AddHours(2), 50, CancellationToken.None);
        Assert.Equal("One News", later.Single().NowTitle);

        // Without the offset (no repository), it is the stored clock.
        var plain = await new EpgOverrides(db).SearchGuideChannelsAsync("one", Now, 50, CancellationToken.None);
        Assert.Equal("One News", plain.Single().NowTitle);
    }

    /// <summary>
    /// I-EpgRace: a pick made while a recompute (after a catalog or guide swap) is between its snapshot read and its publish is
    /// overwritten by the publish, which writes the pre-pick map. The probe holds the writer so the recompute reads first, then
    /// queues the pick behind the recompute's first staging write (SemaphoreSlim waiters are FIFO).
    /// </summary>
    [Fact]
    public async Task PickDuringRecompute_IsNotLostWhenTheRecomputePublishes()
    {
        using var dir = new TempDir();
        using var db = await Seed(dir);
        Assert.Equal("one", await Mapped(db, "ch1"));

        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var blocker = db.WriteAsync(_ =>
        {
            entered.SetResult();
            release.Task.Wait();
        }, CancellationToken.None);
        await entered.Task;

        var recompute = EpgMap.RecomputeAsync(db, null, CancellationToken.None); // reads its snapshot (ch1 -> one), then waits for the writer
        await Task.Delay(500); // probe only: lets the snapshot read finish and the staging write queue first
        var pick = new EpgOverrides(db).SetAsync("ch1", "three", Now, CancellationToken.None);
        release.SetResult();
        await blocker;
        await pick;
        await recompute;

        Assert.Equal("three", await Mapped(db, "ch1")); // fails: "one" (the recompute published its stale snapshot)
    }

    /// <summary>
    /// I-PickerSearch: the picker folds the query with TextFold (keeps "hd", keeps punctuation) but epg_channels.normalized_name
    /// is EpgNames.Normalize (drops "hd"/"fhd"/"1080p", splits "uk:"). Typing the guide name as shown finds nothing.
    /// normalized_name is written here exactly as EpgWriter writes it.
    /// </summary>
    [Theory]
    [InlineData("BBC One HD")]
    [InlineData("UK: BBC One")]
    [InlineData("bbc one hd")]
    public async Task PickerFindsAGuideChannelByTheNameItShows(string query)
    {
        using var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        using var _ = db;
        var shown = "UK: BBC One HD";
        await db.WriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO epg_channels(xmltv_id, display_name, normalized_name, programme_count) VALUES('bbc1', $d, $n, 3)";
            cmd.Parameters.AddWithValue("$d", shown);
            cmd.Parameters.AddWithValue("$n", EpgNames.Normalize(shown));
            cmd.ExecuteNonQuery();
        }, CancellationToken.None);

        var found = await new EpgOverrides(db).SearchGuideChannelsAsync(query, Now, 50, CancellationToken.None);
        Assert.Contains(found, c => c.XmltvId == "bbc1"); // fails for every query: normalized_name is "uk bbc one"
    }
}
