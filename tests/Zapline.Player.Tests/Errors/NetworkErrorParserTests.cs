using Zapline.Player.Errors;

namespace Zapline.Player.Tests.Errors;

public sealed class NetworkErrorParserTests
{
    [Theory]
    [InlineData("http: HTTP error 403 Forbidden", 403)]
    [InlineData("http: HTTP error 401 Unauthorized", 401)]
    [InlineData("Server returned 404 Not Found", 404)]
    [InlineData("Server returned 403 Forbidden (access denied)", 403)]
    [InlineData("Server returned 4XX Client Error, but not one of 40{0,1,3,4}", 400)]
    [InlineData("Server returned 5XX Server Error reply", 500)]
    public void Parses_http_status(string line, int expected)
    {
        var error = NetworkErrorParser.TryParse(line);

        Assert.NotNull(error);
        Assert.Equal(expected, error.HttpStatus);
        Assert.False(error.TimedOut);
    }

    [Theory]
    [InlineData("tcp: Connection to tcp://10.0.0.1:8080 failed: Connection timed out")]
    [InlineData("Operation timed out")]
    public void Parses_timeouts(string line)
    {
        var error = NetworkErrorParser.TryParse(line);

        Assert.NotNull(error);
        Assert.Null(error.HttpStatus);
        Assert.True(error.TimedOut);
    }

    [Fact]
    public void Http_status_takes_precedence_over_timeout_wording() =>
        Assert.Equal(504, NetworkErrorParser.TryParse("HTTP error 504 Gateway Time-out")?.HttpStatus);

    [Theory]
    [InlineData("http: Will reconnect at 1234 in 1 second(s), error=Connection timed out.")]
    [InlineData("Option rw_timeout not found.")]
    [InlineData("network-timeout option set")]
    public void Ignores_reconnect_notices_and_option_names(string line) => Assert.Null(NetworkErrorParser.TryParse(line));

    [Theory]
    [InlineData("Video --vid=1 (h264 1920x1080 25 fps)")]
    [InlineData("")]
    public void Ignores_unrelated_lines(string line) => Assert.Null(NetworkErrorParser.TryParse(line));
}
