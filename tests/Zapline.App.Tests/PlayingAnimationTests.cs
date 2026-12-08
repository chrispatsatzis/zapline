using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core.Profiles;
using Zapline.Player;

namespace Zapline.App.Tests;

/// <summary>An infinite animation puts every composed video frame behind the next animation tick: none runs while a stream plays.</summary>
public sealed class PlayingAnimationTests
{
    private static async Task Pump(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    private static async Task<(MainWindow Window, ShellViewModel Shell, TestCatalog Cat)> Open()
    {
        var cat = await TestCatalog.CreateAsync(30, groups: 3, sync: true);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is null || !shell.Live.IsListLoading);
        Dispatcher.UIThread.RunJobs();
        return (window, shell, cat);
    }

    [AvaloniaFact]
    public async Task SyncSpinner_Spins_OnlyWhileNothingPlays_AndStaysVisibleWhenStatic()
    {
        var (window, shell, cat) = await Open();
        using var _c = cat;
        var spinner = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "SyncSpinner");
        var angle = () => ((RotateTransform)spinner.RenderTransform!).Angle;

        shell.IsGuideSyncing = true;
        await Pump(400);
        Assert.DoesNotContain("playing", window.Classes);
        Assert.NotEqual(0, angle()); // nothing plays: it spins

        shell.Player.Play(new PlayRequest("http://h/1.ts", StreamKind.Live, "One"), new NowPlaying("k", 1, "One", null, "News"));
        await Pump(100);
        var frozen = angle();
        await Pump(400);
        Assert.Contains("playing", window.Classes);
        Assert.Equal(frozen, angle()); // a stream plays: the icon is static ...
        Assert.True(spinner.IsEffectivelyVisible); // ... but still there, with its caption

        shell.Player.Stop();
        await Pump(400);
        Assert.DoesNotContain("playing", window.Classes);
        Assert.NotEqual(frozen, angle()); // it spins again once playback stops
        window.Close();
    }

    [AvaloniaFact]
    public async Task Skeleton_Pulses_OnlyWhileNothingPlays()
    {
        var (window, shell, cat) = await Open();
        using var _c = cat;
        var skeleton = new Border { Classes = { "skeleton" }, Width = 40, Height = 12 };
        var host = new Window { Content = skeleton, Width = 100, Height = 50 };
        host.Show();

        await Pump(400);
        Assert.NotEqual(0.7, skeleton.Opacity); // the pulse is running
        host.Classes.Add("playing");
        await Pump(100);
        var frozen = skeleton.Opacity;
        await Pump(400);
        Assert.Equal(frozen, skeleton.Opacity);
        Assert.Equal(0.7, frozen);
        host.Close();
        window.Close();
        _ = shell;
    }
}
