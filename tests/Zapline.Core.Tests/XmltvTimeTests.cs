using Zapline.Core.Epg;

namespace Zapline.Core.Tests;

public sealed class XmltvTimeTests
{
    private static readonly long Noon = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    [Theory]
    [InlineData("20261206120000 +0000", 0)]
    [InlineData("20261206120000", 0)]
    [InlineData("202612061200", 0)]
    [InlineData("20261206120000Z", 0)]
    [InlineData("20261206130000 +0100", 0)]
    [InlineData("20261206130000 +01:00", 0)]
    [InlineData("20261206140000 +02", 0)]
    [InlineData("20261206070000 -0500", 0)]
    [InlineData("20261206120000 UTC", 0)]
    [InlineData("20261206120000 GMT", 0)]
    [InlineData("20261206130000 BST", 0)]
    [InlineData("20261206130000 CET", 0)]
    [InlineData("20261206140000 cest", 0)]
    [InlineData("20261206040000 PST", 0)]
    [InlineData("20261206120530 +0000", 330)]
    [InlineData("  20261206120000 +0000  ", 0)]
    [InlineData("20261206120000.123 +0000", 0)]
    [InlineData("20261206120530.5", 330)]
    [InlineData("20261206130000.000 +0100", 0)]
    public void Parses(string text, long secondsAfterNoon)
    {
        Assert.True(XmltvTime.TryParse(text, out var t));
        Assert.Equal(Noon + secondsAfterNoon, t);
    }

    [Theory]
    [InlineData("")]
    [InlineData("20261206120000. +0000")]
    [InlineData("2026120612")]
    [InlineData("2026120612000")]
    [InlineData("20261306120000 +0000")]
    [InlineData("20260230120000")]
    [InlineData("20261206250000")]
    [InlineData("20261206120000 +1500")]
    [InlineData("20261206120000 XYZ")]
    [InlineData("20261206120000 +01x0")]
    [InlineData("abcdefghijklmn")]
    public void Rejects(string text) => Assert.False(XmltvTime.TryParse(text, out _));
}
