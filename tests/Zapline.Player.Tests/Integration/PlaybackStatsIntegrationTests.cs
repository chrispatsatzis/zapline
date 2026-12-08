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
