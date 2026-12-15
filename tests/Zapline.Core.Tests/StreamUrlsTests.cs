using Zapline.Core.Models;
using Zapline.Core.Sources;

namespace Zapline.Core.Tests;

public sealed class StreamUrlsTests
{
    private static ChannelPlayInfo Info(string stream, string? ua = null) => new("k", 1, "N", null, "c", stream, ua, null);

    [Theory]
    [InlineData(LiveFormat.M3u8, "http://h:8080/live/u%40x/p%2F1/123.m3u8")]
    [InlineData(LiveFormat.Ts, "http://h:8080/live/u%40x/p%2F1/123.ts")]
    public void Xtream_BuildsLiveUrl(LiveFormat format, string expected)
    {
        var profile = new Profile("p", "P", SourceKind.Xtream, null, "http://h:8080", "UA/1", format, 24);

        var request = StreamUrls.ForChannel(profile, new ProfileSecrets(null, "u@x", "p/1"), Info("123"));

        Assert.Equal(expected, request.Url);
        Assert.Equal(format == LiveFormat.Ts ? "http://h:8080/live/u%40x/p%2F1/123.m3u8" : null, request.CastUrl);
        Assert.Equal("UA/1", request.UserAgent);
    }

    [Fact]
    public void M3u_PassesUrlThrough_ChannelUaWins()
    {
        var profile = new Profile("p", "P", SourceKind.M3uUrl, null, null, "UA/1", LiveFormat.Ts, 24);

        var request = StreamUrls.ForChannel(profile, ProfileSecrets.None, Info("http://h/a.ts?t=1", "Chan/2"));

        Assert.Equal("http://h/a.ts?t=1", request.Url);
        Assert.Equal("Chan/2", request.UserAgent);
    }

    [Fact]
    public void M3u_FillsCredentialPlaceholders()
    {
        var profile = new Profile("p", "P", SourceKind.M3uFile, "x.m3u", null, "UA/1", LiveFormat.Ts, 24);
        var secrets = new ProfileSecrets(null, null, null, [new StreamCredential("alice", "s3cret")]);

        var request = StreamUrls.ForChannel(profile, secrets, Info("http://h/live/{zl:u:0}/{zl:p:0}/7.ts"));

        Assert.Equal("http://h/live/alice/s3cret/7.ts", request.Url);
    }

    [Fact]
    public void M3u_MissingPair_IsCredentialsNeeded()
    {
        var profile = new Profile("p", "P", SourceKind.M3uFile, "x.m3u", null, "UA/1", LiveFormat.Ts, 24);

        var ex = Assert.Throws<SourceException>(() =>
            StreamUrls.ForChannel(profile, ProfileSecrets.None, Info("http://h/live/{zl:u:0}/{zl:p:0}/7.ts")));

        Assert.Equal(SyncErrorKind.CredentialsNeeded, ex.Kind);
    }

    [Theory]
    [InlineData(null, "p", "http://h")]
    [InlineData("", "p", "http://h")]
    [InlineData("u", null, "http://h")]
    [InlineData("u", "", "http://h")]
    [InlineData("u", "p", null)]
    [InlineData("u", "p", "")]
    public void Xtream_MissingCredentialsOrServer_NeedsCredentials(string? user, string? pass, string? server)
    {
        var profile = new Profile("p", "P", SourceKind.Xtream, null, server, "UA/1", LiveFormat.Ts, 24);

        var ex = Assert.Throws<SourceException>(() => StreamUrls.ForChannel(profile, new ProfileSecrets(null, user, pass), Info("1")));
        Assert.Equal(SyncErrorKind.CredentialsNeeded, ex.Kind);
    }

    [Fact]
    public void Xtream_EncodesSpacesAndSpecials_NoRawSpaceInUrl()
    {
        var profile = new Profile("p", "P", SourceKind.Xtream, null, "http://h:8080", "UA/1", LiveFormat.Ts, 24);

        var request = StreamUrls.ForChannel(profile, new ProfileSecrets(null, "al ice", "pw "), Info("123"));

        Assert.Equal("http://h:8080/live/al%20ice/pw%20/123.ts", request.Url);
        Assert.DoesNotContain(' ', request.Url);
    }

    [Fact]
    public void Xtream_EncodesTheStreamIdSegmentToo()
    {
        var profile = new Profile("p", "P", SourceKind.Xtream, null, "http://h:8080", "UA/1", LiveFormat.Ts, 24);

        var request = StreamUrls.ForChannel(profile, new ProfileSecrets(null, "u", "p"), Info("12 3/x"));

        Assert.Equal("http://h:8080/live/u/p/12%203%2Fx.ts", request.Url);
    }

