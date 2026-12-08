using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Controls;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>The pointer hides at the window, so it vanishes wherever it rests over the video, not only over the overlay.</summary>
public sealed class PointerHidingTests
{
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(300);

    private static async Task<(MainWindow Window, TestLibrary Lib)> Open()
    {
        var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Find<PlayerOverlay>(window, "Overlay").HideDelay = Quick;
        Find<VodChrome>(window, "VodChrome").HideDelay = Quick;
        return (window, lib);
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static bool IsHidden(Control c) => Equals(c.Cursor?.ToString(), new Cursor(StandardCursorType.None).ToString());

    [AvaloniaFact]
    public async Task Fullscreen_HidesThePointerOverTheVideo_AndAMoveRestoresIt()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        var video = Find<MpvVideoView>(window, "Video");
        var host = Find<Grid>(window, "VideoHost");

        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        await TestCatalog.Until(() => IsHidden(window));

        Assert.True(IsHidden(video), "the pointer stays visible over the video");
        Assert.True(IsHidden(host));

        window.MouseMove(new Point(600, 400));
        Dispatcher.UIThread.RunJobs();
        Assert.False(IsHidden(window));
        Assert.False(IsHidden(video));
        window.Close();
    }

    [AvaloniaFact]
    public async Task LeavingFullscreen_RestoresThePointer()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        await TestCatalog.Until(() => IsHidden(window));

        lib.Shell.Player.IsFullscreen = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(IsHidden(window));
        await Task.Delay(500);
        Dispatcher.UIThread.RunJobs();
        Assert.False(IsHidden(window), "the windowed preview never hides the pointer");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Vod_HidesThePointer_NotWhilePaused_AndClosingRestoresIt()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        Dispatcher.UIThread.RunJobs();
        await TestCatalog.Until(() => IsHidden(window));
        Assert.True(IsHidden(Find<MpvVideoView>(window, "Video")));

        window.MouseMove(new Point(600, 400));
        Dispatcher.UIThread.RunJobs();
        Assert.False(IsHidden(window));

        lib.Shell.Player.IsPaused = true;
        window.MouseMove(new Point(610, 410));
        await Task.Delay(500);
        Dispatcher.UIThread.RunJobs();
        Assert.False(IsHidden(window), "paused: the pointer stays");

        lib.Shell.Player.IsPaused = false;
        window.MouseMove(new Point(620, 420));
        await TestCatalog.Until(() => IsHidden(window));

        await lib.Shell.CloseVodAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.False(IsHidden(window));
        window.Close();
    }
}
