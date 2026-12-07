namespace Zapline.Player.Tests;

public sealed class LoadCommandTests
{
    [Fact]
    public void Live_without_headers()
    {
        var request = new PlayRequest("http://host/live/u/p/1.ts", StreamKind.Live, "One");
        string[] expected = ["loadfile", "http://host/live/u/p/1.ts", "replace", "-1", "keep-open=%2%no"];

        Assert.Equal(expected, LoadCommand.Build(request, null));
    }

    [Fact]
    public void Vod_with_headers_and_start()
    {
        var request = new PlayRequest("http://host/movie/u/p/9.mkv", StreamKind.Vod, "Nine",
            UserAgent: "Zapline/1.0 (Windows, test)", Referrer: "http://ref/");
        string[] expected =
        [
            "loadfile", "http://host/movie/u/p/9.mkv", "replace", "-1",
            "keep-open=%3%yes,cache-secs=%2%30,demuxer-readahead-secs=%2%30,user-agent=%27%Zapline/1.0 (Windows, test),referrer=%11%http://ref/,start=%4%42.5",
        ];

        Assert.Equal(expected, LoadCommand.Build(request, 42.5));
    }

    [Fact]
    public void Zero_start_is_omitted()
    {
        var request = new PlayRequest("file.mkv", StreamKind.Vod, "f");

        Assert.Equal("keep-open=%3%yes,cache-secs=%2%30,demuxer-readahead-secs=%2%30", LoadCommand.Build(request, 0)[4]);
    }

    [Fact]
    public void Vod_and_live_loads_get_different_read_ahead()
    {
        var vod = LoadCommand.Build(new PlayRequest("file.mkv", StreamKind.Vod, "f"), null)[4];
        var live = LoadCommand.Build(new PlayRequest("http://h/1.ts", StreamKind.Live, "l"), null)[4];

        // Live carries no per-load value: it runs on the global 10 s (MpvDefaults, pinned in MpvDefaultsTests).
        Assert.Contains("cache-secs=%2%30", vod);
        Assert.Contains("demuxer-readahead-secs=%2%30", vod);
        Assert.DoesNotContain("cache-secs", live);
        Assert.DoesNotContain("readahead", live);
        Assert.Equal("10", Zapline.Player.Mpv.MpvDefaults.Options["cache-secs"]);
        Assert.Equal("10", Zapline.Player.Mpv.MpvDefaults.Options["demuxer-readahead-secs"]);
    }
}
