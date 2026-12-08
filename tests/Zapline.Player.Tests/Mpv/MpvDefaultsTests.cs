using Zapline.Player.Mpv;

namespace Zapline.Player.Tests.Mpv;

public sealed class MpvDefaultsTests
{
    [Theory]
    [InlineData("vo", "libmpv")]
    [InlineData("video-timing-offset", "0")]
    [InlineData("hwdec", "auto-safe")]
    [InlineData("deinterlace", "auto")]
    [InlineData("cache", "yes")]
    [InlineData("demuxer-max-bytes", "64MiB")]
    [InlineData("cache-secs", "10")]
    [InlineData("demuxer-readahead-secs", "10")]
    [InlineData("cache-pause-wait", "2")]
    [InlineData("network-timeout", "15")]
    [InlineData("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_on_network_error=1,reconnect_delay_max=5")]
    [InlineData("config", "no")]
    [InlineData("load-scripts", "no")]
    [InlineData("load-auto-profiles", "no")]
    [InlineData("load-stats-overlay", "no")]
    [InlineData("load-console", "no")]
    [InlineData("osc", "no")]
    [InlineData("load-select", "no")]
    [InlineData("load-positioning", "no")]
    [InlineData("load-commands", "no")]
    [InlineData("ytdl", "no")]
    public void Defaults_match_spec(string name, string expected) =>
        Assert.Equal(expected, MpvDefaults.Options[name]);
}
