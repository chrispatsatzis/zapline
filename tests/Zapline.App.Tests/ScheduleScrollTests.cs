using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>Today's schedule starts at the current programme, also when the channel arrived while Live was hidden (Guide hand-off).</summary>
public sealed class ScheduleScrollTests
{
    [AvaloniaFact]
    public async Task Schedule_ShowsTheCurrentProgramme_AfterAGuideHandOffAndLeavingFullscreen()
    {
        using var cat = await TestCatalog.CreateAsync(200, 5);
        var clock = new TestClock();
        await TestGuide.AddAsync(cat.Repo.Database, 20, clock.GetUtcNow().AddHours(-30), 80, 30); // half-hourly: the current one is deep in the day
        using var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), clock,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        await shell.ShowGuideCommand.ExecuteAsync(null);
        var guide = (GuideViewModel)shell.CurrentPage!;
        await TestCatalog.Until(() => guide.SelectedChannel is { IsLoaded: true });
        guide.WatchCommand.Execute(null);
        await TestCatalog.Until(() => shell.IsLivePage && shell.Player.IsFullscreen && shell.Live!.Schedule.Any(s => s.IsNow));

        shell.Player.IsFullscreen = false;
        ScrollViewer? scroll = null;
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            scroll ??= window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Name == "ScheduleScroll");
            return scroll is { Bounds.Height: > 0 } && scroll.Offset.Y > 0;
        });

        var list = window.GetVisualDescendants().OfType<ItemsControl>().First(i => i.Name == "ScheduleList");
        var nowIndex = shell.Live!.Schedule.ToList().FindIndex(s => s.IsNow);
        var container = list.ContainerFromIndex(nowIndex)!;
        var top = container.TranslatePoint(default, scroll!)!.Value.Y;
        Assert.InRange(top, 0, scroll!.Bounds.Height - container.Bounds.Height);
        Assert.True(top < scroll.Bounds.Height / 2, $"the current programme sits at {top} of {scroll.Bounds.Height}: nothing after it shows");
        window.Close();
    }
}
