using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>Real playlists label channels with superscripts and small capitals; the fold makes them searchable.</summary>
public sealed class TextFoldTests
{
    [Theory]
    [InlineData("DE: APPLE+ CRIME 1 ᵁᴴᴰ ³⁸⁴⁰ᴾ", "de: apple+ crime 1 uhd 3840p")]
    [InlineData("UK| SPORT ʰᵉᵛᶜ", "uk| sport hevc")]
    [InlineData("ᴴᴰ/ᴿᴬᵂ", "hd/raw")]
    [InlineData("ⱽᴵᴾ", "vip")]
    [InlineData("ᴀʙᴄᴅᴇꜰɢʜɪᴊᴋʟᴍɴᴏᴘꞯʀꜱᴛᴜᴠᴡxʏᴢ", "abcdefghijklmnopqrstuvwxyz")] // small capitals have no decomposition: explicit map
    [InlineData("ꜱᴘᴏʀᴛ ʜᴅ", "sport hd")]
    [InlineData("ﬁlm ① ｆｕｌｌ", "film 1 full")] // ligatures, circled digits, full-width forms
    [InlineData("Ελληνικά ÉCOLE Ñu", "ελληνικα ecole nu")] // the old behaviour is unchanged
    public void Fold_MakesDecoratedLabelsSearchable(string input, string expected) => Assert.Equal(expected, TextFold.Fold(input));

    [Fact]
    public void Fold_IsIdempotent_AndSameForQueryAndName()
    {
        var name = "BBC One ᴴᴰ ⁴ᴷ";

        var once = TextFold.Fold(name);

        Assert.Equal(once, TextFold.Fold(once));
        Assert.Equal(TextFold.Fold("4k"), TextFold.Fold("⁴ᴷ"));
    }

    private static async Task<(TempDir Dir, ProfileDatabase Db, CatalogRepository Repo)> Seed()
    {
        var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("uhd", "UHD", 0)],
        [
            CatalogWriterTests.Ch("apple", "uhd", 0, "DE: APPLE+ CRIME 1 ᵁᴴᴰ ³⁸⁴⁰ᴾ"),
            CatalogWriterTests.Ch("sport", "uhd", 1, "UK| SPORT ʰᵉᵛᶜ"),
            CatalogWriterTests.Ch("plain", "uhd", 2, "BBC One"),
        ]);
        return (dir, db, new CatalogRepository(db));
    }

    [Theory]
    [InlineData("3840", "apple")]
    [InlineData("uhd", "apple")]
    [InlineData("ᵁᴴᴰ", "apple")] // typing the decorated form finds it too
    [InlineData("hevc", "sport")]
    [InlineData("HEVC", "sport")]
    public async Task Filter_FindsDecoratedLabels(string query, string expected)
    {
        var (dir, _, repo) = await Seed();
        using var _d = dir;

        Assert.Equal([expected], (await repo.GetPageAsync(ChannelQuery.All.WithFilter(query), 0, 10, default)).Select(c => c.Key));
    }

    // ----- catalogs imported before the fold changed ------------------------------------------------------------

    [Fact]
    public async Task Open_RefoldsAnOldCatalogOnce()
    {
        using var dir = new TempDir();
        var path = dir.File("old.db");
        var db = new ProfileDatabase(path);
        await db.InitializeAsync();
        await CatalogWriterTests.Import(db, [new("c", "C", 0)],
            [CatalogWriterTests.Ch("a", "c", 0, "DE: APPLE+ CRIME 1 ᵁᴴᴰ ³⁸⁴⁰ᴾ"), CatalogWriterTests.Ch("b", "c", 1, "Plain")]);
        // Make it look like it was imported by the previous version: old-style names and no fold version recorded.
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn,
            "UPDATE channels SET search_name = 'de: apple+ crime 1 ᵁᴴᴰ ³⁸⁴⁰ᴾ' WHERE key='a'; DELETE FROM sync_state WHERE name='fold_version';"));
        db.Dispose();

        db = new ProfileDatabase(path);
        await db.InitializeAsync();
        var repo = new CatalogRepository(db);

        Assert.Equal(["a"], (await repo.GetPageAsync(ChannelQuery.All.WithFilter("3840"), 0, 10, default)).Select(c => c.Key));
        Assert.Equal(TextFold.Version, await repo.GetStateAsync("fold_version", default));

        // Recorded: a later open doesn't walk the table again.
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "UPDATE channels SET search_name = 'marker' WHERE key='b'"));
        db.Dispose();
        db = new ProfileDatabase(path);
        await db.InitializeAsync();
        Assert.Equal("marker", await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, "SELECT search_name FROM channels WHERE key='b'")));
        db.Dispose();
    }

    [Fact]
    public async Task Open_OfANewDatabase_RecordsTheFoldVersion()
    {
        using var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);

        Assert.Equal(TextFold.Version, await new CatalogRepository(db).GetStateAsync("fold_version", default));
        db.Dispose();
    }

    [Fact]
    [Trait("Category", "Timing")]
    public async Task Refold_BigCatalog_StaysFast()
    {
        using var dir = new TempDir();
        var path = dir.File("big.db");
        var db = new ProfileDatabase(path);
        await db.InitializeAsync();
        await CatalogWriterTests.Import(db, [new("c", "C", 0)],
            Enumerable.Range(0, 25_576).Select(i => CatalogWriterTests.Ch("k" + i, "c", i, $"Channel {i} ᴴᴰ ³⁸⁴⁰ᴾ")));
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "DELETE FROM sync_state WHERE name='fold_version'; UPDATE channels SET search_name = 'old'"));
        db.Dispose();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        db = new ProfileDatabase(path);
        await db.InitializeAsync();
        sw.Stop();

        Assert.Equal(25_576, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, "SELECT COUNT(*) FROM channels WHERE search_name LIKE '%3840p'")));
        Assert.True(sw.ElapsedMilliseconds < 3000, $"refold took {sw.ElapsedMilliseconds} ms");
        db.Dispose();
    }
}
