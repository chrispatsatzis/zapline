using Zapline.Player.Watchdog;

namespace Zapline.Player.Tests.Integration;

/// <summary>
/// Real libmpv (Windows): seek, position, natural end → Ended, replay, tracks. Skips without libmpv. The clip is a 6 s WAV
/// file: an av://lavfi source has no seekable demuxer and no reliable duration, a file has both (and one audio track).
/// </summary>
public sealed class VodIntegrationTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string _clip = Path.Combine(Path.GetTempPath(), "zapline-vod-" + Guid.NewGuid().ToString("N") + ".wav");

    public VodIntegrationTests() => File.WriteAllBytes(_clip, TestMedia.Wav(6));

    public void Dispose()
    {
        try
        {
            File.Delete(_clip);
        }
        catch (IOException)
        {
        }
    }

    private static Task<PlayerStatus> WaitFor(PlayerService player, Func<PlayerStatus, bool> predicate)
    {
        var tcs = new TaskCompletionSource<PlayerStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.StatusChanged += s =>
        {
            if (predicate(s))
            {
                tcs.TrySetResult(s);
            }
        };
        return tcs.Task;
    }

    [Fact]
    public async Task Seek_position_end_and_replay()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var positions = new List<PlaybackPosition>();
        var tracks = new TaskCompletionSource<IReadOnlyList<MediaTrack>>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PositionChanged += p => { lock (positions) { positions.Add(p); } };
        var tracksRequest = new TaskCompletionSource<PlayRequest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.TracksChanged += (r, t) =>
        {
            tracksRequest.TrySetResult(r);
            tracks.TrySetResult(t);
        };
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);

        var request = new PlayRequest(_clip, StreamKind.Vod, "clip");
        player.Load(request);
        await playing.WaitAsync(Timeout);
        var list = await tracks.Task.WaitAsync(Timeout);
        Assert.Contains(list, t => t.Kind == TrackKind.Audio && t.IsSelected);
        Assert.Same(request, await tracksRequest.Task.WaitAsync(Timeout)); // events are tagged with their load (review I2)

        var ended = WaitFor(player, s => s.State == PlayerState.Ended);
        player.Seek(4, SeekMode.Absolute);
        await ended.WaitAsync(Timeout);
        lock (positions)
        {
            Assert.Contains(positions, p => p.Seconds >= 4 && p.Duration is > 5.5 and < 6.5);
            Assert.All(positions, p => Assert.Same(request, p.Request));
        }

        var again = WaitFor(player, s => s.State == PlayerState.Playing);
        player.Replay();
        await again.WaitAsync(Timeout);
        Assert.Equal(PlayerState.Playing, player.Status.State);
    }

    private static async Task<double> TimePosAsync(PlayerService player, double atLeast)
    {
        // The 30 s limit is a failure guard, not a timing assertion.
        using var cts = new CancellationTokenSource(Timeout);
        while (true)
        {
            var text = await player.GetPropertyStringAsync("time-pos");
            if (double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= atLeast)
            {
                return v;
            }

            await Task.Delay(50, cts.Token);
        }
    }

    [Fact]
    public async Task Seek_is_ignored_for_live()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);
        // The seekable clip, loaded as live: a seek that went through would put time-pos at 5 s at once, so the position
        // staying below 4 when it is first >= 1 shows the Kind != Vod gate (an lavfi source is unseekable either way).
        player.Load(new PlayRequest(_clip, StreamKind.Live, "live"));
        await playing.WaitAsync(Timeout);

        player.Seek(5, SeekMode.Absolute);
        var position = await TimePosAsync(player, 1.0);
        Assert.True(position < 4, $"time-pos={position}");
    }

    [Fact]
    public async Task Vod_and_live_loads_get_different_read_ahead()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var vodPlaying = WaitFor(player, s => s.State == PlayerState.Playing && player.Current?.Kind == StreamKind.Vod);
        player.Load(new PlayRequest(_clip, StreamKind.Vod, "vod"));
        await vodPlaying.WaitAsync(Timeout);
        Assert.Equal(30, await SecondsAsync(player, "cache-secs"));
        Assert.Equal(30, await SecondsAsync(player, "demuxer-readahead-secs"));

        var livePlaying = WaitFor(player, s => s.State == PlayerState.Playing && player.Current?.Kind == StreamKind.Live);
        player.Load(new PlayRequest(_clip, StreamKind.Live, "live"));
        await livePlaying.WaitAsync(Timeout);
        Assert.Equal(10, await SecondsAsync(player, "cache-secs"));
        Assert.Equal(10, await SecondsAsync(player, "demuxer-readahead-secs"));
    }

    private static async Task<double> SecondsAsync(PlayerService player, string property) =>
        double.Parse(await player.GetPropertyStringAsync(property) ?? "NaN", System.Globalization.CultureInfo.InvariantCulture);
}
