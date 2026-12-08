using System.Xml;
using Zapline.Core.Epg;
using Zapline.Core.Sources;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class XmltvParserTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly long WindowStart = Noon.AddDays(-1).ToUnixTimeSeconds();
    private static readonly long WindowEnd = Noon.AddDays(7).ToUnixTimeSeconds();

    internal sealed class Collect(Func<string, bool>? wants = null) : IXmltvHandler
    {
        public List<XmltvChannel> Channels { get; } = [];

        public List<XmltvProgramme> Programmes { get; } = [];

        public ValueTask OnChannelAsync(XmltvChannel channel, CancellationToken ct)
        {
            Channels.Add(channel);
            return ValueTask.CompletedTask;
        }

        public bool Wants(string channelId) => wants?.Invoke(channelId) ?? true;

        public ValueTask OnProgrammeAsync(XmltvProgramme programme, CancellationToken ct)
        {
            Programmes.Add(programme);
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(Collect Handler, XmltvStats Stats)> Parse(string xml, Func<string, bool>? wants = null)
    {
        var handler = new Collect(wants);
        var stats = new XmltvStats();
        await XmltvParser.ParseAsync(XmltvFixture.Utf8(xml), handler, WindowStart, WindowEnd, stats, default);
        return (handler, stats);
    }

    [Fact]
    public async Task ARootOtherThanTv_IsNotAGuide() =>
        await Assert.ThrowsAsync<NotXmltvException>(() => Parse("<?xml version=\"1.0\"?>\n<rss><channel><title>News</title></channel></rss>\n"));

    [Fact]
    public async Task ChannelsAndProgrammes_WithAllDisplayNames_AndZonesConverted()
    {
        var xml = XmltvFixture.Header
                  + XmltvFixture.Channel("bbc1.uk", "BBC One", "BBC 1")
                  + XmltvFixture.Programme("bbc1.uk", "20261206130000 +0100", "20261206140000 +0100", "News", "The news.")
                  + XmltvFixture.Footer;

        var (h, stats) = await Parse(xml);

        Assert.Equal(["BBC One", "BBC 1"], Assert.Single(h.Channels).DisplayNames);
        var p = Assert.Single(h.Programmes);
        Assert.Equal(("bbc1.uk", Noon.ToUnixTimeSeconds(), Noon.AddHours(1).ToUnixTimeSeconds(), "News", "The news."),
            (p.ChannelId, p.Start, p.End, p.Title, p.Description));
        Assert.Equal((1, 1, 0), (stats.Channels, stats.Programmes, stats.Skipped));
    }

    [Fact]
    public async Task UnwantedChannels_AreCountedNotDelivered()
    {
        var xml = XmltvFixture.Header
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon), XmltvFixture.Stamp(Noon.AddHours(1)), "A")
                  + XmltvFixture.Programme("b", XmltvFixture.Stamp(Noon), XmltvFixture.Stamp(Noon.AddHours(1)), "B")
                  + XmltvFixture.Footer;

        var (h, stats) = await Parse(xml, id => id == "a");

        Assert.Equal(["A"], h.Programmes.Select(p => p.Title));
        Assert.Equal(1, stats.NotWanted);
    }

    [Fact]
    public async Task OutsideTheRetentionWindow_IsDropped()
    {
        var xml = XmltvFixture.Header
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon.AddDays(-3)), XmltvFixture.Stamp(Noon.AddDays(-3).AddHours(1)), "Old")
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon.AddDays(-1).AddMinutes(-30)), XmltvFixture.Stamp(Noon.AddDays(-1).AddMinutes(30)), "Edge")
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon.AddDays(8)), XmltvFixture.Stamp(Noon.AddDays(8).AddHours(1)), "Far")
                  + XmltvFixture.Footer;

        var (h, stats) = await Parse(xml);

        Assert.Equal(["Edge"], h.Programmes.Select(p => p.Title));
        Assert.Equal(2, stats.OutsideWindow);
    }

    [Fact]
    public async Task Malformed_IsSkippedAndCounted()
    {
        var ok = XmltvFixture.Stamp(Noon);
        var xml = XmltvFixture.Header
                  + XmltvFixture.Programme("a", "garbage", ok, "Bad start")
                  + XmltvFixture.Programme("a", ok, "garbage", "Bad stop")
                  + XmltvFixture.Programme("a", ok, XmltvFixture.Stamp(Noon.AddHours(-1)), "Ends before it starts")
                  + XmltvFixture.Programme("a", ok, XmltvFixture.Stamp(Noon.AddHours(1)), null)
                  + XmltvFixture.Programme("", ok, XmltvFixture.Stamp(Noon.AddHours(1)), "No channel")
                  + XmltvFixture.Programme("a", ok, XmltvFixture.Stamp(Noon.AddHours(1)), "Good")
                  + XmltvFixture.Footer;

        var (h, stats) = await Parse(xml);

        Assert.Equal(["Good"], h.Programmes.Select(p => p.Title));
        Assert.Equal(5, stats.Skipped);
    }

    [Fact]
    public async Task MissingStop_TakesTheNextStartOnTheSameChannel_TheLastOneIsSkipped()
    {
        var xml = XmltvFixture.Header
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon), null, "First")
                  + XmltvFixture.Programme("b", XmltvFixture.Stamp(Noon), XmltvFixture.Stamp(Noon.AddHours(2)), "Other channel")
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon.AddMinutes(45)), null, "Second")
                  + XmltvFixture.Footer;

        var (h, stats) = await Parse(xml);

        var first = h.Programmes.Single(p => p.Title == "First");
        Assert.Equal(Noon.AddMinutes(45).ToUnixTimeSeconds(), first.End);
        Assert.DoesNotContain(h.Programmes, p => p.Title == "Second");
        Assert.Equal(1, stats.Skipped);
    }

    [Fact]
    public async Task EmptyStop_IsAMissingStop()
    {
        var xml = XmltvFixture.Header
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon), "", "First")
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon.AddMinutes(30)), XmltvFixture.Stamp(Noon.AddHours(1)), "Second")
                  + XmltvFixture.Footer;

        var (h, stats) = await Parse(xml);

        Assert.Equal(Noon.AddMinutes(30).ToUnixTimeSeconds(), h.Programmes.Single(p => p.Title == "First").End);
        Assert.Equal(0, stats.Skipped);
    }

    [Fact]
    public async Task HugeTexts_AreCapped_FromTheirLeadingEdge_WhateverTheirNodeKinds()
    {
        var huge = new string('x', 8_000_000);
        var xml = XmltvFixture.Header
                  + "<channel id=\"a\"><display-name>   Das Erste  </display-name><display-name>" + huge + "</display-name></channel>\n"
                  + "<programme start=\"" + XmltvFixture.Stamp(Noon) + "\" stop=\"" + XmltvFixture.Stamp(Noon.AddHours(1)) + "\" channel=\"a\">"
                  + "<title>  A &amp; <![CDATA[B]]> <sub>ignored</sub>C  </title><desc>   " + huge + "</desc></programme>\n"
                  + XmltvFixture.Footer;

        var (h, _) = await Parse(xml);

        var p = Assert.Single(h.Programmes);
        Assert.Equal("A & BC", p.Title); // the whitespace-only node before <sub> is dropped by IgnoreWhitespace
        Assert.Equal(XmltvParser.MaxDescription, p.Description!.Length);
        Assert.All(p.Description, c => Assert.Equal('x', c));
        var channel = Assert.Single(h.Channels);
        Assert.Equal("Das Erste", channel.DisplayNames[0]);
        Assert.Equal(XmltvParser.MaxTitle, channel.DisplayNames[1].Length);
    }

    [Fact]
    public async Task LongTexts_AreCapped()
    {
        var xml = XmltvFixture.Header
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon), XmltvFixture.Stamp(Noon.AddHours(1)), new string('t', 1000), new string('d', 5000))
                  + XmltvFixture.Footer;

        var p = Assert.Single((await Parse(xml)).Handler.Programmes);

        Assert.Equal((XmltvParser.MaxTitle, XmltvParser.MaxDescription), (p.Title.Length, p.Description!.Length));
    }

    [Fact]
    public async Task Texts_SplitAcrossReadChunks_KeepEveryCharacter_AndTrimOnlyTheEnds()
    {
        // The reader hands text over in 1024-char chunks: put whitespace, an entity and a CDATA section across those boundaries.
        var lead = new string(' ', 1500);
        var body = new string('a', 1020) + "&amp;" + new string('b', 1020) + "<![CDATA[" + new string('c', 1100) + "]]>" + new string('d', 30);
        var trail = new string(' ', 1500);
        var xml = XmltvFixture.Header
                  + "<programme start=\"" + XmltvFixture.Stamp(Noon) + "\" stop=\"" + XmltvFixture.Stamp(Noon.AddHours(1)) + "\" channel=\"a\">"
                  + "<title>" + lead + "T" + trail + "</title><desc>" + lead + body + trail + "</desc></programme>\n"
                  + XmltvFixture.Footer;

        var p = Assert.Single((await Parse(xml)).Handler.Programmes);

        Assert.Equal("T", p.Title);
        Assert.Equal(2000, p.Description!.Length); // capped (the full text is 3171 chars)
        Assert.StartsWith(new string('a', 1020) + "&" + new string('b', 979), p.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALongTextDoesNotLeakIntoTheNextOne_WhenTheBuilderIsReused()
    {
        var xml = XmltvFixture.Header
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon), XmltvFixture.Stamp(Noon.AddHours(1)), new string('t', 1000), new string('d', 5000))
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon.AddHours(1)), XmltvFixture.Stamp(Noon.AddHours(2)), "Short", "  tiny  ")
                  + XmltvFixture.Programme("a", XmltvFixture.Stamp(Noon.AddHours(2)), XmltvFixture.Stamp(Noon.AddHours(3)), "Other", "")
                  + XmltvFixture.Footer;

        var (h, _) = await Parse(xml);

        Assert.Equal(3, h.Programmes.Count);
        Assert.Equal(("Short", "tiny"), (h.Programmes[1].Title, h.Programmes[1].Description));
        Assert.Equal(("Other", null), (h.Programmes[2].Title, h.Programmes[2].Description));
    }

    [Fact]
    public async Task CutOffDocument_DeliversWhatCameBefore_ThenThrows()
    {
        var xml = XmltvFixture.Generate(3, Noon, 10);
        var cut = xml[..(xml.Length * 2 / 3)];
        var handler = new Collect();
        var stats = new XmltvStats();

        await Assert.ThrowsAsync<XmlException>(() =>
            XmltvParser.ParseAsync(XmltvFixture.Utf8(cut), handler, WindowStart, WindowEnd, stats, default));

        Assert.Equal(3, handler.Channels.Count);
        Assert.InRange(handler.Programmes.Count, 10, 29);
        Assert.Equal(handler.Programmes.Count, stats.Programmes);
    }

    [Fact]
    public async Task Gzip_FromAFile()
    {
        using var dir = new TempDir();
        var path = dir.File("guide.xml.gz");
        await File.WriteAllBytesAsync(path, XmltvFixture.Gzip(XmltvFixture.Generate(2, Noon, 3)));
        using var opened = await SourceStreams.OpenFileAsync(path, default);
        var handler = new Collect();

        await XmltvParser.ParseAsync(opened.Stream, handler, WindowStart, WindowEnd, new XmltvStats(), default);

        Assert.Equal(6, handler.Programmes.Count);
    }

    [Theory]
    [InlineData("ISO-8859-2")]
    [InlineData("windows-1250")]
    public async Task LegacyEightBitEncodings_Parse(string encoding)
    {
        // 0xF5 is "ő" in both code pages. The bytes are built by hand so the test does not register the provider itself.
        var head = System.Text.Encoding.ASCII.GetBytes($"<?xml version=\"1.0\" encoding=\"{encoding}\"?>\n<tv><channel id=\"m1\"><display-name>M1</display-name></channel>"
            + "<programme start=\"20261206120000 +0000\" stop=\"20261206130000 +0000\" channel=\"m1\"><title>H");
        var tail = System.Text.Encoding.ASCII.GetBytes("r</title></programme></tv>");
        var bytes = head.Append((byte)0xF5).Concat(tail).ToArray();
        var handler = new Collect();

        await XmltvParser.ParseAsync(new MemoryStream(bytes), handler, WindowStart, WindowEnd, new XmltvStats(), default);

        Assert.Equal("H\u0151r", Assert.Single(handler.Programmes).Title);
    }
}