    [Fact]
    public void Xtream_StoredSecretsAreNotTrimmed_OnlyEncoded()
    {
        var profile = new Profile("p", "P", SourceKind.Xtream, null, "http://h:8080", "UA/1", LiveFormat.M3u8, 24);

        var request = StreamUrls.ForChannel(profile, new ProfileSecrets(null, " u", "p "), Info("5"));

        Assert.Equal("http://h:8080/live/%20u/p%20/5.m3u8", request.Url);
    }

    [Fact]
    public void Xtream_BuiltUrl_IsMaskedByRedact_RawAndEscaped()
    {
        var profile = new Profile("p", "P", SourceKind.Xtream, null, "http://h:8080", "UA/1", LiveFormat.Ts, 24);
        var url = StreamUrls.ForChannel(profile, new ProfileSecrets(null, "al ice", "p@ss w"), Info("9")).Url;

        Assert.Equal("http://h:8080/live/***/***/9.ts", Redact.Url(url));
        var text = Redact.Text($"failed {url} for al ice (p@ss w)", "al ice", "p@ss w");
        Assert.DoesNotContain("ice", text);
        Assert.DoesNotContain("ss", text);
        Assert.DoesNotContain("%20", text);
        Assert.DoesNotContain("%40", text);
    }

    [Fact]
    public void Movie_And_Episode_Urls_ForXtream()
    {
        var profile = new Profile("p", "X", SourceKind.Xtream, null, "http://xt.example:8080", "UA", LiveFormat.Ts, 24);
        var secrets = new ProfileSecrets(null, "al ice", "p/ss");
        var movie = new MoviePlayInfo("501", "M", "c", null, null, null, "mkv", "501", null, null);
        Assert.Equal("http://xt.example:8080/movie/al%20ice/p%2Fss/501.mkv", StreamUrls.ForMovie(profile, secrets, movie).Url);
        Assert.Equal("http://xt.example:8080/movie/al%20ice/p%2Fss/501.mp4", StreamUrls.ForMovie(profile, secrets, movie with { ContainerExt = null }).Url);
        var episode = new EpisodeInfo("9001", "77", 1, 1, "Pilot", ".mp4", null, null, null, 0);
        Assert.Equal("http://xt.example:8080/series/al%20ice/p%2Fss/9001.mp4", StreamUrls.ForEpisode(profile, secrets, episode).Url);
        Assert.Throws<SourceException>(() => StreamUrls.ForMovie(profile, ProfileSecrets.None, movie));
    }

    [Fact]
    public void Targets_NeverPrintTheCredentials()
    {
        var profile = new Profile("p", "X", SourceKind.Xtream, null, "http://xt.example:8080", "UA", LiveFormat.Ts, 24);
        var secrets = new ProfileSecrets(null, "alice", "s3cret");
        var targets = new[]
        {
            StreamUrls.ForChannel(profile, secrets, Info("123")),
            StreamUrls.ForMovie(profile, secrets, new MoviePlayInfo("501", "M", "c", null, null, null, "mkv", "501", null, null)),
            StreamUrls.ForEpisode(profile, secrets, new EpisodeInfo("9001", "77", 1, 1, "Pilot", "mp4", null, null, null, 0)),
        };
        foreach (var target in targets)
        {
            Assert.Contains("s3cret", target.Url); // the URL itself carries them (built at use time, never stored)
            Assert.DoesNotContain("s3cret", target.ToString());
            Assert.DoesNotContain("alice", target.ToString());
        }
    }

    [Fact]
    public void M3uMovie_FillsItsTokenizedUrl()
    {
        var profile = new Profile("p", "M", SourceKind.M3uUrl, null, null, "UA", LiveFormat.Ts, 24);
        var secrets = new ProfileSecrets("http://list", null, null, [new StreamCredential("u", "pw")]);
        var movie = new MoviePlayInfo("k", "M", "c", null, null, null, null, "http://h/movie/{zl:u:0}/{zl:p:0}/7.mkv", "MovieUA", null);
        var target = StreamUrls.ForMovie(profile, secrets, movie);
        Assert.Equal(("http://h/movie/u/pw/7.mkv", "MovieUA"), (target.Url, target.UserAgent));
    }
}
