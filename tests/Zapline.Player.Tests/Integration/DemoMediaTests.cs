namespace Zapline.Player.Tests.Integration;

/// <summary>Writes the demo library's one media clip with libmpv's encoder. Runs only when ZAPLINE_DEMO_MEDIA names the output file.</summary>
public sealed class DemoMediaTests
{
    [Fact]
    public async Task Generate()
    {
        var target = Environment.GetEnvironmentVariable("ZAPLINE_DEMO_MEDIA");
        Assert.SkipWhen(string.IsNullOrEmpty(target), "set ZAPLINE_DEMO_MEDIA to generate the demo clip");
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var options = new Dictionary<string, string>(MpvTestEnv.Headless)
        {
            ["o"] = target!,
            ["of"] = "matroska",
            ["ovc"] = "libx264",
            ["ovcopts"] = "preset=veryfast,crf=28",
            ["oac"] = "aac",
            ["audio-files"] = "av://lavfi:sine=frequency=440:duration=600",
        };
        using var player = new PlayerService(options);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.StatusChanged += s =>
        {
            if (s.State is PlayerState.Ended or PlayerState.Idle or PlayerState.Error)
            {
                done.TrySetResult();
            }
        };
        player.Load(new PlayRequest("av://lavfi:testsrc2=size=1280x720:rate=25:duration=600", StreamKind.Vod, "demo clip"));
        await done.Task.WaitAsync(TimeSpan.FromMinutes(15));
        Assert.True(new FileInfo(target!).Length > 1_000_000);
    }
}
