using Zapline.Core.Sources;

namespace Zapline.Core.Tests;

public sealed class RedactTests
{
    [Theory]
    [InlineData("http://h:8080/live/alice/s3cret/123.ts", "http://h:8080/live/***/***/123.ts")]
    [InlineData("http://h/movie/alice/s3cret/9.mkv", "http://h/movie/***/***/9.mkv")]
    [InlineData("http://h/series/alice/s3cret/9.mp4", "http://h/series/***/***/9.mp4")]
    [InlineData("http://h/alice/s3cret/77", "http://h/***/***/77")]
    [InlineData("http://h/get.php?username=alice&password=s3cret&type=m3u", "http://h/get.php?username=***&password=***&type=m3u")]
    [InlineData("http://h/s.m3u8?token=abc&x=1", "http://h/s.m3u8?token=***&x=1")]
    [InlineData("http://bob:pw@h/s.ts", "http://***@h/s.ts")]
    [InlineData("http://h/channel/news.m3u8", "http://h/channel/news.m3u8")]
    public void Url_MasksCredentials(string input, string expected) => Assert.Equal(expected, Redact.Url(input));

    [Theory]
    [InlineData("http://h/s.m3u8?access_token=abc&x=1", "http://h/s.m3u8?access_token=***&x=1")]
    [InlineData("http://h/s.m3u8?x=1&api_key=abc", "http://h/s.m3u8?x=1&api_key=***")]
    [InlineData("http://h/s.m3u8?auth_token=abc", "http://h/s.m3u8?auth_token=***")]
    [InlineData("http://h/s.m3u8?sig=abc&e=2", "http://h/s.m3u8?sig=***&e=2")]
    [InlineData("http://h/s.m3u8?Signature=abc", "http://h/s.m3u8?Signature=***")]
    [InlineData("http://h/s.m3u8?wmsAuthSign=abc&t=1", "http://h/s.m3u8?wmsAuthSign=***&t=1")]
    public void Url_MasksWiderSecretQueryKeys(string input, string expected) => Assert.Equal(expected, Redact.Url(input));

    [Fact]
    public void Text_MasksEveryUrl() =>
        Assert.Equal("failed http://h/live/***/***/1.ts then http://h/x?password=***",
            Redact.Text("failed http://h/live/a/b/1.ts then http://h/x?password=zz"));

    [Fact]
    public void Text_MasksKnownSecretsAnywhere() =>
        Assert.Equal("user *** said ***", Redact.Text("user alice said s3cret", "alice", "s3cret"));

    [Fact]
    public void Text_MasksUrlFollowedByPunctuation()
    {
        var s = Redact.Text("failed (http://h/alice/s3cret/77).");
        Assert.DoesNotContain("alice", s);
        Assert.DoesNotContain("s3cret", s);
        Assert.Equal("failed (http://h/***/***/77).", s);
    }

    [Theory]
    [InlineData("http://h/panel/alice/s3cret/77", "http://h/panel/***/***/77")]
    [InlineData("http://h:8080/a/b/alice/s3cret/77.ts", "http://h:8080/a/b/***/***/77.ts")]
    public void Url_MasksShortFormBehindSubPath(string input, string expected) => Assert.Equal(expected, Redact.Url(input));

    [Fact]
    public void Text_MasksLongerSecretsFirst_SoAContainedSecretDoesNotLeakTheRest()
    {
        Assert.Equal("login *** failed", Redact.Text("login hunter2-extra failed", "hunter", "hunter2-extra"));
        Assert.Equal("login *** failed", Redact.Text("login hunter2-extra failed", "hunter2-extra", "hunter"));
    }

    [Fact]
    public void Text_MasksEscapedAndSingleCharSecrets()
    {
        Assert.Equal("x *** y ***", Redact.Text("x p%40ss%2F1 y q", "p@ss/1", "q"));
    }
}
