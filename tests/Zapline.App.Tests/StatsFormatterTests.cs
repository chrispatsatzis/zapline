using System.Diagnostics;
using Zapline.App.Controls;
using Zapline.App.Stats;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class StatsFormatterTests
{
    private static PlaybackStats Full => PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with
    {
        Path = "http://h:8080/live/alice/s3cret/1.ts?token=abc",
        FileFormat = "mpegts",
        VideoCodec = "h264",
        Width = 1920,
        Height = 1080,
        ContainerFps = 50,
        EstimatedVfFps = 49.98,
        HwdecCurrent = "d3d11va",
        VideoBitrate = 6_500_000,
        AudioBitrate = 128_000,
        CacheDurationSeconds = 9.5,
        CacheSpeedBytesPerSecond = 1_250_000,
        CacheTotalBytes = 12 * 1024 * 1024,
        PausedForCache = false,
    };

    [Theory]
    [InlineData("d3d11va", "d3d11va (zero-copy)")]
    [InlineData("d3d11va-copy", "d3d11va-copy (copy-back)")]
    [InlineData("no", "software")]
    [InlineData("", "software")]
    [InlineData(null, "n/a")]
    public void Hwdec_IsExplicit(string? current, string expected) => Assert.Equal(expected, StatsFormatter.Hwdec(current));

    private static string Scan(Func<PlaybackStats, PlaybackStats> with, bool film = false) =>
        StatsFormatter.Scan(with(PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing))), film);

    [Fact]
    public void Scan_ReportsInterlacingAndWhatIsDoneAboutIt()
    {
        Assert.Equal("interlaced (TFF) · deinterlacing on GPU · 50 fps out", Scan(s => s with
            { Interlaced = true, TopFieldFirst = true, DeinterlaceActive = true, HwdecCurrent = "d3d11va", EstimatedVfFps = 49.98 }));
        // bwdif clears the frame flag: the running deinterlacer still marks the source as interlaced.
        Assert.Equal("interlaced · deinterlacing (bwdif, CPU) · 50 fps out", Scan(s => s with
            { Interlaced = false, DeinterlaceActive = true, HwdecCurrent = "no", EstimatedVfFps = 50 }));
        Assert.StartsWith("interlaced (BFF) · deinterlacing (bwdif, CPU)", Scan(s => s with
            { Interlaced = true, TopFieldFirst = false, DeinterlaceActive = true, HwdecCurrent = "d3d11va-copy" }));
        Assert.Equal("interlaced (TFF) · not deinterlaced (film mode)", Scan(s => s with
            { Interlaced = true, TopFieldFirst = true, DeinterlaceActive = false }, film: true));
        Assert.Equal("interlaced · not deinterlaced (off)", Scan(s => s with { Interlaced = true, DeinterlaceActive = false }));
        Assert.Equal("progressive", Scan(s => s with { Interlaced = false, DeinterlaceActive = false }));
        Assert.Equal("n/a", Scan(s => s));
    }

    [Fact]
    public void FrameRate_SaysFieldRate_WhenAnInterlacedStreamCountsFields()
    {
        string Fps(PlaybackStats s) => StatsFormatter.Rows(s, null, null, null, 0).Single(r => r.Label == "Frame rate").Value;
        var interlaced = Full with { ContainerFps = 50, EstimatedVfFps = 25.0, Interlaced = true };
        Assert.Equal("25.00 (stream says 50: field rate)", Fps(interlaced));
        // The same numbers on a progressive stream keep the plain wording.
        Assert.Equal("25.00 (stream says 50)", Fps(interlaced with { Interlaced = false }));
    }

    [Fact]
    public void DiagnosticRows_ShowRenderCallStallsAndGcPauses()
    {
        var rows = StatsFormatter.Rows(Full, null, null, null, 0, stalls: new StallSample(143.2, 2, 280, 12.5, 1));
        string Value(string label) => rows.Single(r => r.Label == label).Value;
        Assert.Equal("143.2 ms max (5 s)", Value("Render call"));
        Assert.Equal("2 over 50 ms · longest 280 ms (last minute)", Value("UI stalls"));
        Assert.Equal("12.5 ms in the last minute · 1 gen 2", Value("GC pauses"));
        Assert.Equal("n/a", StatsFormatter.Rows(Full, null, null, null, 0).Single(r => r.Label == "UI stalls").Value);
    }

    [Fact]
    public void Units()
    {
        Assert.Equal("6.50 Mbps", StatsFormatter.Bits(6_500_000));
        Assert.Equal("128 kbps", StatsFormatter.Bits(128_000));
        Assert.Equal("10.00 Mbps", StatsFormatter.Speed(1_250_000));
        Assert.Equal("12.0 MB", StatsFormatter.Bytes(12 * 1024 * 1024));
        Assert.Equal("512 KB", StatsFormatter.Bytes(512 * 1024));
    }

    [Fact]
    public void MissingFields_ReadNa()
    {
        var rows = StatsFormatter.Rows(PlaybackStats.Empty(new PlayerStatus(PlayerState.Idle)), null, null, null, 0);
        Assert.All(rows.Where(r => r.Label is "URL" or "Format" or "Hardware decoding" or "Buffer health" or "App render" or "CPU"),
            r => Assert.Equal("n/a", r.Value));
    }

    [Fact]
    public void CopyText_MasksCredentialsAndTokens()
    {
        var rows = StatsFormatter.Rows(Full, "101 BBC One", new RenderSample(60, 16.6, 18.2, 33.1), 4.2, 200 * 1024 * 1024);

        var text = StatsFormatter.CopyText(rows, DateTimeOffset.UnixEpoch);

        Assert.DoesNotContain("alice", text);
        Assert.DoesNotContain("s3cret", text);
        Assert.DoesNotContain("abc", text);
        Assert.Contains("http://h:8080/live/***/***/1.ts?token=***", text);
        Assert.Contains("1920×1080", text);
        Assert.Contains("d3d11va (zero-copy)", text);
        Assert.Contains("[Network]", text);
    }

    [Fact]
    public void RenderCadence_Percentiles()
    {
        var sample = RenderCadence.FromIntervals([16, 16, 17, 16, 50]);
        Assert.Equal(16, sample.P50Ms);
        Assert.Equal(50, sample.MaxMs);
        Assert.Equal(5 * 1000.0 / 115, sample.Fps, precision: 3);
    }

    [Fact]
    public void RenderCadence_FromPairs_SeparatesTheStreamFromWhatTheAppAdds()
    {
        var sample = RenderCadence.FromPairs([33.4, 33.3, 33.4, 66.7], [33.3, 33.3, 33.4, 66.7]);
        Assert.Equal(33.3, sample.SourceP50Ms!.Value, precision: 3);
        Assert.Equal(66.7, sample.SourceP99Ms!.Value, precision: 3);
        Assert.Equal(0.1, sample.AddedP99Ms!.Value, precision: 3);
    }

    [Fact]
    public void RenderFrameStats_IgnoresARenderThatShowsNoNewFrame_AndPairsTheIntervals()
    {
        RenderFrameStats.Reset();
        var ms = Stopwatch.Frequency / 1000;
        var t = Stopwatch.GetTimestamp();
        RenderFrameStats.Frame(released: t, now: t + ms);
        RenderFrameStats.Frame(released: t + 33 * ms, now: t + 34 * ms);
        RenderFrameStats.Frame(released: t + 33 * ms, now: t + 40 * ms); // a redraw of the same frame: not counted
        RenderFrameStats.Frame(released: t + 100 * ms, now: t + 102 * ms);
        var (frames, intervals) = RenderFrameStats.Snapshot();
        Assert.Equal(3, frames);
        Assert.Equal(2, intervals.Length);
        Assert.Equal(33, intervals[0], precision: 3);
        Assert.Equal(68, intervals[1], precision: 3);
        RenderFrameStats.Reset();
    }

    [Theory]
    [InlineData(33.4, 66.7, 1.0, false, "stream uneven (33.4 / 66.7 ms) · app adds ±1.0 ms")]
    [InlineData(41.7, 41.8, 0.8, false, "stream even · app adds ±0.8 ms")]
    [InlineData(41.7, 41.8, 0.8, true, "stream even · re-timed to 24 fps · app adds ±0.8 ms")]
    public void FramePacing_SaysWhoCausedAnUnevenCadence(double p50, double p99, double added, bool retimed, string expected) =>
        Assert.Equal(expected, StatsFormatter.Pacing(new RenderSample(24, p50, p99, p99, p50, p99, added), retimed));

    [Fact]
    public void FramePacing_IsNotAvailable_WithoutASourceCadence_AndIsARowOfRendering()
    {
        Assert.Equal("n/a", StatsFormatter.Pacing(null));
        Assert.Equal("n/a", StatsFormatter.Pacing(new RenderSample(24, 41.7, 42, 42)));
        var rows = StatsFormatter.Rows(PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with { EvenTimingActive = true }, null,
            new RenderSample(24, 41.7, 42, 42, 41.7, 42, 0.5), null, 0);
        var row = rows.Single(r => r.Label == "Frame pacing");
        Assert.Equal("Rendering", row.Section);
        Assert.Contains("re-timed to 24 fps", row.Value);
    }

    // ----- Part C wording ------------------------------------------------------------------------------------

    private static string Row(PlaybackStats s, string label, double? estimate = null) =>
        StatsFormatter.Rows(s, null, null, null, 0, null, estimate).Single(r => r.Label == label).Value;

    [Theory]
    [InlineData(0.0, 10.0, false, "idle (buffer full)")] // at the 10 s read-ahead limit
    [InlineData(0.0, 9.6, null, "idle (buffer full)")]
    [InlineData(0.0, 6.0, false, "idle (buffer full)")] // not buffering with more than 5 s cached
    [InlineData(0.0, 4.0, false, "0 kbps")] // a low buffer that isn't filling is a real 0
    [InlineData(0.0, 8.0, true, "0 kbps")] // buffering: not healthy
    [InlineData(0.0, null, false, "0 kbps")]
    [InlineData(1_250_000.0, 10.0, false, "10.00 Mbps")]
    [InlineData(null, 10.0, false, "n/a")]
    public void ConnectionSpeed_SaysIdleWhenTheBufferIsFull(double? speed, double? cached, bool? buffering, string expected)
    {
        var stats = PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with
        {
            CacheSpeedBytesPerSecond = speed,
            CacheDurationSeconds = cached,
            PausedForCache = buffering,
        };

        Assert.Equal(expected, Row(stats, "Connection speed"));
        Assert.Equal(expected, StatsFormatter.ConnectionSpeed(stats));
    }

    [Fact]
    public void Bitrate_ReportsWhatTheStreamDoesNot()
    {
        var hls = Full with { VideoBitrate = null };

        Assert.Equal("video n/a (not reported by stream) · audio 128 kbps", Row(hls, "Bitrate"));
        Assert.Equal("video n/a (not reported by stream) · audio 128 kbps", Row(hls with { VideoBitrate = 0 }, "Bitrate"));
        Assert.Equal("video 6.50 Mbps · audio 128 kbps", Row(Full, "Bitrate"));
    }

    [Fact]
    public void Bitrate_UsesTheEstimateWhenOneIsAvailable_AndLabelsIt()
    {
        var hls = Full with { VideoBitrate = null };

        Assert.Equal("video ≈ 4.20 Mbps (estimated) · audio 128 kbps", Row(hls, "Bitrate", estimate: 4_200_000));
        Assert.Equal("video 6.50 Mbps · audio 128 kbps", Row(Full, "Bitrate", estimate: 4_200_000)); // a reported value always wins
    }

    [Fact]
    public void Estimate_IsTheInputRateOverAWindow_MinusAudio()
    {
        double[] speeds = [.. Enumerable.Repeat(500_000.0, 10), .. Enumerable.Repeat(0.0, 10)]; // 4 Mbps in bursts, buffer full half the time

        Assert.Equal(2_000_000 - 128_000, StatsFormatter.EstimateVideoBitrate(speeds, 128_000));
        Assert.Null(StatsFormatter.EstimateVideoBitrate(speeds[..5], 128_000)); // too little history
        Assert.Null(StatsFormatter.EstimateVideoBitrate(Enumerable.Repeat(0.0, 20).ToList(), 128_000)); // nothing flowed
        Assert.Equal(4_000_000, StatsFormatter.EstimateVideoBitrate(Enumerable.Repeat(500_000.0, 20).ToList(), null));
    }

    [Theory]
    [InlineData(30.0, 24.0, "24.00 (stream says 30)")]
    [InlineData(25.0, 50.0, "50.00 (stream says 25)")]
    [InlineData(50.0, 49.98, "50 (measured 49.98)")] // within 10%: unchanged
    [InlineData(29.97, 27.5, "29.97 (measured 27.50)")] // 8% off
    [InlineData(null, 25.0, "25.00 (measured; the stream states none)")] // MKV files often state no rate
    [InlineData(25.0, null, "25 (measured n/a)")]
    public void FrameRate_SaysWhichNumberIsWhich(double? container, double? measured, string expected)
    {
        var stats = Full with { ContainerFps = container, EstimatedVfFps = measured };

        Assert.Equal(expected, Row(stats, "Frame rate"));
    }

    [Fact]
    public void Rows_ShowTheRealDisplayRate_MistimedFrames_AndVsyncJitter()
    {
        var s = PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with
        {
            DisplayFps = 180, MistimedFrames = 3, VsyncJitter = 0.01234,
        };

        var rows = StatsFormatter.Rows(s, null, null, null, 0).ToDictionary(r => r.Label, r => r.Value);

        Assert.Equal("180.00", rows["Display fps"]);
        Assert.Equal("3", rows["Mistimed frames"]);
        Assert.Equal("0.0123", rows["Vsync jitter"]);
    }

    [Fact]
    public void Rows_ShowNotAvailable_WhenMpvDoesNotReportTheDisplay()
    {
        var rows = StatsFormatter.Rows(PlaybackStats.Empty(new PlayerStatus(PlayerState.Idle)), null, null, null, 0)
            .ToDictionary(r => r.Label, r => r.Value);

        Assert.Equal("n/a", rows["Display fps"]);
        Assert.Equal("n/a", rows["Mistimed frames"]);
        Assert.Equal("n/a", rows["Vsync jitter"]);
    }
}
