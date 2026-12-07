using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Zapline.Player.Errors;
using Zapline.Player.Watchdog;

namespace Zapline.Player.Tests.Integration;

public sealed class PlayerServiceIntegrationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task<PlayerStatus> WaitFor(IPlayer player, Func<PlayerStatus, bool> predicate)
    {
        var tcs = new TaskCompletionSource<PlayerStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.StatusChanged += status =>
        {
            if (predicate(status))
            {
                tcs.TrySetResult(status);
            }
        };
        return tcs.Task;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not reached");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>1.5 s of 8-bit mono silence at 8 kHz: a finished clip whose duration mpv knows.</summary>
    private static byte[] ShortWav()
    {
        const int rate = 8000, samples = rate * 3 / 2;
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + samples); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate); w.Write((short)1); w.Write((short)8);
            w.Write("data"u8); w.Write(samples);
            w.Write(Enumerable.Repeat((byte)128, samples).ToArray());
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task Live_stream_that_is_a_short_finished_clip_is_off_air_after_one_automatic_retry()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var wav = ShortWav();
        using var server = new StaticHttpServer((string _) => new StaticHttpServer.Content("audio/wav", wav));
        var options = new WatchdogOptions { OffAirRetryDelay = TimeSpan.FromMilliseconds(300) };
        using var player = new PlayerService(MpvTestEnv.Headless, options);
        var seen = new ConcurrentQueue<PlayerStatus>();
        player.StatusChanged += seen.Enqueue;

        player.Load(new PlayRequest(server.Url + "placeholder.wav", StreamKind.Live, "offline feed"));

        // Plays the clip, goes off air, retries once after the delay, plays it again, goes off air for good.
        await WaitUntil(() => seen.Count(s => s.Error == PlaybackErrorKind.OffAir) >= 2);
        await Task.Delay(1500); // no third attempt, and no reconnect loop
        Assert.Equal(2, seen.Count(s => s.Error == PlaybackErrorKind.OffAir && s.State == PlayerState.Error));
        Assert.DoesNotContain(seen, s => s.State == PlayerState.Reconnecting);
        Assert.Equal(PlayerState.Error, player.Status.State);
        Assert.Equal(PlaybackErrorKind.OffAir, player.Status.Error);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Lavfi_source_reaches_playing()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);

        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));

        await playing.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Volume_and_mute_reach_mpv_and_are_reported_in_the_status()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var reported = WaitFor(player, s => s.Volume == 35 && s.Muted);

        player.SetVolume(35);
        player.SetMute(true);

        var status = await reported.WaitAsync(Timeout);
        Assert.Equal((35, true), (status.Volume, status.Muted));
        Assert.Equal("35.000000", await player.GetPropertyStringAsync("volume"));
        Assert.Equal("yes", await player.GetPropertyStringAsync("mute"));
        Assert.Equal((35, true), (player.Status.Volume, player.Status.Muted));

        player.SetVolume(500); // out of range is clamped, never sent raw
        await WaitUntil(() => player.Status.Volume == 100);
        player.SetVolume(-3);
        await WaitUntil(() => player.Status.Volume == 0);
    }

    [Fact]
    public async Task Volume_survives_loading_a_new_stream()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        player.SetVolume(20);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);

        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));

        var status = await playing.WaitAsync(Timeout);
        Assert.Equal(20, status.Volume);
        Assert.Equal("20.000000", await player.GetPropertyStringAsync("volume"));
    }

    [Fact]
    public async Task User_agent_with_comma_is_applied_per_file()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);
        const string userAgent = "Zapline/1.0 (Windows, test)";

        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test", UserAgent: userAgent));
        await playing.WaitAsync(Timeout);

        Assert.Equal(userAgent, await player.GetPropertyStringAsync("user-agent"));
    }

    [Fact]
    public async Task Http_403_ends_in_provider_refused_after_retries()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var server = new StaticHttpServer(403, "Forbidden");
        var fastRetries = new WatchdogOptions { Backoff = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)] };
        using var player = new PlayerService(MpvTestEnv.Headless, fastRetries);
        var failed = WaitFor(player, s => s.State == PlayerState.Error);

        player.Load(new PlayRequest(server.Url + "live/user/pass/1.ts", StreamKind.Live, "test"));

        var status = await failed.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(PlaybackErrorKind.ProviderRefused, status.Error);
        Assert.True(server.RequestCount >= 3, $"expected the initial attempt plus 2 retries, saw {server.RequestCount} requests");
    }

    [Fact]
    public async Task Events_from_a_replaced_attempt_do_not_disturb_the_next_load()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var server = new StaticHttpServer(404, "Not Found");
        using var release = new ManualResetEventSlim();
        var oneRetry = new WatchdogOptions { Backoff = [TimeSpan.FromMilliseconds(100)] };
        using var player = new PlayerService(MpvTestEnv.Headless, oneRetry);
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        player.Mpv.StartFile += _ =>
        {
            // The second START_FILE is the watchdog's retry of the 404 URL. Holding the event thread here lets
            // that attempt fail inside mpv, so its END_FILE(Error) and FFmpeg error lines queue up undelivered.
            if (Interlocked.Increment(ref starts) == 2)
            {
                retryStarted.TrySetResult();
                release.Wait(Timeout);
            }
        };

        try
        {
            player.Load(new PlayRequest(server.Url + "live/u/p/404.ts", StreamKind.Live, "missing"));
            await retryStarted.Task.WaitAsync(Timeout);

            // mpv goes idle only after the retry has ended, i.e. after its END_FILE was queued.
            await WaitUntil(() => player.Mpv.GetString("idle-active") == "yes");

            var seen = new ConcurrentQueue<PlayerStatus>();
            player.StatusChanged += seen.Enqueue;
            var playing = WaitFor(player, s => s.State == PlayerState.Playing);
            player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));
            release.Set();

            // The stale END_FILE precedes the lavfi START_FILE, so it is handled before Playing. (Log lines are not
            // ordered with events, so this test only proves the END_FILE filter.)
            await playing.WaitAsync(Timeout);
            Assert.DoesNotContain(seen, s => s.State is PlayerState.Reconnecting or PlayerState.Error);
            Assert.Equal(PlayerState.Playing, player.Status.State);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Fast_zapping_settles_on_the_last_stream_and_still_sees_its_end()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var server = new StaticHttpServer(404, "Not Found");
        var oneRetry = new WatchdogOptions { Backoff = [TimeSpan.FromMilliseconds(100)] };
        using var player = new PlayerService(MpvTestEnv.Headless, oneRetry);
        var seen = new ConcurrentQueue<PlayerStatus>();
        var lastLoadIssued = false;
        player.StatusChanged += status =>
        {
            if (Volatile.Read(ref lastLoadIssued))
            {
                seen.Enqueue(status);
            }
        };
        var playing = WaitFor(player, s => Volatile.Read(ref lastLoadIssued) && s.State == PlayerState.Playing);
        var ended = WaitFor(player, s => Volatile.Read(ref lastLoadIssued) && s.State == PlayerState.Ended);

        player.Load(new PlayRequest(server.Url + "live/u/p/1.ts", StreamKind.Live, "one"));
        player.Load(new PlayRequest(server.Url + "live/u/p/2.ts", StreamKind.Live, "two"));
        player.Load(new PlayRequest(MpvTestEnv.TestSource + ":duration=2", StreamKind.Vod, "three"));
        Volatile.Write(ref lastLoadIssued, true);

        await playing.WaitAsync(Timeout);
        await ended.WaitAsync(Timeout);
        Assert.DoesNotContain(seen, s => s.State is PlayerState.Reconnecting or PlayerState.Error);
        Assert.Equal(PlayerState.Ended, player.Status.State);
    }

    [Fact]
    public async Task Zapping_away_from_a_playing_stream_reaches_playing_again()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var first = WaitFor(player, s => s.State == PlayerState.Playing);
        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "one"));
        await first.WaitAsync(Timeout);

        var second = WaitFor(player, s => s.State == PlayerState.Playing);
        player.Load(new PlayRequest(MpvTestEnv.TestSource + ":duration=60", StreamKind.Live, "two"));

        await second.WaitAsync(Timeout);
        Assert.Equal("1", await player.GetPropertyStringAsync("playlist/count"));
    }

    [Fact]
    public async Task Unexpected_core_shutdown_reports_unknown_error()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);
        var failed = WaitFor(player, s => s.State == PlayerState.Error);
        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));
        await playing.WaitAsync(Timeout);

        player.Mpv.Command("quit");

        var status = await failed.WaitAsync(Timeout);
        Assert.Equal(PlaybackErrorKind.Unknown, status.Error);
    }

    [Fact]
    public async Task Public_methods_are_silent_after_dispose()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var player = new PlayerService(MpvTestEnv.Headless);
        player.Dispose();

        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));
        player.TogglePause();
        player.Retry();
        player.Stop();
        Assert.Null(await player.GetPropertyStringAsync("mpv-version").WaitAsync(Timeout));
        player.Dispose();
    }

    [Fact]
    public async Task Public_methods_return_without_waiting_for_the_worker()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var release = new ManualResetEventSlim();
        using var player = new PlayerService(MpvTestEnv.Headless);
        try
        {
            // Stand-in for a worker stuck in a slow mpv call (e.g. loadfile waiting on the render thread).
            Assert.True(player.Post(() => release.Wait(Timeout)));
            var clock = Stopwatch.StartNew();

            player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));
            player.TogglePause();
            player.Retry();
            player.Stop();
            var version = player.GetPropertyStringAsync("mpv-version");

            Assert.True(clock.ElapsedMilliseconds < 1000, $"public calls took {clock.ElapsedMilliseconds} ms");
            Assert.False(version.IsCompleted);
            release.Set();
            Assert.StartsWith("mpv", await version.WaitAsync(Timeout));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task Playlist_redirect_is_followed_to_the_inserted_entry()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var wav = SilentWav(seconds: 10);
        var baseUrl = "";
        using var server = new StaticHttpServer(path => path switch
        {
            "/list.m3u" => new("audio/x-mpegurl", Encoding.UTF8.GetBytes($"#EXTM3U\n#EXTINF:-1,Silence\n{baseUrl}silence.wav\n")),
            "/silence.wav" => new("audio/wav", wav),
            _ => null,
        });
        baseUrl = server.Url;
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);

        player.Load(new PlayRequest(server.Url + "list.m3u", StreamKind.Live, "playlist"));

        await playing.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Failure_of_a_redirected_entry_is_detected_from_its_end_file()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var baseUrl = "";
        using var server = new StaticHttpServer(path => path == "/list.m3u"
            ? new("audio/x-mpegurl", Encoding.UTF8.GetBytes($"#EXTM3U\n#EXTINF:-1,Missing\n{baseUrl}missing.wav\n"))
            : null);
        baseUrl = server.Url;
        using var player = new PlayerService(MpvTestEnv.Headless, new WatchdogOptions { Backoff = [] });
        var failed = WaitFor(player, s => s.State == PlayerState.Error);

        player.Load(new PlayRequest(server.Url + "list.m3u", StreamKind.Live, "playlist"));

        // The load timeout is 20 s, so reaching Error within 10 s means the inserted entry's END_FILE was matched.
        await failed.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Redirect_falls_back_to_the_next_mirror_without_reconnecting()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var wav = SilentWav(seconds: 10);
        var baseUrl = "";
        using var server = new StaticHttpServer(path => path switch
        {
            "/list.m3u" => new("audio/x-mpegurl", Encoding.UTF8.GetBytes(
                $"#EXTM3U\n#EXTINF:-1,Dead\n{baseUrl}missing.wav\n#EXTINF:-1,Alive\n{baseUrl}silence.wav\n")),
            "/silence.wav" => new("audio/wav", wav),
            _ => null,
        });
        baseUrl = server.Url;
        using var player = new PlayerService(MpvTestEnv.Headless);
        var seen = new ConcurrentQueue<PlayerStatus>();
        player.StatusChanged += seen.Enqueue;
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);

        player.Load(new PlayRequest(server.Url + "list.m3u", StreamKind.Live, "mirrors"));

        await playing.WaitAsync(Timeout);
        Assert.DoesNotContain(seen, s => s.State is PlayerState.Reconnecting or PlayerState.Error);
    }

    [Fact]
    public async Task Empty_playlist_fails_without_waiting_for_the_load_timeout()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var server = new StaticHttpServer(path => path == "/empty.m3u"
            ? new("audio/x-mpegurl", Encoding.UTF8.GetBytes("#EXTM3U\n"))
            : null);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var seen = new ConcurrentQueue<PlayerStatus>();
        player.StatusChanged += seen.Enqueue;
        var failed = WaitFor(player, s => s.State == PlayerState.Error);

        player.Load(new PlayRequest(server.Url + "empty.m3u", StreamKind.Live, "empty"));

        var status = await failed.WaitAsync(Timeout);
        Assert.Equal(PlaybackErrorKind.Unknown, status.Error);
        Assert.DoesNotContain(seen, s => s.State is PlayerState.Reconnecting);
    }

    [Fact]
    public async Task Pause_and_unpause_are_reflected_in_status()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);
        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));
        await playing.WaitAsync(Timeout);

        var paused = WaitFor(player, s => s.State == PlayerState.Paused);
        player.TogglePause();
        await paused.WaitAsync(Timeout);

        var resumed = WaitFor(player, s => s.State == PlayerState.Playing);
        player.TogglePause();
        await resumed.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Live_stream_that_drops_mid_play_is_reloaded_and_plays_again()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var wav = SilentWav(seconds: 30);

        // The first response carries the full Content-Length but closes after the header and ~1 s of audio; later
        // requests get the whole file. mpv's http stream (libcurl in this build) does not resume on its own: it
        // plays what it has and ends the file, so only the watchdog's reload can bring playback back.
        using var server = new StaticHttpServer((StaticHttpServer.Request request) => request.Path == "/live.wav"
            ? new StaticHttpServer.Content("audio/wav", wav, TruncateAfter: request.Attempt == 1 ? 44 + 8000 : null)
            : null);
        // The WAV stands in for a live stream, but unlike one it knows its (here, very short) length. That is exactly what the
        // off-air detection keys on, so it is switched off: this test is about the reconnect path for a dropped connection.
        var fastRetries = new WatchdogOptions
        {
            Backoff = [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)],
            OffAirMaxDuration = TimeSpan.Zero,
        };
        using var player = new PlayerService(MpvTestEnv.Headless, fastRetries);
        var seen = new ConcurrentQueue<PlayerState>();
        var reconnected = false;
        var recovered = WaitFor(player, s =>
        {
            seen.Enqueue(s.State);
            Volatile.Write(ref reconnected, Volatile.Read(ref reconnected) || s.State == PlayerState.Reconnecting);
            return Volatile.Read(ref reconnected) && s.State == PlayerState.Playing;
        });

        player.Load(new PlayRequest(server.Url + "live.wav", StreamKind.Live, "live"));

        await recovered.WaitAsync(Timeout);
        var states = seen.Where(s => s is PlayerState.Playing or PlayerState.Reconnecting or PlayerState.Error).ToArray();
        Assert.Equal([PlayerState.Playing, PlayerState.Reconnecting, PlayerState.Playing], states);
        Assert.Collection(
            server.Requests,
            first => Assert.Equal(1, first.Attempt),
            reload => Assert.Equal(2, reload.Attempt));
    }

    /// <summary>
    /// KNOWN LIMITATION, documented rather than desired: per-file loadfile options (here user-agent) apply only to the
    /// loaded entry. When it is a playlist (.m3u/.pls) that mpv expands, the entries mpv inserts are fetched with the
    /// global options, so the stream itself goes out with mpv's default "libmpv" user agent. A provider that checks
    /// the UA could refuse the inserted entry. This asserts the current behaviour so a change is noticed: if it
    /// starts failing, mpv now carries per-file options over and the assertion should flip to Equal.
    /// </summary>
    [Fact]
    public async Task Known_limitation_redirect_inserted_entries_lose_the_per_file_user_agent()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        const string userAgent = "ZaplineTest/1.0";
        var wav = SilentWav(seconds: 10);
        var baseUrl = "";
        using var server = new StaticHttpServer(path => path switch
        {
            "/list.m3u" => new("audio/x-mpegurl", Encoding.UTF8.GetBytes($"#EXTM3U\n#EXTINF:-1,Silence\n{baseUrl}silence.wav\n")),
            "/silence.wav" => new("audio/wav", wav),
            _ => null,
        });
        baseUrl = server.Url;
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);

        player.Load(new PlayRequest(server.Url + "list.m3u", StreamKind.Live, "playlist", UserAgent: userAgent));

        await playing.WaitAsync(Timeout);
        var requests = server.Requests.ToArray();
        Assert.Equal(userAgent, Assert.Single(requests, r => r.Path == "/list.m3u").UserAgent);
        Assert.NotEqual(userAgent, Assert.Single(requests, r => r.Path == "/silence.wav").UserAgent);
    }

    /// <summary>8 kHz mono 8-bit PCM silence.</summary>
    private static byte[] SilentWav(int seconds)
    {
        const int rate = 8000;
        var samples = rate * seconds;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate);
        writer.Write((short)1);
        writer.Write((short)8);
        writer.Write("data"u8);
        writer.Write(samples);
        writer.Write(Enumerable.Repeat((byte)128, samples).ToArray());
        writer.Flush();
        return stream.ToArray();
    }

    [Fact]
    public async Task Wall_clock_jumps_do_not_trip_the_watchdog()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var time = new JumpingClock();
        using var player = new PlayerService(MpvTestEnv.Headless, timeProvider: time);
        var playing = WaitFor(player, s => s.State == PlayerState.Playing);
        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "test"));
        await playing.WaitAsync(Timeout);

        time.Tick();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(player.Post(drained.SetResult));
        await drained.Task.WaitAsync(Timeout);

        Assert.Equal(PlayerState.Playing, player.Status.State);
    }

    /// <summary>Real monotonic timestamps, a wall clock that jumps an hour per read, and a ticker fired by hand.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        private TimerCallback? _callback;
        private object? _state;
        private long _reads;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromHours(Interlocked.Increment(ref _reads));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            return new NoopTimer();
        }

        public void Tick() => _callback?.Invoke(_state);

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
