using Zapline.Player.Mpv;

namespace Zapline.Player.Tests.Integration;

/// <summary>Render-context lifetime checks that need no real GL context.</summary>
public sealed class MpvRenderContextIntegrationTests
{
    [Fact]
    public void Creating_on_a_disposed_client_throws_ObjectDisposedException()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var mpv = new MpvClient(MpvTestEnv.Headless);
        mpv.Dispose();

        Assert.Throws<ObjectDisposedException>(() => new MpvRenderContext(mpv, _ => IntPtr.Zero, () => { }));
    }

    [Fact]
    public async Task Failed_create_throws_and_leaves_the_client_usable_and_disposable()
    {
        Assert.SkipUnless(MpvTestEnv.Available, MpvTestEnv.SkipReason);
        var mpv = new MpvClient(MpvTestEnv.Headless);

        // No GL functions at all: mpv cannot initialise its OpenGL renderer.
        Assert.Throws<MpvException>(() => new MpvRenderContext(mpv, _ => IntPtr.Zero, () => { }));

        Assert.StartsWith("mpv", mpv.GetString("mpv-version"));
        await Task.Run(mpv.Dispose).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Throws<ObjectDisposedException>(() => mpv.GetString("mpv-version"));
    }
}
