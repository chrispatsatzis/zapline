using Zapline.Player.Mpv;

namespace Zapline.Player.Tests.Integration;

public sealed class MpvClientIntegrationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Lavfi_source_raises_FileLoaded_then_PlaybackRestart()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mpv.FileLoaded += () => loaded.TrySetResult();
        mpv.PlaybackRestart += () => restarted.TrySetResult();

        mpv.Command("loadfile", MpvTestEnv.TestSource);

        await loaded.Task.WaitAsync(Timeout);
        await restarted.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task Missing_file_raises_EndFile_with_error_reason()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);
        var ended = new TaskCompletionSource<MpvEndFile>(TaskCreationOptions.RunContinuationsAsynchronously);
        mpv.EndFile += e => ended.TrySetResult(e);

        mpv.Command("loadfile", @"C:\zapline-does-not-exist\missing.ts");

        var end = await ended.Task.WaitAsync(Timeout);
        Assert.Equal(MpvEndFileReason.Error, end.Reason);
        Assert.True(end.Error < 0, $"expected a negative mpv error code, got {end.Error}");
    }

    [Fact]
    public void GetString_reads_mpv_version()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);

        Assert.StartsWith("mpv", mpv.GetString("mpv-version"));
    }

    [Fact]
    public async Task Observing_pause_delivers_flag_change()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);
        var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mpv.PropertyChanged += (name, value) =>
        {
            if (name == "pause" && value is true)
            {
                changed.TrySetResult(true);
            }
        };
        mpv.Observe("pause", MpvFormat.Flag);

        Assert.True(mpv.TrySetProperty("pause", "yes") >= 0);

        Assert.True(await changed.Task.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Observing_time_pos_delivers_positive_double()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);
        var positive = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        mpv.PropertyChanged += (name, value) =>
        {
            if (name == "time-pos" && value is double d && d > 0)
            {
                positive.TrySetResult(d);
            }
        };
        mpv.Observe("time-pos", MpvFormat.Double);

        mpv.Command("loadfile", MpvTestEnv.TestSource);

        Assert.True(await positive.Task.WaitAsync(Timeout) > 0);
    }

    [Fact]
    public void GetDouble_reads_volume()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);

        Assert.NotNull(mpv.GetDouble("volume"));
    }

    [Fact]
    public void Unknown_option_throws_MpvException()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var options = new Dictionary<string, string>(MpvTestEnv.Headless) { ["zapline-no-such-option"] = "1" };

        Assert.Throws<MpvException>(() => new MpvClient(options));
    }

    [Fact]
    public void After_Dispose_Command_throws_and_second_Dispose_is_noop()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var mpv = new MpvClient(MpvTestEnv.Headless);
        mpv.Dispose();

        Assert.Throws<ObjectDisposedException>(() => mpv.Command("loadfile", MpvTestEnv.TestSource));
        mpv.Dispose();
    }

    [Fact]
    public async Task Dispose_completes_promptly_while_playing()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var mpv = new MpvClient(MpvTestEnv.Headless);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mpv.PlaybackRestart += () => restarted.TrySetResult();
        mpv.Command("loadfile", MpvTestEnv.TestSource);
        await restarted.Task.WaitAsync(Timeout);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        mpv.Dispose();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Dispose took {sw.Elapsed}");
    }

    [Fact]
    public async Task Dispose_from_event_thread_throws_InvalidOperationException()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);
        var thrown = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        mpv.FileLoaded += () =>
        {
            try { mpv.Dispose(); thrown.TrySetResult(null); }
            catch (Exception ex) { thrown.TrySetResult(ex); }
        };

        mpv.Command("loadfile", MpvTestEnv.TestSource);

        Assert.IsType<InvalidOperationException>(await thrown.Task.WaitAsync(Timeout));
    }

    [Fact]
    public void Command_validates_arguments()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        using var mpv = new MpvClient(MpvTestEnv.Headless);

        Assert.Throws<ArgumentException>(() => mpv.Command());
        Assert.Throws<ArgumentNullException>(() => mpv.TryCommand("loadfile", null!));
    }

    [Fact]
    public void Libmpv_is_present_when_running_in_Windows_CI()
    {
        Assert.False(MpvTestEnv.RequiredButMissing, MpvTestEnv.MissingMessage);
    }
}
