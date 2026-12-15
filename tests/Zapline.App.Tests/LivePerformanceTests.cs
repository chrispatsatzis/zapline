using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>
/// UI budgets at the real catalog size (25,576 channels in 462 groups, the europe.m3u shape). Headless Skia, so the
/// timings bound layout, binding and DB cost, not GPU cost. Each test prints its numbers for the review record.
/// </summary>
public sealed class LivePerformanceTests
{
    private const int RealChannels = 25_576;
    private const int RealGroups = 462;
    private const int MaxRealized = 60;

    private sealed record Session(MainWindow Window, ShellViewModel Shell, TestCatalog Cat, FakePlayer Player, ListBox List, long OpenMs,
        bool OwnsCatalog = true) : IDisposable
    {
        public LiveViewModel Live => Shell.Live!;

        public void Dispose()
        {
            Window.Close();
            Shell.Dispose();
            if (OwnsCatalog)
            {
                Cat.Dispose();
            }
        }
    }

    /// <summary>Wall-clock budgets are judged on the median of this many runs, so one noisy run on a busy machine can't fail them.</summary>
    private const int Runs = 3;

    /// <summary>
    /// GitHub's macOS runners are shared VMs that run headless Avalonia about 2.5 times slower than an Apple silicon Mac
    /// (20 PageDowns: a median of 2433 ms there, 980 ms on an M4), so there the budgets are three times as long. That still
    /// catches a real regression; Windows CI and local runs keep the budgets as written. The preview debounce is scaled too:
    /// a single PageDown can take longer than 300 ms there, and the row it stopped on is then previewed mid-burst.
    /// </summary>
    private static readonly int BudgetScale =
        OperatingSystem.IsMacOS() && string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) ? 3 : 1;

    private static void AssertWithinBudget(long median, long budgetMs) =>
        Assert.True(median < budgetMs * BudgetScale, $"median {median} ms, budget {budgetMs * BudgetScale} ms");

    private static long Median(List<long> values)
    {
        values.Sort();
        return values[values.Count / 2];
    }

    /// <summary>One catalog, <see cref="Runs"/> fresh windows on it; each run returns its measured milliseconds. Returns the median.</summary>
    private static async Task<long> MedianOfRunsAsync(Func<Session, Task<long>> run, int channels = RealChannels)
    {
        using var cat = await TestCatalog.CreateAsync(channels, RealGroups);
        var times = new List<long>();
        for (var i = 0; i < Runs; i++)
        {
            using var s = await OpenAsync(cat, ownsCatalog: false);
            times.Add(await run(s));
        }

        Log($"runs: {string.Join(", ", times)} ms");
        return Median(times);
    }

    private static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    private static ChannelItem? FirstLoadedRow(ListBox list) =>
        list.GetRealizedContainers().Select(c => c.DataContext).OfType<ChannelItem>().FirstOrDefault(i => i.IsLoaded);

    private static int Realized(ListBox list) => list.GetRealizedContainers().Count();

    /// <summary>Waits for a condition on the laid-out tree (layout is flushed before every check).</summary>
    private static Task Laid(Window window, Func<bool> condition, int timeoutMs = 3000) =>
        TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return condition();
        }, timeoutMs);

    private static async Task<Session> OpenAsync(int channels = RealChannels) =>
        await OpenAsync(await TestCatalog.CreateAsync(channels, RealGroups), ownsCatalog: true);

    private static async Task<Session> OpenAsync(TestCatalog cat, bool ownsCatalog)
    {
        var player = new FakePlayer();
        var timings = new LiveTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(300 * BudgetScale), TimeSpan.FromMilliseconds(300),
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5));
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(player, null), TestHttp.Client(), TimeProvider.System, timings);
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();

        var sw = Stopwatch.StartNew();
        await shell.StartAsync();
        ListBox? list = null;
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            list ??= window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "ChannelList");
            return list is not null && FirstLoadedRow(list) is not null;
        }, 10_000);
        window.CaptureRenderedFrame();
        return new Session(window, shell, cat, player, list!, sw.ElapsedMilliseconds, ownsCatalog);
    }

    [AvaloniaFact]
    public async Task Open_ShowsRowsQuickly_AndVirtualizes()
    {
        var median = await MedianOfRunsAsync(s =>
        {
            var pages = s.Live.Channels!.PagesRequested;
            Log($"open -> first loaded row: {s.OpenMs} ms, realized {Realized(s.List)}, pages {pages}");
            Assert.InRange(Realized(s.List), 1, MaxRealized);
            Assert.True(pages <= 2, $"{pages} pages");
            return Task.FromResult(s.OpenMs);
        });

        AssertWithinBudget(median, 2000);
    }

    [AvaloniaFact]
    public async Task ScrollToEnd_LoadsOnlyTheNeededPages()
    {
        var median = await MedianOfRunsAsync(async s =>
        {
            var sw = Stopwatch.StartNew();
            s.List.ScrollIntoView(RealChannels - 1);
            await Laid(s.Window, () => s.List.ContainerFromIndex(RealChannels - 1)?.DataContext is ChannelItem { IsLoaded: true });
            s.Window.CaptureRenderedFrame();
            sw.Stop();

            var pages = s.Live.Channels!.PagesRequested;
            Log($"scroll to row {RealChannels - 1}: {sw.ElapsedMilliseconds} ms, realized {Realized(s.List)}, pages {pages}");
            Assert.InRange(Realized(s.List), 1, MaxRealized);
            Assert.True(pages <= 4, $"{pages} pages");
            return sw.ElapsedMilliseconds;
        });

        AssertWithinBudget(median, 750);
    }

    [AvaloniaFact]
    public async Task Filter_RendersMatchesWithinBudget()
    {
        var median = await MedianOfRunsAsync(async s =>
        {
            var sw = Stopwatch.StartNew();
            s.Live.FilterText = "channel 2557"; // Channel 2557 and 25570..25575
            await Laid(s.Window, () => s.Live.Channels?.Count == 7 && FirstLoadedRow(s.List)?.Name == "Channel 2557");
            s.Window.CaptureRenderedFrame();
            sw.Stop();

            Log($"filter -> 7 rows rendered: {sw.ElapsedMilliseconds} ms");
            Assert.Equal("7 channels", s.Live.ListCountText);
            return sw.ElapsedMilliseconds;
        });

        AssertWithinBudget(median, 500);
    }

    [AvaloniaFact]
    public async Task CategorySwitch_IsFast()
    {
        var median = await MedianOfRunsAsync(async s =>
        {
            var category = s.Live.Categories.First(c => c.Key == "Group 7");

            var sw = Stopwatch.StartNew();
            s.Live.SelectedCategory = category;
            await Laid(s.Window, () => s.Live.Channels?.Query.CategoryKey == "Group 7" && FirstLoadedRow(s.List) is { CategoryKey: "Group 7" });
            s.Window.CaptureRenderedFrame();
            sw.Stop();

            Log($"category switch ({category.Count} channels): {sw.ElapsedMilliseconds} ms");
            Assert.Equal(category.Count, s.Live.Channels!.Count);
            return sw.ElapsedMilliseconds;
        });

        AssertWithinBudget(median, 300);
    }

    [AvaloniaFact]
    public async Task PageDownBurst_StaysResponsive_AndPreviewsOnlyTheLastRow()
    {
        var median = await MedianOfRunsAsync(async s =>
        {
            Assert.True(s.List.GetRealizedContainers().First().Focus());

            // Keys are raised on the focused element, not with KeyPressQwerty: that helper force-renders up to 20 frames
            // per key while async work is pending, which would time the headless renderer instead of the UI thread.
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 20; i++)
            {
                var focused = (Interactive?)s.Window.FocusManager?.GetFocusedElement() ?? s.List;
                focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageDown, KeyModifiers = KeyModifiers.None, Source = focused });
                Dispatcher.UIThread.RunJobs();
            }

            s.Window.UpdateLayout();
            s.Window.CaptureRenderedFrame();
            sw.Stop();
            await TestCatalog.Until(() => s.Player.Loads.Count == 1);
            await Task.Delay(500);
            Dispatcher.UIThread.RunJobs();

            Log($"20x PageDown: {sw.ElapsedMilliseconds} ms, selected row {s.Live.SelectedChannel?.Index}, realized {Realized(s.List)}");
            Assert.True(s.Live.SelectedChannel?.Index > 100, $"selected {s.Live.SelectedChannel?.Index}");
            Assert.InRange(Realized(s.List), 1, MaxRealized);
            Assert.Single(s.Player.Loads); // the preview debounce: only where the burst stopped loads
            return sw.ElapsedMilliseconds;
        });

        AssertWithinBudget(median, 2000);
    }

    [AvaloniaFact]
    public async Task Huge_200k_ScrollToEnd_OptIn()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ZAPLINE_SLOW") == "1", "set ZAPLINE_SLOW=1 to run the 200k-channel check (spec §1 goal 2)");
        using var s = await OpenAsync(200_000);

        var sw = Stopwatch.StartNew();
        s.List.ScrollIntoView(199_999);
        await Laid(s.Window, () => s.List.ContainerFromIndex(199_999)?.DataContext is ChannelItem { IsLoaded: true }, 10_000);
        sw.Stop();

        Log($"200k: open {s.OpenMs} ms, scroll to end {sw.ElapsedMilliseconds} ms, realized {Realized(s.List)}");
        Assert.InRange(Realized(s.List), 1, MaxRealized);
    }
}
