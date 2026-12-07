using Zapline.Core.Sources.M3u;

namespace Zapline.Core.Tests;

public sealed class ItemKeysTests
{
    [Fact]
    public void TvgId_KeyIsIdAndName() => Assert.Equal("bbc1.uk|BBC One", ItemKeys.LiveKey("bbc1.uk", "BBC One", "http://h/1.ts"));

    [Fact]
    public void NoTvgId_KeyIsUrlHash() => Assert.StartsWith("u:", ItemKeys.LiveKey(null, "X", "http://h/1.ts"));

    [Fact]
    public void RotatingTokens_SameKey() =>
        Assert.Equal(ItemKeys.LiveKey("", "X", "http://h/a/1.m3u8?token=111"), ItemKeys.LiveKey("", "X", "http://h/a/1.m3u8?token=222"));

    [Fact]
    public void ChangedCredentials_InXtreamPath_SameKey() =>
        Assert.Equal(ItemKeys.LiveKey(null, "X", "http://h:8080/live/alice/pw1/123.ts"),
                     ItemKeys.LiveKey(null, "X", "http://h:8080/live/bob/pw2/123.m3u8"));

    [Fact]
    public void ChangedCredentials_ShortXtreamPath_SameKey() =>
        Assert.Equal(ItemKeys.LiveKey(null, "X", "http://h/alice/pw1/77"), ItemKeys.LiveKey(null, "X", "http://h/bob/pw2/77"));

    [Fact]
    public void UserInfo_IsIgnored() =>
        Assert.Equal(ItemKeys.LiveKey(null, "X", "http://a:b@h/s/1.ts"), ItemKeys.LiveKey(null, "X", "http://h/s/1.ts"));

    [Fact]
    public void DifferentStreams_DifferentKeys() =>
        Assert.NotEqual(ItemKeys.LiveKey(null, "X", "http://h/live/u/p/1.ts"), ItemKeys.LiveKey(null, "X", "http://h/live/u/p/2.ts"));

    [Fact]
    public void QueryDistinguishedPlaylist_DifferentKeys() =>
        Assert.NotEqual(ItemKeys.LiveKey(null, "X", "http://h/play.php?id=5"), ItemKeys.LiveKey(null, "X", "http://h/play.php?id=6"));

    [Fact]
    public void QueryParams_AreOrderInsensitive_AndSecretsAreDropped() =>
        Assert.Equal(ItemKeys.LiveKey(null, "X", "http://h/play.php?id=5&c=2&Token=1&username=a&password=b&auth=x&expires=9&sig=s&e=1&st=2"),
                     ItemKeys.LiveKey(null, "X", "http://h/play.php?c=2&id=5&token=77&password=zz"));

    [Fact]
    public void Deduper_AppendsGroupThenIndex()
    {
        var d = new KeyDeduper();
        Assert.Equal("k", d.Unique("k", "G1"));
        Assert.Equal("k|G1", d.Unique("k", "G1"));
        Assert.Equal("k|G1#2", d.Unique("k", "G1"));
        Assert.Equal("k|G2", d.Unique("k", "G2"));
    }

    [Theory]
    [InlineData("http://h/movie/u/p/5.mkv", true)]
    [InlineData("http://h/series/u/p/9.mp4", true)]
    [InlineData("http://h/live/u/p/1.ts", false)]
    [InlineData("http://h/moviestar/1.ts", false)]
    public void Vod_IsDetectedByXtreamPath(string url, bool vod) => Assert.Equal(vod, ItemKeys.IsVod(url));

    [Theory]
    [InlineData("http://h/movie/u/p/5.MKV", "mkv")]
    [InlineData("http://h/movie/u/p/5.mp4?token=x", "mp4")]
    [InlineData("http://h/movie/u/p/5", null)]
    [InlineData("http://h/play.php?id=5", null)]
    [InlineData("http://h/movie/u/p/5.m2ts", "m2ts")]
    public void Container_FromThePath(string url, string? ext) => Assert.Equal(ext, ItemKeys.ContainerOf(url));

    [Theory]
    [InlineData("Heat (1995)", 1995)]
    [InlineData("Up [2009] HD", 2009)]
    [InlineData("2012", null)]
    [InlineData("Blade Runner 2049", null)]
    public void Year_FromTheName(string name, int? year) => Assert.Equal(year, ItemKeys.YearOf(name));

    [Fact]
    public void MovieKey_IgnoresTheAccount() =>
        Assert.Equal(ItemKeys.MovieKey("http://h/movie/a/b/5.mkv"), ItemKeys.MovieKey("http://h/movie/c/d/5.mkv"));
}
