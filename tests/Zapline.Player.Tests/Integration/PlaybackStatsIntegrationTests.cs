namespace Zapline.Player.Tests.Integration;

public sealed class PlaybackStatsIntegrationTests
{
    [Fact]
    public async Task Stats_DuringTestsrcPlayback_ArePlausible()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };

        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "stats"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(1000); // let fps estimates settle

        var stats = await player.GetStatsAsync();

        Assert.Equal(PlayerState.Playing, stats.Status.State);
        Assert.Equal((320, 240), (stats.Width, stats.Height));
        Assert.Equal(25, stats.ContainerFps ?? 0, precision: 0);
        Assert.NotNull(stats.VideoCodec);
        Assert.NotNull(stats.HwdecCurrent);
        Assert.Equal(MpvTestEnv.TestSource, stats.Path);
    }

    [Fact]
    public async Task Stats_AfterDispose_AreEmpty()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var player = new PlayerService(MpvTestEnv.Headless);
        player.Dispose();

        var stats = await player.GetStatsAsync();

        Assert.Null(stats.Path);
    }

    [Fact]
    public async Task AspectOriginalPixels_OnASourceWithASar_MakesDisplaySizeEqualTheCodedSize()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };

        // Queued before the load: it must be in force for this file (and re-applied by the load itself).
        player.SetAspect(AspectMode.OriginalPixels);
        player.Load(new PlayRequest("av://lavfi:testsrc=size=320x240:rate=25,setsar=2/1", StreamKind.Live, "sar"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        PlaybackStats stats = default!;
        for (var i = 0; i < 40; i++)
        {
            stats = await player.GetStatsAsync();
            if (stats.DisplayWidth == 320)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal((320, 240), (stats.Width, stats.Height));
        Assert.Equal((320, 240), (stats.DisplayWidth, stats.DisplayHeight));

        player.SetAspect(AspectMode.Auto); // back to the stream's own aspect: the SAR shows again (2:1 pixels)
        for (var i = 0; i < 40; i++)
        {
            stats = await player.GetStatsAsync();
            if (stats.DisplayWidth == 640)
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal(640, stats.DisplayWidth);
    }

    /// <summary>24 fps of unique frames padded to 30 fps by repeating every 5th: the 24p-in-30p stream of the user's report.</summary>
    private const string FilmIn30 = "av://lavfi:testsrc=size=320x240:rate=24,fps=30";

    private static async Task<double?> MeasuredFpsAsync(PlayerService player)
    {
        double? fps = null;
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(200);
            fps = (await player.GetStatsAsync()).EstimatedVfFps;
        }

        return fps;
    }

    [Fact]
    public async Task FilmMode_RemovesRepeatedFrames_30To24_AndOffRestoresThem()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };

        player.Load(new PlayRequest(FilmIn30, StreamKind.Live, "film"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(30, await MeasuredFpsAsync(player) ?? 0, precision: 0);

        player.SetFilmMode(true); // on the running stream: no reload
        Assert.Equal(24, await MeasuredFpsAsync(player) ?? 0, precision: 0);
        Assert.Contains("decimate", await player.GetPropertyStringAsync("vf") ?? "");

        player.SetFilmMode(false);
        Assert.Equal(30, await MeasuredFpsAsync(player) ?? 0, precision: 0);
        Assert.DoesNotContain("decimate", await player.GetPropertyStringAsync("vf") ?? "");
    }

    [Fact]
    public async Task FilmMode_SetBeforeTheLoad_IsInForceForThatFile_AndAnotherChannelCanClearIt()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };

        player.SetFilmMode(true);
        player.Load(new PlayRequest(FilmIn30, StreamKind.Live, "film"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(24, await MeasuredFpsAsync(player) ?? 0, precision: 0);

        player.SetFilmMode(false); // queued ahead of the next load, like the aspect reset
        player.Load(new PlayRequest(FilmIn30 + ",setsar=1", StreamKind.Live, "other"));
        Assert.Equal(30, await MeasuredFpsAsync(player) ?? 0, precision: 0);
    }

    /// <summary>24 fps on a 1/30 s grid, every 5th slot empty (pts deltas 33/33/33/67 ms): the uneven stream of the cadence24 diagnosis.</summary>
    private const string FilmOnA30Grid = "av://lavfi:testsrc=size=320x240:rate=30,select='mod(n,5)-4'";

    private static async Task<PlaybackStats> UntilAsync(PlayerService player, Func<PlaybackStats, bool> done, int seconds = 12)
    {
        var stats = PlaybackStats.Empty(player.Status);
        for (var i = 0; i < seconds * 5; i++)
        {
            stats = await player.GetStatsAsync();
            if (done(stats))
            {
                break;
            }

            await Task.Delay(200);
        }

        return stats;
    }

    [Fact]
    public async Task EvenFilmTiming_RespacesAFilmOnA30Grid_AutomaticallyAndTheSettingTurnsItOffAndOn_FilmModeWins()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };

        player.Load(new PlayRequest(FilmOnA30Grid, StreamKind.Live, "uneven"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Automatic: once the rates have settled the container says 30 and the frames play at 24, so the filter goes on.
        var stats = await UntilAsync(player, s => s.EvenTimingActive == true);
        Assert.Equal(30, stats.ContainerFps ?? 0, precision: 0);
        Assert.True(stats.EvenTimingActive);
        Assert.True(stats.EvenTimingActive);
        var vf = await player.GetPropertyStringAsync("vf") ?? "";
        Assert.Contains("setpts", vf);
        Assert.DoesNotContain("decimate", vf);

        player.SetEvenFilmTiming(false); // Settings → Off: gone from the running stream at once
        stats = await UntilAsync(player, s => s.EvenTimingActive == false);
        Assert.False(stats.EvenTimingActive);
        Assert.DoesNotContain("setpts", await player.GetPropertyStringAsync("vf") ?? "");

        player.SetEvenFilmTiming(true); // and back on
        Assert.True((await UntilAsync(player, s => s.EvenTimingActive == true)).EvenTimingActive);

        player.SetFilmMode(true); // film mode wins: its decimate replaces the chain, nothing is re-spaced
        vf = await player.GetPropertyStringAsync("vf") ?? "";
        Assert.Contains("decimate", vf);
        Assert.DoesNotContain("setpts", vf);
        await Task.Delay(3500); // longer than the settle delay: still not applied
        Assert.False((await player.GetStatsAsync()).EvenTimingActive);
        Assert.DoesNotContain("setpts", await player.GetPropertyStringAsync("vf") ?? "");
    }

    [Fact]
    public async Task EvenFilmTiming_LeavesAnHonest24pStreamAlone()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };

        player.Load(new PlayRequest("av://lavfi:testsrc=size=320x240:rate=24", StreamKind.Live, "even"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(3500);

        Assert.False((await player.GetStatsAsync()).EvenTimingActive);
        Assert.DoesNotContain("setpts", await player.GetPropertyStringAsync("vf") ?? "");
    }

    private static async Task<(bool? Active, double? Fps)> DeinterlaceStateAsync(PlayerService player)
    {
        PlaybackStats stats = PlaybackStats.Empty(player.Status);
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(200);
            stats = await player.GetStatsAsync();
            if (stats.DeinterlaceActive == true && stats.EstimatedVfFps is > 45)
            {
                break;
            }
        }

        return (stats.DeinterlaceActive, stats.EstimatedVfFps);
    }

    private static async Task<PlayerService> PlayingAsync(string source, IReadOnlyDictionary<string, string> options)
    {
        var player = new PlayerService(options);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };
        player.Load(new PlayRequest(source, StreamKind.Live, "deinterlace"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return player;
    }

    private static IReadOnlyDictionary<string, string> HeadlessAuto { get; } =
        new Dictionary<string, string>(MpvTestEnv.Headless) { ["deinterlace"] = "auto" };

    [Fact]
    public async Task DeinterlaceAuto_DeinterlacesAnInterlacedSource_At50Fps()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = await PlayingAsync("av://lavfi:testsrc2=size=320x240:rate=25,setfield=tff", HeadlessAuto);

        var (active, fps) = await DeinterlaceStateAsync(player);

        Assert.True(active);
        Assert.InRange(fps ?? 0, 45, 55); // field rate
        Assert.True((await player.GetStatsAsync()).IsInterlaced);
    }

    [Fact]
    public async Task DeinterlaceAuto_LeavesAProgressiveSourceAlone_At25Fps()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = await PlayingAsync("av://lavfi:testsrc2=size=320x240:rate=25", HeadlessAuto);

        var (active, fps) = await DeinterlaceStateAsync(player);

        Assert.False(active);
        Assert.InRange(fps ?? 0, 22, 28);
    }

    [Fact]
    public async Task FilmMode_TurnsDeinterlaceOff_AndOffRestoresTheConfiguredValue()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = await PlayingAsync(FilmIn30, HeadlessAuto);
        Assert.Equal("auto", await player.GetPropertyStringAsync("deinterlace"));

        player.SetFilmMode(true);
        Assert.Equal("no", await player.GetPropertyStringAsync("deinterlace"));
        player.SetDeinterlace(false); // the setting changes while film mode is on: still off, and off after film mode too
        Assert.Equal("no", await player.GetPropertyStringAsync("deinterlace"));
        player.SetDeinterlace(true);
        Assert.Equal("no", await player.GetPropertyStringAsync("deinterlace"));

        player.SetFilmMode(false);
        Assert.Equal("auto", await player.GetPropertyStringAsync("deinterlace"));
        player.SetDeinterlace(false);
        Assert.Equal("no", await player.GetPropertyStringAsync("deinterlace"));
    }

    [Fact]
    public async Task DisplayRefreshRate_ReachesMpv_AndShowsAsDisplayFps_AndNullClearsIt()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var player = new PlayerService(MpvTestEnv.Headless);
        var playing = new TaskCompletionSource();
        player.StatusChanged += s =>
        {
            if (s.State == PlayerState.Playing)
            {
                playing.TrySetResult();
            }
        };
        player.SetDisplayRefreshRate(180);
        player.Load(new PlayRequest(MpvTestEnv.TestSource, StreamKind.Live, "refresh"));
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(180, await DisplayFpsAsync(fps => Math.Abs(fps - 180) < 0.05), precision: 1);

        player.SetDisplayRefreshRate(59.94);
        Assert.Equal(59.94, await DisplayFpsAsync(fps => Math.Abs(fps - 59.94) < 0.005), precision: 2);

        player.SetDisplayRefreshRate(null);
        Assert.NotEqual(59.94, await DisplayFpsAsync(fps => Math.Abs(fps - 59.94) >= 0.005));

        // mpv's VO thread applies display-fps-override, so display-fps follows a moment later (seen under load on macOS).
        async Task<double> DisplayFpsAsync(Func<double, bool> settled)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            double fps;
            while (!settled(fps = (await player.GetStatsAsync()).DisplayFps ?? 0) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            return fps;
        }
    }
}
