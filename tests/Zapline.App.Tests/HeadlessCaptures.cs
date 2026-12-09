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

    private static void ScrollToAbout(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var index = window.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "SectionIndex");
        index.SelectedItem = index.Items.OfType<ListBoxItem>().Single(item => item.Content is "About");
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

    [AvaloniaFact]
    public async Task UpdateNotice_EveryState_WideAndNarrow()
    {
        var folder = Folder();
        Assert.SkipWhen(folder is null, "set ZAPLINE_CAPTURES to write the review PNGs");
        foreach (var (width, height) in new[] { (1360, 820), (980, 600) })
        {
            var gate = new TaskCompletionSource();
            var updater = new FakeUpdater { Next = new Zapline.App.Services.AppUpdate("0.2.0-preview.2", null), DownloadGate = gate };
            using var lib = await TestLibrary.CreateAsync(updater: () => updater);
            var window = new MainWindow { DataContext = lib.Shell, Width = width, Height = height };
            window.Show();
            await TestCatalog.Until(() => lib.Shell.Updates.State == Zapline.App.ViewModels.UpdateState.Available);
            Save(window, folder!, $"m5-notice-available-{width}");

            var download = lib.Shell.Updates.DownloadCommand.ExecuteAsync(null);
            await TestCatalog.Until(() => lib.Shell.Updates.ProgressPercent == 40);
            Save(window, folder!, $"m5-notice-downloading-{width}");
            gate.SetResult();
            await download;
            Save(window, folder!, $"m5-notice-ready-{width}");
            window.Close();
        }

        var failing = new FakeUpdater { Next = new Zapline.App.Services.AppUpdate("0.2.0-preview.2", null), DownloadError = new HttpRequestException("reset") };
        using (var lib = await TestLibrary.CreateAsync(updater: () => failing))
        {
            var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
            window.Show();
            await TestCatalog.Until(() => lib.Shell.Updates.State == Zapline.App.ViewModels.UpdateState.Available);
            await lib.Shell.Updates.DownloadCommand.ExecuteAsync(null);
            Save(window, folder!, "m5-notice-download-failed");
            await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
            ScrollToAbout(window);
            Save(window, folder!, "m5-about-download-failed");
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task About_DevBuild_And_EngineWindowStates()
    {
        var folder = Folder();
        Assert.SkipWhen(folder is null, "set ZAPLINE_CAPTURES to write the review PNGs");
        var (window, lib) = await Open(folder!);
        using var _ = lib;
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => lib.Shell.Updates.StatusText is not null);
        ScrollToAbout(window);
        Save(window, folder!, "m5-about-dev-build");
        window.Close();

        // The engine window's in-between state at a fixed point (the real captures come from Step 3).
        var gate = new TaskCompletionSource();
        var vm = EngineSetupViewModelTests.Create(async (progress, ct) =>
        {
            progress.Report(new Zapline.Core.Engine.EngineProgress(EngineSetupViewModelTests.Libmpv, Zapline.Core.Engine.EngineStage.Downloading,
                14_200_000, 35_100_000));
            await gate.Task.WaitAsync(ct);
        });
        var setup = new EngineSetupWindow { DataContext = vm };
        setup.Show();
        var run = vm.DownloadCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => vm.ProgressValue > 0);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        setup.CaptureRenderedFrame()?.Save(Path.Combine(folder!, "m5-engine-downloading-headless.png"), new PngBitmapEncoderOptions());
        gate.SetResult();
        await run;
        setup.Close();
    }
}
