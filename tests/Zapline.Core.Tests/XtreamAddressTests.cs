using Zapline.Core.Sources.Xtream;

namespace Zapline.Core.Tests;

public sealed class XtreamAddressTests
{
    [Theory]
    [InlineData("example.com:8080", "http://example.com:8080")]
    [InlineData("  h.tv  ", "http://h.tv")]
    [InlineData("https://Example.com/", "https://example.com")]
    [InlineData("http://h:80", "http://h")]
    [InlineData("http://h/panel/", "http://h/panel")]
    [InlineData("HTTP://H.TV:2095/", "http://h.tv:2095")]
    public void Server_IsNormalized(string input, string server)
    {
        Assert.True(XtreamAddress.TryParse(input, out var a));
        Assert.Equal(server, a!.Server);
        Assert.Null(a.Username);
    }

    [Theory]
    [InlineData("http://h:8080/get.php?username=u1&password=p1&type=m3u_plus&output=ts", "http://h:8080", "u1", "p1")]
    [InlineData("http://h/player_api.php?username=a%40b&password=x%2By", "http://h", "a@b", "x+y")]
    [InlineData("http://h:8080/live/u2/p2/123.ts", "http://h:8080", "u2", "p2")]
    [InlineData("http://h:8080/u3/p3/77", "http://h:8080", "u3", "p3")]
    [InlineData("h:8080/panel/get.php?username=u4&password=p4", "http://h:8080/panel", "u4", "p4")]
    public void PastedFullUrls_YieldCredentials(string input, string server, string user, string pass)
    {
        Assert.True(XtreamAddress.TryParse(input, out var a));
        Assert.Equal((server, user, pass), (a!.Server, a.Username, a.Password));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url ::")]
    [InlineData("ftp://h")]
    public void Garbage_IsRejected(string input) => Assert.False(XtreamAddress.TryParse(input, out _));

    [Theory]
    [InlineData("http://h:8080/get.php?username=u&password=p&type=m3u_plus", true)]
    [InlineData("http://h/get.php?username=u", false)]
    [InlineData("http://h/list.m3u", false)]
    public void PlaylistUrlDetection(string url, bool expected) => Assert.Equal(expected, XtreamAddress.IsXtreamPlaylistUrl(url));

    [Theory]
    [InlineData("http://h:8080/panel/u5/p5/77", "http://h:8080/panel", "u5", "p5")]
    [InlineData("http://u6:p6@h:8080", "http://h:8080", "u6", "p6")]
    [InlineData("http://u%407:p%2F7@h/panel", "http://h/panel", "u@7", "p/7")]
    public void PathPrefixedShortForm_AndUserInfo_YieldCredentials(string input, string server, string user, string pass)
    {
        Assert.True(XtreamAddress.TryParse(input, out var a));
        Assert.Equal((server, user, pass), (a!.Server, a.Username, a.Password));
    }

    [Theory]
    [InlineData("h.tv\t8080")]
    [InlineData("http://h\r\n.tv")]
    [InlineData("http://h.tv/a\tb")]
    public void InnerTabsAndNewlines_AreRejected(string input) => Assert.False(XtreamAddress.TryParse(input, out _));
}
