using Zapline.Player.Errors;
using Zapline.Player.Mpv;
using Zapline.Player.Watchdog;

namespace Zapline.Player.Tests.Watchdog;

public sealed class PlaybackWatchdogTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 20, 0, 0, TimeSpan.Zero);
    private static readonly MpvEndFile ErrorEnd = new(MpvEndFileReason.Error, MpvError.LoadingFailed);
    private static readonly MpvEndFile Eof = new(MpvEndFileReason.Eof, 0);

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    private static PlaybackWatchdog PlayingWatchdog(StreamKind kind = StreamKind.Live, WatchdogOptions? options = null)
    {
        var watchdog = new PlaybackWatchdog(options ?? WatchdogOptions.Default);
        watchdog.Start(kind, At(0));
        watchdog.OnPlaybackRestart(At(1));
        return watchdog;
    }

    [Fact]
    public void Start_enters_loading_and_playback_restart_enters_playing()
    {
        var watchdog = new PlaybackWatchdog(WatchdogOptions.Default);

        watchdog.Start(StreamKind.Live, At(0));
        Assert.Equal(WatchdogState.Loading, watchdog.State);

        watchdog.OnPlaybackRestart(At(1));
        Assert.Equal(WatchdogState.Playing, watchdog.State);
    }

    [Fact]
    public void Stall_detection_is_not_armed_while_loading()
    {
        var watchdog = new PlaybackWatchdog(WatchdogOptions.Default);
        watchdog.Start(StreamKind.Live, At(0));

        Assert.Null(watchdog.Tick(At(19.9)));
        Assert.Equal(WatchdogState.Loading, watchdog.State);
    }

    [Fact]
    public void Load_timeout_schedules_retry_then_reloads_after_backoff()
    {
        var watchdog = new PlaybackWatchdog(WatchdogOptions.Default);
        watchdog.Start(StreamKind.Live, At(0));

        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.Tick(At(20)));
        Assert.Null(watchdog.Tick(At(20.9)));
        Assert.Equal(new WatchdogAction.Reload(null, 1, 5), watchdog.Tick(At(21)));
        Assert.Equal(WatchdogState.Loading, watchdog.State);
    }

    [Fact]
    public void Errors_back_off_1_2_4_8_15_seconds_then_fail()
    {
        var watchdog = new PlaybackWatchdog(WatchdogOptions.Default);
        watchdog.Start(StreamKind.Live, At(0));
        double[] delays = [1, 2, 4, 8, 15];
        double now = 0;

        for (var i = 0; i < delays.Length; i++)
        {
            Assert.Equal(new WatchdogAction.Reconnecting(i + 1, 5), watchdog.OnEndFile(ErrorEnd, At(now)));
            Assert.Null(watchdog.Tick(At(now + delays[i] - 0.1)));
            now += delays[i];
            Assert.Equal(new WatchdogAction.Reload(null, i + 1, 5), watchdog.Tick(At(now)));
        }

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ServerNotResponding), watchdog.OnEndFile(ErrorEnd, At(now)));
        Assert.Equal(WatchdogState.Failed, watchdog.State);
    }

    [Fact]
    public void Stop_and_redirect_end_file_events_are_ignored()
    {
        var watchdog = PlayingWatchdog();

        Assert.Null(watchdog.OnEndFile(new MpvEndFile(MpvEndFileReason.Stop, 0), At(2)));
        Assert.Null(watchdog.OnEndFile(new MpvEndFile(MpvEndFileReason.Redirect, 0), At(2)));
        Assert.Equal(WatchdogState.Playing, watchdog.State);
    }

    [Fact]
    public void Live_eof_is_a_failure_and_finally_reports_stream_ended()
    {
        var watchdog = PlayingWatchdog(options: new WatchdogOptions { Backoff = [] });

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.StreamEnded), watchdog.OnEndFile(Eof, At(30)));
    }

    [Fact]
    public void Live_eof_schedules_a_retry()
    {
        var watchdog = PlayingWatchdog();

        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(Eof, At(30)));
    }

    [Fact]
    public void Vod_eof_near_the_end_is_a_natural_end()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnDuration(600);
        watchdog.OnPosition(580, At(500));

        Assert.Equal(new WatchdogAction.NaturalEnd(), watchdog.OnEndFile(Eof, At(501)));
        Assert.Equal(WatchdogState.Ended, watchdog.State);
    }

    [Fact]
    public void Vod_eof_with_unknown_duration_is_a_natural_end()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(42, At(43));

        Assert.Equal(new WatchdogAction.NaturalEnd(), watchdog.OnEndFile(Eof, At(44)));
    }

    [Fact]
    public void Vod_eof_mid_file_reloads_from_last_position()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnDuration(600);
        watchdog.OnPosition(120.5, At(100));

        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(Eof, At(101)));
        Assert.Equal(new WatchdogAction.Reload(115.5, 1, 5), watchdog.Tick(At(102)));
    }

    [Fact]
    public void Eight_seconds_without_progress_is_a_stall()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnPosition(1.0, At(2));

        Assert.Null(watchdog.Tick(At(9.9)));
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.Tick(At(10)));
    }

    [Fact]
    public void Advancing_position_prevents_stall()
    {
        var watchdog = PlayingWatchdog();

        for (var t = 2; t <= 40; t++)
        {
            watchdog.OnPosition(t, At(t));
            Assert.Null(watchdog.Tick(At(t)));
        }
    }

    [Fact]
    public void Paused_playback_never_stalls()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnPaused(true, At(2));

        Assert.Null(watchdog.Tick(At(300)));
        Assert.Equal(WatchdogState.Playing, watchdog.State);
    }

    [Fact]
    public void Waiting_for_cache_extends_stall_window_to_fifteen_seconds()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnPosition(1.0, At(2));
        watchdog.OnPausedForCache(true, At(2));

        Assert.Null(watchdog.Tick(At(16.9)));
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.Tick(At(17)));
    }

    [Fact]
    public void Attempt_counter_resets_after_sixty_seconds_of_healthy_playback()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnEndFile(ErrorEnd, At(10));
        watchdog.Tick(At(11));
        watchdog.OnPlaybackRestart(At(12));
        Assert.Equal(1, watchdog.Attempt);

        for (var t = 13; t <= 72; t++)
        {
            watchdog.OnPosition(t, At(t));
            watchdog.Tick(At(t));
        }

        Assert.Equal(0, watchdog.Attempt);
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(ErrorEnd, At(73)));
    }

    [Fact]
    public void Http_403_is_reported_as_provider_refused()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnNetworkError(new NetworkError(403, false));

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ProviderRefused), watchdog.OnEndFile(ErrorEnd, At(1)));
    }

    [Fact]
    public void File_loaded_clears_an_earlier_network_error()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnNetworkError(new NetworkError(404, false));

        watchdog.OnFileLoaded();

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ServerNotResponding), watchdog.OnEndFile(ErrorEnd, At(1)));
    }

    [Fact]
    public void Http_status_is_not_overwritten_by_a_later_timeout()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnNetworkError(new NetworkError(403, false));
        watchdog.OnNetworkError(new NetworkError(null, true));

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ProviderRefused), watchdog.OnEndFile(ErrorEnd, At(1)));
    }

    [Fact]
    public void Network_error_is_cleared_for_each_new_attempt()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [TimeSpan.FromSeconds(1)] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnNetworkError(new NetworkError(403, false));
        watchdog.OnEndFile(ErrorEnd, At(1));
        watchdog.Tick(At(2));

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ServerNotResponding), watchdog.OnEndFile(ErrorEnd, At(3)));
    }

    [Fact]
    public void Events_after_stop_are_ignored()
    {
        var watchdog = PlayingWatchdog();
        watchdog.Stop();

        Assert.Null(watchdog.OnEndFile(ErrorEnd, At(2)));
        Assert.Null(watchdog.Tick(At(300)));
        Assert.Equal(WatchdogState.Idle, watchdog.State);
    }

    [Fact]
    public void Start_resets_attempts_and_position()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(50, At(50));
        watchdog.OnEndFile(ErrorEnd, At(51));

        watchdog.Start(StreamKind.Vod, At(60));

        Assert.Equal(0, watchdog.Attempt);
        Assert.Null(watchdog.LastPosition);
        Assert.Equal(WatchdogState.Loading, watchdog.State);
    }

    [Fact]
    public void Ending_buffering_resets_the_progress_clock()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnPosition(1.0, At(2));
        watchdog.OnPausedForCache(true, At(2));
        watchdog.OnPausedForCache(false, At(12));

        Assert.Null(watchdog.Tick(At(12)));
        Assert.Null(watchdog.Tick(At(19.9)));
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.Tick(At(20)));
    }

    [Fact]
    public void Vod_failing_before_first_position_reloads_from_requested_start()
    {
        var watchdog = new PlaybackWatchdog(WatchdogOptions.Default);
        watchdog.Start(StreamKind.Vod, At(0), 4800);

        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.Tick(At(20)));
        Assert.Equal(new WatchdogAction.Reload(4800, 1, 5), watchdog.Tick(At(21)));
    }

    private static PlaybackWatchdog EndedVod()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnDuration(600);
        watchdog.OnPosition(580, At(500));
        watchdog.OnEndFile(Eof, At(501));
        return watchdog;
    }

    [Fact]
    public void Playback_restart_after_natural_end_rearms_stall_detection()
    {
        var watchdog = EndedVod();
        Assert.Equal(WatchdogState.Ended, watchdog.State);

        watchdog.OnPlaybackRestart(At(510));

        Assert.Equal(WatchdogState.Playing, watchdog.State);
        Assert.Null(watchdog.Tick(At(517.9)));
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.Tick(At(518)));
    }

    [Fact]
    public void Natural_end_can_happen_again_after_rearming()
    {
        var watchdog = EndedVod();
        watchdog.OnPlaybackRestart(At(510));

        Assert.Equal(new WatchdogAction.NaturalEnd(), watchdog.OnEndFile(Eof, At(520)));
        Assert.Equal(WatchdogState.Ended, watchdog.State);
    }

    [Fact]
    public void Tick_and_end_file_are_inert_in_ended_before_restart()
    {
        var watchdog = EndedVod();

        Assert.Null(watchdog.Tick(At(1000)));
        Assert.Null(watchdog.OnEndFile(ErrorEnd, At(1001)));
        Assert.Equal(WatchdogState.Ended, watchdog.State);
    }

    [Fact]
    public void Tick_and_end_file_are_inert_in_failed()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnEndFile(ErrorEnd, At(1));
        Assert.Equal(WatchdogState.Failed, watchdog.State);

        Assert.Null(watchdog.Tick(At(1000)));
        Assert.Null(watchdog.OnEndFile(ErrorEnd, At(1001)));
    }

    [Fact]
    public void Http_status_is_cleared_after_sixty_seconds_of_healthy_playback()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnPlaybackRestart(At(1));
        watchdog.OnNetworkError(new NetworkError(404, false));

        for (var t = 2; t <= 70; t++)
        {
            watchdog.OnPosition(t, At(t));
            watchdog.Tick(At(t));
        }

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ServerNotResponding), watchdog.Tick(At(78)));
    }

    [Fact]
    public void Error_logged_after_the_healthy_reset_survives_until_failure()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnPlaybackRestart(At(1));

        for (var t = 2; t <= 70; t++)
        {
            watchdog.OnPosition(t, At(t));
            watchdog.Tick(At(t));
        }

        watchdog.OnNetworkError(new NetworkError(403, false));
        watchdog.Tick(At(70.5));

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ProviderRefused), watchdog.OnEndFile(ErrorEnd, At(71)));
    }

    [Fact]
    public void Long_pause_then_resume_does_not_stall_immediately()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnPosition(1.0, At(2));
        watchdog.OnPaused(true, At(3));
        watchdog.OnPaused(false, At(303));

        Assert.Null(watchdog.Tick(At(303)));
    }

    [Fact]
    public void Load_timeout_after_recorded_403_fails_as_provider_refused()
    {
        var watchdog = new PlaybackWatchdog(new WatchdogOptions { Backoff = [] });
        watchdog.Start(StreamKind.Live, At(0));
        watchdog.OnNetworkError(new NetworkError(403, false));

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ProviderRefused), watchdog.Tick(At(20)));
    }

    [Fact]
    public void Stall_without_network_info_fails_as_server_not_responding()
    {
        var watchdog = PlayingWatchdog(options: new WatchdogOptions { Backoff = [] });
        watchdog.OnPosition(1.0, At(2));

        Assert.Equal(new WatchdogAction.Failed(PlaybackErrorKind.ServerNotResponding), watchdog.Tick(At(10)));
    }

    [Fact]
    public void Live_eof_of_a_short_finite_clip_is_off_air_with_one_automatic_retry_after_30_seconds()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.8, At(16));

        Assert.Equal(new WatchdogAction.OffAir(WillRetry: true), watchdog.OnEndFile(Eof, At(16)));
        Assert.Equal(WatchdogState.OffAir, watchdog.State);
        Assert.Null(watchdog.Tick(At(45.9)));
        Assert.Equal(new WatchdogAction.OffAirReload(), watchdog.Tick(At(46)));
        Assert.Equal(WatchdogState.Loading, watchdog.State);

        // The placeholder is still there: stop for good, no second automatic retry.
        watchdog.OnPlaybackRestart(At(47));
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.9, At(62));
        Assert.Equal(new WatchdogAction.OffAir(WillRetry: false), watchdog.OnEndFile(Eof, At(62)));
        Assert.Equal(WatchdogState.OffAir, watchdog.State);
        Assert.Null(watchdog.Tick(At(500)));
        Assert.Equal(WatchdogState.OffAir, watchdog.State);
    }

    [Fact]
    public void Off_air_retry_that_turns_out_live_plays_normally_and_its_later_eof_reconnects()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.9, At(16));
        watchdog.OnEndFile(Eof, At(16));
        watchdog.Tick(At(46));

        // The retry is a normal live stream (no duration): a later EOF is an ordinary drop, not "off air".
        watchdog.OnPlaybackRestart(At(47));
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(Eof, At(200)));
    }

    [Theory]
    [InlineData(59.9, true)]
    [InlineData(60.0, false)]
    [InlineData(600.0, false)]
    public void Off_air_needs_a_finite_duration_under_60_seconds(double duration, bool offAir)
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(duration);
        watchdog.OnPosition(duration - 0.2, At(70));

        var action = watchdog.OnEndFile(Eof, At(70));

        Assert.Equal(offAir, action is WatchdogAction.OffAir);
        Assert.Equal(!offAir, action is WatchdogAction.Reconnecting);
    }

    [Fact]
    public void A_short_stream_that_is_cut_off_early_is_a_dropped_connection_not_off_air()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(30);
        watchdog.OnPosition(1.0, At(2)); // a stream that knows its length, and drops after a second

        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(Eof, At(2)));
    }

    [Fact]
    public void An_early_eof_with_no_position_seen_is_not_off_air()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(15);

        Assert.IsType<WatchdogAction.Reconnecting>(watchdog.OnEndFile(Eof, At(2)));
    }

    [Fact]
    public void The_position_of_an_earlier_attempt_does_not_count_for_the_off_air_retry()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.9, At(16));
        watchdog.OnEndFile(Eof, At(16));
        watchdog.Tick(At(46));
        watchdog.OnPlaybackRestart(At(47));
        watchdog.OnDuration(15);

        // The retry dies at once, before any position is reported: not "played through".
        Assert.IsType<WatchdogAction.Reconnecting>(watchdog.OnEndFile(Eof, At(48)));
    }

    [Fact]
    public void Live_eof_without_a_duration_is_an_ordinary_reconnect()
    {
        var watchdog = PlayingWatchdog();

        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(Eof, At(20)));
    }

    [Fact]
    public void The_duration_is_remembered_even_if_mpv_clears_it_just_before_the_end_file_event()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.7, At(15));
        watchdog.OnDuration(null);

        Assert.IsType<WatchdogAction.OffAir>(watchdog.OnEndFile(Eof, At(16)));
    }

    [Fact]
    public void A_load_error_with_a_short_duration_is_not_off_air()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.9, At(16));

        Assert.IsType<WatchdogAction.Reconnecting>(watchdog.OnEndFile(ErrorEnd, At(16)));
    }

    [Fact]
    public void Vod_eof_is_never_off_air()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnDuration(15);
        watchdog.OnPosition(15, At(16));

        Assert.IsType<WatchdogAction.NaturalEnd>(watchdog.OnEndFile(Eof, At(16)));
    }

    [Fact]
    public void A_user_retry_gets_a_fresh_automatic_retry()
    {
        var watchdog = PlayingWatchdog();
        watchdog.OnDuration(15);
        watchdog.OnEndFile(Eof, At(16));
        watchdog.Tick(At(46));
        watchdog.OnPlaybackRestart(At(47));
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.9, At(62));
        watchdog.OnEndFile(Eof, At(62));

        watchdog.Start(StreamKind.Live, At(100));
        watchdog.OnPlaybackRestart(At(101));
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.9, At(116));

        Assert.Equal(new WatchdogAction.OffAir(WillRetry: true), watchdog.OnEndFile(Eof, At(116)));
    }

    [Fact]
    public void Off_air_timings_are_options()
    {
        var watchdog = PlayingWatchdog(options: new WatchdogOptions { OffAirRetryDelay = TimeSpan.FromSeconds(5), OffAirMaxDuration = TimeSpan.FromSeconds(10) });
        watchdog.OnDuration(15);
        watchdog.OnPosition(14.9, At(16));
        Assert.IsType<WatchdogAction.Reconnecting>(watchdog.OnEndFile(Eof, At(16)));

        var second = PlayingWatchdog(options: new WatchdogOptions { OffAirRetryDelay = TimeSpan.FromSeconds(5), OffAirMaxDuration = TimeSpan.FromSeconds(10) });
        second.OnDuration(8);
        second.OnPosition(7.9, At(9));
        second.OnEndFile(Eof, At(10));
        Assert.Null(second.Tick(At(14.9)));
        Assert.IsType<WatchdogAction.OffAirReload>(second.Tick(At(15)));
    }

    [Fact]
    public void Vod_reconnect_rewinds_five_seconds_from_the_played_position()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(120.5, At(100));
        watchdog.OnEndFile(ErrorEnd, At(101));
        Assert.Equal(new WatchdogAction.Reload(115.5, 1, 5), watchdog.Tick(At(102)));
    }

    [Fact]
    public void Vod_reconnects_that_fail_in_a_row_rewind_once_per_stop_point()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(120.5, At(100));
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(ErrorEnd, At(101)));
        Assert.Equal(new WatchdogAction.Reload(115.5, 1, 5), watchdog.Tick(At(102)));

        // The reload seeks to its start (mpv reports it while loading) and fails again before playback restarts.
        watchdog.OnPosition(115.5, At(102.5));
        Assert.Equal(new WatchdogAction.Reconnecting(2, 5), watchdog.OnEndFile(ErrorEnd, At(103)));
        Assert.Equal(new WatchdogAction.Reload(115.5, 2, 5), watchdog.Tick(At(105)));

        // And once more, by load timeout this time, with no position at all.
        Assert.Equal(new WatchdogAction.Reconnecting(3, 5), watchdog.Tick(At(125)));
        Assert.Equal(new WatchdogAction.Reload(115.5, 3, 5), watchdog.Tick(At(129)));

        // Playback restarts and moves on: the next drop rewinds from the new stop point.
        watchdog.OnPlaybackRestart(At(130));
        watchdog.OnPosition(116, At(130));
        watchdog.OnPosition(140, At(154));
        Assert.Equal(new WatchdogAction.Reconnecting(4, 5), watchdog.OnEndFile(ErrorEnd, At(155)));
        Assert.Equal(new WatchdogAction.Reload(135, 4, 5), watchdog.Tick(At(163)));
    }

    [Fact]
    public void Vod_flapping_connection_does_not_walk_the_picture_backwards()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(120.5, At(100));
        Assert.Equal(new WatchdogAction.Reconnecting(1, 5), watchdog.OnEndFile(ErrorEnd, At(101)));
        Assert.Equal(new WatchdogAction.Reload(115.5, 1, 5), watchdog.Tick(At(102)));

        // The reload restarts, replays 0.2 s of the rewound stretch and drops again: still before the old stop point.
        watchdog.OnPlaybackRestart(At(103));
        watchdog.OnPosition(115.7, At(103.2));
        Assert.Equal(new WatchdogAction.Reconnecting(2, 5), watchdog.OnEndFile(ErrorEnd, At(103.5)));
        Assert.Equal(new WatchdogAction.Reload(115.5, 2, 5), watchdog.Tick(At(106)));
    }

    [Fact]
    public void Vod_seek_back_after_a_drop_sets_a_new_stop_point()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(120.5, At(100));
        watchdog.OnEndFile(ErrorEnd, At(101));
        watchdog.Tick(At(102));
        watchdog.OnPlaybackRestart(At(103));
        watchdog.OnSeek(At(104));
        watchdog.OnPosition(30, At(104.5));
        Assert.Equal(new WatchdogAction.Reconnecting(2, 5), watchdog.OnEndFile(ErrorEnd, At(105)));
        Assert.Equal(new WatchdogAction.Reload(25, 2, 5), watchdog.Tick(At(107)));
    }

    [Fact]
    public void Vod_rewind_never_goes_below_zero()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(2, At(3));
        watchdog.OnEndFile(ErrorEnd, At(4));
        Assert.Equal(new WatchdogAction.Reload(0, 1, 5), watchdog.Tick(At(5)));
    }

    [Fact]
    public void A_seek_resets_the_stall_clock()
    {
        var watchdog = PlayingWatchdog(StreamKind.Vod);
        watchdog.OnPosition(10, At(2));
        watchdog.OnSeek(At(9));
        Assert.Null(watchdog.Tick(At(16.9)));
        Assert.IsType<WatchdogAction.Reconnecting>(watchdog.Tick(At(17)));
    }

    [Fact]
    public void Seeking_back_from_the_end_plays_again()
    {
        var watchdog = EndedVod();
        watchdog.OnSeek(At(200));
        Assert.Equal(WatchdogState.Ended, watchdog.State);
        watchdog.OnPlaybackRestart(At(201));
        Assert.Equal(WatchdogState.Playing, watchdog.State);
    }
}
