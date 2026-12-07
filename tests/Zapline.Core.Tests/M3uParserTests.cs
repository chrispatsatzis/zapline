using System.Text;
using Zapline.Core.Sources.M3u;

namespace Zapline.Core.Tests;

public sealed class M3uParserTests
{
    private static async Task<(List<M3uEntry> Entries, M3uParseStats Stats)> Parse(string text, bool bom = false)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bom)
        {
            bytes = [.. Encoding.UTF8.GetPreamble(), .. bytes];
        }

        var stats = new M3uParseStats();
        var list = new List<M3uEntry>();
        await foreach (var e in M3uParser.ParseAsync(new MemoryStream(bytes), stats, CancellationToken.None))
        {
            list.Add(e);
        }

        return (list, stats);
    }

    [Fact]
    public async Task Attributes_QuotedAndUnquoted_AndNameAfterFirstTopLevelComma()
    {
        var (entries, _) = await Parse(
            "#EXTM3U\n#EXTINF:-1 tvg-id=bbc1.uk tvg-chno=\"101\" tvg-logo=\"http://l/a,b.png\" group-title=\"UK, News\",BBC One, London\nhttp://h/1.ts\n");

        var e = Assert.Single(entries);
        Assert.Equal("bbc1.uk", e.TvgId);
        Assert.Equal("101", e.TvgChno);
        Assert.Equal("http://l/a,b.png", e.TvgLogo);
        Assert.Equal("UK, News", e.GroupTitle);
        Assert.Equal("BBC One, London", e.Name);
        Assert.Equal("http://h/1.ts", e.Url);
    }

    [Fact]
    public async Task Bom_Crlf_AndMissingHeader_AreAccepted()
    {
        var (entries, stats) = await Parse("#EXTINF:-1,One\r\nhttp://h/1.ts\r\n#EXTINF:-1,Two\r\nhttp://h/2.ts\r\n", bom: true);

        Assert.Equal(["One", "Two"], entries.Select(e => e.Name));
        Assert.True(stats.LooksLikeM3u);
    }

    [Fact]
    public async Task ExtVlcOpt_AndExtGrp_AttachToNextUrl()
    {
        var (entries, _) = await Parse(
            "#EXTM3U\n#EXTINF:-1,A\n#EXTGRP:Sports\n#EXTVLCOPT:http-user-agent=Foo/1\n#EXTVLCOPT:http-referrer=http://ref/\nhttp://h/a.ts\n#EXTINF:-1,B\nhttp://h/b.ts\n");

        Assert.Equal("Sports", entries[0].ExtGrp);
        Assert.Equal("Foo/1", entries[0].UserAgent);
        Assert.Equal("http://ref/", entries[0].Referrer);
        Assert.Null(entries[1].ExtGrp);
        Assert.Null(entries[1].UserAgent);
    }

    [Fact]
    public async Task BadLines_AreSkippedAndCounted()
    {
        var (entries, stats) = await Parse(
            "#EXTM3U\n#EXTINF:-1,Orphan\n#EXTINF:-1,Good\nhttp://h/g.ts\ngarbage line\n#EXTINF:broken\nnot a url\n#EXTINF:-1,Last\nrtmp://h/last\n");

        Assert.Equal(["Good", "Last"], entries.Select(e => e.Name));
        Assert.Equal(4, stats.Skipped); // orphan #EXTINF, garbage line, malformed #EXTINF, "not a url"
    }

    [Fact]
    public async Task BareUrl_WithoutExtinf_UsesUrlAsName()
    {
        var (entries, _) = await Parse("#EXTM3U\nhttp://h/x/stream.m3u8\n");

        Assert.Equal("stream.m3u8", Assert.Single(entries).Name);
    }

    [Fact]
    public async Task Html_IsNotM3u()
    {
        var (entries, stats) = await Parse("<html><body>Login</body></html>\n");

        Assert.Empty(entries);
        Assert.False(stats.LooksLikeM3u);
    }

    [Fact]
    public async Task EmptyNameAfterComma_FallsBackToTvgName()
    {
        var (entries, _) = await Parse("#EXTM3U\n#EXTINF:-1 tvg-name=\"Fallback\",\nhttp://h/1.ts\n");

        Assert.Equal("Fallback", Assert.Single(entries).Name);
    }

    [Fact]
    public async Task UnicodeNames_AreKept()
    {
        var (entries, _) = await Parse("#EXTM3U\n#EXTINF:-1 group-title=\"UK| PRIME ᴿᴬᵂ\",#### PRIME ᴿᴬᵂ ⁶⁰ᶠᵖˢ #####\nhttp://h/1.ts\n");

        Assert.Equal("#### PRIME ᴿᴬᵂ ⁶⁰ᶠᵖˢ #####", entries[0].Name);
        Assert.Equal("UK| PRIME ᴿᴬᵂ", entries[0].GroupTitle);
    }

    [Fact]
    public async Task NameKeepsCommasAfterTheFirstComma()
    {
        var (entries, _) = await Parse("#EXTM3U\n#EXTINF:-1 tvg-id=\"x\",Foo, Bar\nhttp://h/1.ts\n");

        Assert.Equal("Foo, Bar", Assert.Single(entries).Name);
    }

    [Fact]
    public async Task NameWithStrayQuote_IsKept()
    {
        var (entries, stats) = await Parse("#EXTM3U\n#EXTINF:-1 group-title=\"G\",Say \"Hi, there\nhttp://h/1.ts\n#EXTINF:-1,Next\nhttp://h/2.ts\n");

        Assert.Equal(["Say \"Hi, there", "Next"], entries.Select(e => e.Name));
        Assert.Equal("G", entries[0].GroupTitle);
        Assert.Equal(0, stats.Skipped);
    }

    [Fact]
    public async Task ExtVlcOptBeforeExtinf_CarriesOver()
    {
        var (entries, _) = await Parse(
            "#EXTM3U\n#EXTVLCOPT:http-user-agent=Foo/1\n#EXTVLCOPT:http-referrer=http://ref/\n#EXTINF:-1,A\nhttp://h/a.ts\n#EXTINF:-1,B\nhttp://h/b.ts\n");

        Assert.Equal("Foo/1", entries[0].UserAgent);
        Assert.Equal("http://ref/", entries[0].Referrer);
        Assert.Null(entries[1].UserAgent);
        Assert.Null(entries[1].Referrer);
    }

    [Theory]
    [InlineData("#EXTM3U url-tvg=\"http://g.example/a.xml.gz,http://g.example/b.xml\"", "http://g.example/a.xml.gz")]
    [InlineData("#EXTM3U x-tvg-url=\"http://g.example/x.xml\" tvg-shift=0", "http://g.example/x.xml")]
    [InlineData("#EXTM3U url-tvg=http://g.example/u.xml", "http://g.example/u.xml")]
    [InlineData("#EXTM3U", null)]
    public async Task Header_GuideAddress(string header, string? expected)
    {
        var stats = new M3uParseStats();
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(header + "\n#EXTINF:-1,A\nhttp://h/a.ts\n"));
        await foreach (var _ in M3uParser.ParseAsync(stream, stats, default))
        {
        }

        Assert.Equal(expected, stats.TvgUrl);
    }
}
