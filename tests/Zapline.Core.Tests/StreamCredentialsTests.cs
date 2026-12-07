using Zapline.Core.Models;
using Zapline.Core.Sources;

namespace Zapline.Core.Tests;

public sealed class StreamCredentialsTests
{
    [Theory]
    [InlineData("http://h:8080/live/alice/s3cret/123.ts", "http://h:8080/live/{zl:u:0}/{zl:p:0}/123.ts")]
    [InlineData("http://h:8080/alice/s3cret/123", "http://h:8080/{zl:u:0}/{zl:p:0}/123")]
    [InlineData("http://h/play.php?password=s3cret&username=alice&id=9", "http://h/play.php?password={zl:p:0}&username={zl:u:0}&id=9")]
    [InlineData("http://alice:s3cret@h/s.ts", "http://{zl:u:0}:{zl:p:0}@h/s.ts")]
    public void Tokenize_RemovesCredentials_AndFillRestores(string url, string expected)
    {
        var pairs = new List<StreamCredential>();

        var stored = StreamCredentials.Tokenize(url, pairs);

        Assert.Equal(expected, stored);
        Assert.Equal([new StreamCredential("alice", "s3cret")], pairs);
        Assert.Equal(url, StreamCredentials.Fill(stored, pairs));
    }

    [Theory]
    [InlineData("http://cdn.example/live/news/hd/playlist.m3u8")]
    [InlineData("https://h/channel/news.m3u8?token=abc")]
    [InlineData("rtmp://h/app/stream")]
    public void Tokenize_LeavesOtherUrlsAlone(string url)
    {
        var pairs = new List<StreamCredential>();

        Assert.Equal(url, StreamCredentials.Tokenize(url, pairs));
        Assert.Empty(pairs);
    }

    [Fact]
    public void Pairs_AreReused_AndAppendOnly()
    {
        var pairs = new List<StreamCredential> { new("old", "pw") };

        Assert.Equal("http://h/live/{zl:u:1}/{zl:p:1}/1.ts", StreamCredentials.Tokenize("http://h/live/alice/s3cret/1.ts", pairs));
        Assert.Equal("http://h/live/{zl:u:1}/{zl:p:1}/2.ts", StreamCredentials.Tokenize("http://h/live/alice/s3cret/2.ts", pairs));
        Assert.Equal("http://h/live/{zl:u:0}/{zl:p:0}/3.ts", StreamCredentials.Tokenize("http://h/live/old/pw/3.ts", pairs));
        Assert.Equal(2, pairs.Count);
    }

    [Fact]
    public void Fill_UnknownPair_IsNull() =>
        Assert.Null(StreamCredentials.Fill("http://h/live/{zl:u:3}/{zl:p:3}/1.ts", []));

    [Theory]
    [InlineData("http://h/get.php?username=&password=secret", "http://h/get.php?username=&password={zl:p:0}", "", "secret")]
    [InlineData("http://h/get.php?password=secret&type=m3u", "http://h/get.php?password={zl:p:0}&type=m3u", "", "secret")]
    [InlineData("http://h/get.php?username=alice&type=m3u", "http://h/get.php?username={zl:u:0}&type=m3u", "alice", "")]
    [InlineData("http://alice:s3cret@h/live/alice/s3cret/1.ts", "http://{zl:u:0}:{zl:p:0}@h/live/{zl:u:0}/{zl:p:0}/1.ts", "alice", "s3cret")]
    [InlineData("http://alice:s3cret@h/p.php?username=alice&password=s3cret", "http://{zl:u:0}:{zl:p:0}@h/p.php?username={zl:u:0}&password={zl:p:0}", "alice", "s3cret")]
    [InlineData("http://h/live/alice/s3cret/1.ts?username=alice&password=s3cret", "http://h/live/{zl:u:0}/{zl:p:0}/1.ts?username={zl:u:0}&password={zl:p:0}", "alice", "s3cret")]
    [InlineData("http://h/timeshift/alice/s3cret/60/2024-01-01:10-00/55.ts", "http://h/timeshift/{zl:u:0}/{zl:p:0}/60/2024-01-01:10-00/55.ts", "alice", "s3cret")]
    public void Tokenize_CombinedAndPartialShapes_LeaveNoPlaintext(string url, string expected, string user, string pass)
    {
        var pairs = new List<StreamCredential>();

        var stored = StreamCredentials.Tokenize(url, pairs);

        Assert.Equal(expected, stored);
        Assert.Equal([new StreamCredential(user, pass)], pairs);
        Assert.Equal(url, StreamCredentials.Fill(stored, pairs));
    }

    [Theory]
    [InlineData("http://h/stream/alice/s3cret/abc/x.m3u8", "http://h/stream/{zl:u:0}/{zl:p:0}/abc/x.m3u8")]
    [InlineData("http://h/x.m3u8?token=s3cret&auth=alice", "http://h/x.m3u8?token={zl:p:0}&auth={zl:u:0}")]
    [InlineData("http://h/timeshift/alice/s3cret/60/2024-01-01:10-00/x-y.ts", "http://h/timeshift/{zl:u:0}/{zl:p:0}/60/2024-01-01:10-00/x-y.ts")]
    public void Tokenize_KnownPair_IsReplacedEverywhere(string url, string expected)
    {
        var pairs = new List<StreamCredential> { new("alice", "s3cret") };

        var stored = StreamCredentials.Tokenize(url, pairs);

        Assert.Equal(expected, stored);
        Assert.Equal(url, StreamCredentials.Fill(stored, pairs));
        Assert.Single(pairs);
    }

    [Fact]
    public void Tokenize_UnknownToken_IsLeftAlone() =>
        Assert.Equal("https://h/c.m3u8?token=abc", StreamCredentials.Tokenize("https://h/c.m3u8?token=abc", [new("alice", "s3cret")]));
}
