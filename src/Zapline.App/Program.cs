using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Velopack;
using Zapline.App.Spike;
using Zapline.Core;

namespace Zapline.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            VelopackApp.Build().Run();
        }

#if ZAPLINE_TEST_HOOKS
        if (args is ["--check-engine", var report])
        {
            return EngineCheck.Run(report);
        }
#endif

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // legacy code pages (guides declared ISO-8859-2, windows-1250 ...)
        App.Spike = SpikeOptions.Parse(args);

        // Spec §3.5: one instance per data root. The spike harness is exempt (it measures alongside a running app).
        Mutex? single = null;
        if (App.Spike is null)
        {
            var root = AppPaths.ForCurrentProcess().DataRoot.ToUpperInvariant();
            var name = @"Local\Zapline-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..16];
            single = new Mutex(initiallyOwned: true, name, out var created);
            if (!created)
            {
                return 0; // activating the existing window needs IPC: deferred to M5 (plan deviation 5)
            }
        }

        try
        {
            if (OperatingSystem.IsMacOS() && !MacPlaybackEngine.EnsureLoadable())
            {
                return 1;
            }

            App.BeginPlayerCreation(); // prepares the playback engine (spec §9), then overlaps libmpv's load with Avalonia's start-up
#if ZAPLINE_TEST_HOOKS
            if (TestHooks.FailAngle)
            {
                throw new InvalidOperationException(
                    "Win32PlatformOptions.RenderingMode has a value of \"AngleEgl\", but no options were applied. (ZAPLINE_TEST_FAIL_ANGLE)");
            }
#endif
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && StartupErrors.IsVideoStartFailure(ex))
        {
            StartupErrors.Report(ex, AppPaths.ForCurrentProcess()); // decision 7: a clear message, no second rendering path
            return 3;
        }
        finally
        {
            single?.ReleaseMutex();
            single?.Dispose();
        }
    }

    // Spec §5.2: zero-copy hwdec through the render API needs ANGLE; WGL is only for the spike comparison.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(Win32Options(App.Spike?.Gl))
            .With(MacOptions())
            .LogToTrace();

    /// <summary>
    /// macOS: mpv's render API draws with OpenGL into MpvVideoView's framebuffer, so the compositor must be Avalonia's native
    /// OpenGL (CGL) backend; Metal has no GL context to share, and VideoToolbox frames reach GL as IOSurface textures. It is
    /// 12.2.1's default; pinned like ANGLE on Windows, so a new default can't quietly turn the video off.
    /// </summary>
    internal static AvaloniaNativePlatformOptions MacOptions() =>
        new() { RenderingMode = new[] { AvaloniaNativeRenderingMode.OpenGl } };

    internal static Win32PlatformOptions Win32Options(string? gl) =>
        new()
        {
            RenderingMode = gl == "wgl"
                ? new[] { Win32RenderingMode.Wgl }
                : new[] { Win32RenderingMode.AngleEgl },
            // Video cadence (choppy-playback diagnosis, 2026-12-07): WinUIComposition's render timer (ICompositor5.RequestCommitAsync
            // completions) ticks at ~58 Hz with 4-48 ms gaps on a 180 Hz display, so frames were composed 4-13 vsyncs apart.
            // DirectComposition composes a frame as it arrives (7/8 vsyncs at 23.976 fps, sd < 1 ms). It supports no backdrop
            // effects, so there is no Mica. Don't add custom visuals that request animation frames without drawing: they spin its loop.
            CompositionMode = new[]
            {
                Win32CompositionMode.DirectComposition,
                Win32CompositionMode.WinUIComposition,
                Win32CompositionMode.RedirectionSurface,
            },
        };
}
