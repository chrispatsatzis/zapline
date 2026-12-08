using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Views;
using Zapline.Player;

namespace Zapline.App.Tests;

/// <summary>
/// Writes PNGs of VOD states the demo cannot produce (the clip has one audio track and no subtitles), for the visual review
/// (V9, V10, V11). Runs only when ZAPLINE_CAPTURES names an output folder; headless Skia, FakePlayer, no real media.
/// </summary>
public sealed class HeadlessCaptures
{
    private static string? Folder()
    {
        var dir = Environment.GetEnvironmentVariable("ZAPLINE_CAPTURES");
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        return dir;
    }

    private static async Task<(MainWindow Window, TestLibrary Lib)> Open(string folder)
    {
        _ = folder;
        var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, lib);
    }

    private static void Save(MainWindow window, string folder, string name)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"), new PngBitmapEncoderOptions());
    }

    [AvaloniaFact]
    public async Task TracksFlyout_ThreeAudio_FourSubtitles()
    {
        var folder = Folder();
        Assert.SkipWhen(folder is null, "set ZAPLINE_CAPTURES to write the review PNGs");
        var (window, lib) = await Open(folder!);
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await lib.Player.RaisePositionAsync(754, 6000);
        await lib.Player.RaiseTracksAsync(
            new MediaTrack(1, TrackKind.Audio, "eng", null, "ac3", 6, true, true, false),
            new MediaTrack(2, TrackKind.Audio, "ger", null, "aac", 2, false, false, false),
            new MediaTrack(3, TrackKind.Audio, "gre", "Commentary", "aac", 2, false, false, false),
            new MediaTrack(1, TrackKind.Subtitle, "eng", null, "subrip", null, false, false, false),
            new MediaTrack(2, TrackKind.Subtitle, "ger", null, "subrip", null, false, false, false),
            new MediaTrack(3, TrackKind.Subtitle, "eng", "Signs", "ass", null, false, false, false),
            new MediaTrack(4, TrackKind.Subtitle, "gre", null, "subrip", null, false, false, true));
        await TestCatalog.Until(() => lib.Shell.Player.AudioTracks.Count == 3);
        Dispatcher.UIThread.RunJobs();

        var button = window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "TracksButton");
        button.Flyout!.ShowAt(button);
        Save(window, folder!, "v9-tracks-flyout");
        window.Close();
    }

    [AvaloniaFact]
    public async Task EndCard_WithTheNextEpisodeCountdown()
    {
        var folder = Folder();
        Assert.SkipWhen(folder is null, "set ZAPLINE_CAPTURES to write the review PNGs");
        var (window, lib) = await Open(folder!);
        using var _ = lib;
        await lib.Shell.PlayEpisodeAsync("s0", "e0-1-6", startSeconds: null);
        await TestCatalog.Until(() => lib.Shell.Vod!.HasNext);
        await lib.Player.RaisePositionAsync(2390, 2400);
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Vod!.NextCountdown == 10);
        await lib.Clock.AdvanceAsync(TimeSpan.FromSeconds(3));
        Save(window, folder!, "v10-endcard-countdown");
        window.Close();
    }

    [AvaloniaFact]
    public async Task VodErrorOverlay()
    {
        var folder = Folder();
        Assert.SkipWhen(folder is null, "set ZAPLINE_CAPTURES to write the review PNGs");
        var (window, lib) = await Open(folder!);
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Error, Error: Zapline.Player.Errors.PlaybackErrorKind.ProviderRefused));
        await TestCatalog.SettleAsync();
        Save(window, folder!, "v11-error-overlay");
        window.Close();
    }
}
