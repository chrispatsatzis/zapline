using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

public sealed class UpdateNoticeTests
{
    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static async Task<(TestLibrary Lib, MainWindow Window, FakeUpdater Updater)> OpenAsync(FakeUpdater updater)
    {
        var lib = await TestLibrary.CreateAsync(updater: () => updater);
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await TestCatalog.Until(() => lib.Shell.Updates.State == UpdateState.Available);
        Dispatcher.UIThread.RunJobs();
        return (lib, window, updater);
    }

    [AvaloniaFact]
    public async Task Available_AtMinimumWidth_LeavesRoomForTheSyncControls()
    {
        var (lib, window, _) = await OpenAsync(new FakeUpdater { Next = FakeUpdater.Update });
        using var _ = lib;
        window.Width = 980;
        lib.Shell.ActiveProfileName = new string('W', 70);
        lib.Shell.SyncText = new string('W', 70);
        lib.Shell.IsSyncing = true;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var refresh = Find<Button>(window, "RefreshButton");
        var refreshRight = refresh.TranslatePoint(new Point(refresh.Bounds.Width, 0), window)!.Value.X;
        // The title bar's right margin: Windows' caption buttons, or only padding on macOS (its traffic lights are on the left).
        var rightMargin = OperatingSystem.IsMacOS() ? 12 : 148;
        Assert.True(refreshRight <= window.Bounds.Width - rightMargin, $"refresh ends at {refreshRight}");
        Assert.True(Find<Button>(window, "UpdateDownloadButton").IsEffectivelyVisible);

        window.Close();
    }

    [AvaloniaFact]
    public async Task Available_ShowsTheNotice_LeftOfTheSyncControls_WithNothingDownloaded()
    {
        var (lib, window, updater) = await OpenAsync(new FakeUpdater { Next = FakeUpdater.Update });
        using var _ = lib;

        var notice = Find<Border>(window, "UpdateNotice");
        Assert.True(notice.IsEffectivelyVisible);
        Assert.Equal("Zapline 0.2.1 is available", Find<TextBlock>(window, "UpdateNoticeText").Text);
        foreach (var name in new[] { "UpdateWhatsNewButton", "UpdateDownloadButton", "UpdateNotNowButton" })
        {
            var button = Find<Button>(window, name);
            Assert.True(button.IsEffectivelyVisible, name);
            Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(button)), name);
        }

        Assert.False(Find<Button>(window, "UpdateRestartButton").IsEffectivelyVisible);
        var noticeRight = notice.TranslatePoint(new Avalonia.Point(notice.Bounds.Width, 0), window)!.Value.X;
        var refreshLeft = Find<Button>(window, "RefreshButton").TranslatePoint(default, window)!.Value.X;
        Assert.True(noticeRight <= refreshLeft, $"notice ends at {noticeRight}, refresh starts at {refreshLeft}");
        Assert.DoesNotContain(notice.GetVisualDescendants().OfType<ProgressBar>(), p => p.IsIndeterminate);
        Assert.Equal(0, updater.Downloads);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Download_ShowsProgress_ThenRestart_AppliesWithRestart()
    {
        var gate = new TaskCompletionSource();
        var (lib, window, updater) = await OpenAsync(new FakeUpdater { Next = FakeUpdater.Update, DownloadGate = gate });
        using var _ = lib;

        Find<Button>(window, "UpdateDownloadButton").Command!.Execute(null);
        await TestCatalog.Until(() => lib.Shell.Updates.ProgressPercent == 40);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Downloading Zapline 0.2.1… 40 %", Find<TextBlock>(window, "UpdateNoticeText").Text);
        Assert.True(Find<Button>(window, "UpdateCancelButton").IsEffectivelyVisible);
        Assert.False(Find<Button>(window, "UpdateDownloadButton").IsEffectivelyVisible);

        gate.SetResult();
        await TestCatalog.Until(() => lib.Shell.Updates.State == UpdateState.Ready);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("Zapline 0.2.1 is ready", Find<TextBlock>(window, "UpdateNoticeText").Text);
        var restart = Find<Button>(window, "UpdateRestartButton");
        Assert.True(restart.IsEffectivelyVisible);
        Assert.Equal("Restart to update", restart.Content);

        restart.Command!.Execute(null);
        await TestCatalog.Until(() => updater.Applied.Count == 1);
        Assert.True(updater.Applied[0].Restart);
        window.Close();
    }

    [AvaloniaFact]
    public async Task NotNow_HidesIt_AndFullscreenHidesIt()
    {
        var (lib, window, _) = await OpenAsync(new FakeUpdater { Next = FakeUpdater.Update });
        using var _l = lib;
        var notice = Find<Border>(window, "UpdateNotice");

        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        Assert.False(notice.IsEffectivelyVisible);
        lib.Shell.Player.IsFullscreen = false;
        Dispatcher.UIThread.RunJobs();
        Assert.True(notice.IsEffectivelyVisible);

        Find<Button>(window, "UpdateNotNowButton").Command!.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(notice.IsEffectivelyVisible);
        Assert.Equal(UpdateState.Available, lib.Shell.Updates.State);
        window.Close();
    }

    [AvaloniaFact]
    public async Task NoUpdate_NoNotice()
    {
        using var lib = await TestLibrary.CreateAsync(updater: () => new FakeUpdater());
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await TestCatalog.Until(() => lib.Shell.Updates.State == UpdateState.UpToDate);
        Dispatcher.UIThread.RunJobs();

        Assert.False(Find<Border>(window, "UpdateNotice").IsEffectivelyVisible);
        window.Close();
    }
}
