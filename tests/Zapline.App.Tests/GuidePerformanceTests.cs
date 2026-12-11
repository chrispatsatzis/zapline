using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Zapline.App.Controls;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>Spec §8 budgets for the Guide and for Live with guide data, at the real catalog size. Headless Skia.</summary>
[Trait("Category", "Timing")]
public sealed class GuidePerformanceTests
{
    private const int RealChannels = 25_576;
    private const int RealGroups = 462;
    private const int GuideChannels = 3_000;
    private const int MaxRealized = 60;

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static long Median(List<long> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    private static Task Laid(Window window, Func<bool> condition, int timeoutMs = 5000) =>
        TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return condition();
        }, timeoutMs);

    private static async Task<(TestCatalog Cat, ShellViewModel Shell, MainWindow Window)> OpenAsync()
    {
        var cat = await TestCatalog.CreateAsync(RealChannels, RealGroups);
        await TestGuide.AddAsync(cat.Repo.Database, GuideChannels, DateTimeOffset.UtcNow.AddHours(-24), 48);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        return (cat, shell, window);
    }

    private static IEnumerable<GuideRowStrip> PaintedStrips(Window window) =>
        window.GetVisualDescendants().OfType<GuideRowStrip>().Where(s => s.Programmes is { Count: > 0 });

    [AvaloniaFact]
    public async Task Live_WithGuideData_OpensWithinBudget_AndShowsNow()
    {
        var (cat, shell, window) = await OpenAsync();
        using var _c = cat;
        var sw = Stopwatch.StartNew();
        await shell.StartAsync();
        ListBox? list = null;
        await Laid(window, () =>
        {
            list ??= window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "ChannelList");
            return list?.GetRealizedContainers().Select(c => c.DataContext).OfType<ChannelItem>().Any(i => i.IsLoaded) == true;
        }, 10_000);
        window.CaptureRenderedFrame();
        var open = sw.ElapsedMilliseconds;
        await Laid(window, () => list!.GetRealizedContainers().Select(c => c.DataContext).OfType<ChannelItem>().Count(i => i.HasNow) >= 5);
        var withNow = sw.ElapsedMilliseconds;
        Log($"live open -> first row: {open} ms; -> now-titles on screen: {withNow} ms");

        Assert.True(open < 2000, $"{open} ms");
        Assert.True(withNow < 2000, $"{withNow} ms"); // the budget covers the now-titles, not just the first row
        window.Close();
        shell.Dispose();
    }

    [AvaloniaFact]
    public async Task Guide_OpenScrollRowsAndTime_WithinBudget()
    {
        var (cat, shell, window) = await OpenAsync();
        using var _c = cat;
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false }, 10_000);
        var open = new List<long>();
        var rowsToEnd = new List<long>();
        var time = new List<long>();
        for (var run = 0; run < 3; run++)
        {
            var sw = Stopwatch.StartNew();
            await shell.ShowGuideCommand.ExecuteAsync(null);
            await Laid(window, () => PaintedStrips(window).Any());
            window.CaptureRenderedFrame();
            open.Add(sw.ElapsedMilliseconds);

            var guide = (GuideViewModel)shell.CurrentPage!;
            var rows = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "GuideRows");

            var first = PaintedStrips(window).First();
            var before = first.Programmes;
            sw.Restart();
            guide.ScrollMinutes += 12 * 60;
            await Laid(window, () => !ReferenceEquals(first.Programmes, before));
            window.CaptureRenderedFrame();
            time.Add(sw.ElapsedMilliseconds);

            sw.Restart();
            rows.ScrollIntoView(RealChannels - 1);
            await Laid(window, () => rows.ContainerFromIndex(RealChannels - 1)?.DataContext is ChannelItem { IsLoaded: true, Programmes: not null });
            window.CaptureRenderedFrame();
            rowsToEnd.Add(sw.ElapsedMilliseconds);
            var realized = rows.GetRealizedContainers().Count();
            Log($"run {run}: open {open[^1]} ms, 12 h time scroll {time[^1]} ms, rows to end {rowsToEnd[^1]} ms, realized {realized}, pages {guide.Channels!.PagesRequested}");
            Assert.InRange(realized, 1, MaxRealized);

            shell.ShowLiveCommand.Execute(null);
            await TestCatalog.SettleAsync();
        }

        Assert.True(Median(open) < 1500, $"open median {Median(open)} ms");
        Assert.True(Median(time) < 300, $"time scroll median {Median(time)} ms");
        Assert.True(Median(rowsToEnd) < 750, $"rows to end median {Median(rowsToEnd)} ms");
        window.Close();
        shell.Dispose();
    }
}
