using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Controls;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core.Models;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class GuideGridTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 5, 11, 0, 0, TimeSpan.Zero);

    private static ProgrammeInfo P(int fromMinutes, int toMinutes, string title) =>
        new(T.AddMinutes(fromMinutes), T.AddMinutes(toMinutes), title, null);

    [Fact]
    public void Layout_ClipsToTheView_AndHitTests()
    {
        var programmes = new[] { P(0, 60, "A"), P(60, 120, "B"), P(120, 300, "C"), P(400, 460, "Later") };

        var boxes = GuideRowStrip.Layout(programmes, T.AddMinutes(30), 180, new Size(900, 64)).ToList(); // 5 px per minute

        Assert.Equal(["A", "B", "C"], boxes.Select(b => b.Programme.Title));
        Assert.Equal(new Rect(1, 4, 148, 56), boxes[0].Box);
        Assert.Equal(new Rect(151, 4, 298, 56), boxes[1].Box);
        Assert.Equal(new Rect(451, 4, 448, 56), boxes[2].Box);
        Assert.Equal("B", GuideRowStrip.HitTest(programmes, T.AddMinutes(30), 180, new Size(900, 64), new Point(200, 20))?.Title);
        Assert.Null(GuideRowStrip.HitTest(programmes, T.AddMinutes(30), 180, new Size(900, 64), new Point(200, 1)));
    }

    [AvaloniaFact]
    public async Task GuidePage_FromTheRail_RendersVirtualizedRows_AndHandsOffToLive()
    {
        var cat = await TestCatalog.CreateAsync(2000, groups: 20);
        using var _c = cat;
        await TestGuide.AddAsync(cat.Repo.Database, 50, DateTimeOffset.UtcNow.AddHours(-2), 8);
        var player = new FakePlayer();
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(player, null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });

        await shell.ShowGuideCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.True(shell.IsGuidePage);
        Assert.True(shell.ShowNavigation);
        var rows = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "GuideRows");
        await TestCatalog.Until(() => rows.GetRealizedContainers().Any());
        Assert.InRange(rows.GetRealizedContainers().Count(), 5, 30);
        await TestCatalog.Until(() => window.GetVisualDescendants().OfType<GuideRowStrip>().Any(s => s.Programmes is { Count: > 0 }));
        using (var frame = window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame); // the strips and the ruler render without throwing
        }

        var guide = (GuideViewModel)shell.CurrentPage!;
        await TestCatalog.Until(() => guide.SelectedChannel is { IsLoaded: true });
        guide.WatchCommand.Execute(null);

        await TestCatalog.Until(() => shell.IsLivePage && shell.Player.IsFullscreen && player.Loads.Count > 0);
        Assert.Equal(guide.SelectedChannel!.Name, shell.Live!.Detail?.Name);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Ruler_AndRowStrips_ShareTheSameTimeAxis()
    {
        var cat = await TestCatalog.CreateAsync(200, groups: 5);
        using var _c = cat;
        await TestGuide.AddAsync(cat.Repo.Database, 20, DateTimeOffset.UtcNow.AddHours(-2), 8);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        await shell.ShowGuideCommand.ExecuteAsync(null);
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return window.GetVisualDescendants().OfType<GuideRowStrip>().Any(s => s.Bounds.Width > 0);
        });

        // Measure a keyboard-focused row (the Guide focuses one on open): its focus border once moved its strip 1 px off
        // the ruler. Focus it here rather than wait for the Guide's posted focus, which may land on the list instead.
        var row = window.GetVisualDescendants().OfType<ListBoxItem>().First(i => i.GetVisualDescendants().OfType<GuideRowStrip>().Any(s => s.Bounds.Width > 0));
        row.Focus(NavigationMethod.Directional);
        window.UpdateLayout();
        Assert.Contains(":focus-visible", row.Classes);

        var ruler = window.GetVisualDescendants().OfType<GuideTimeRuler>().First();
        var strip = row.GetVisualDescendants().OfType<GuideRowStrip>().First();
        var rulerLeft = ruler.TranslatePoint(new Point(0, 0), window)!.Value.X;
        var stripLeft = strip.TranslatePoint(new Point(0, 0), window)!.Value.X;

        // Same left edge and width, so a tick and a block edge for the same minute land on the same pixel (the now line too).
        Assert.Equal(rulerLeft, stripLeft, 0.5);
        Assert.Equal(ruler.Bounds.Width, strip.Bounds.Width, 0.5);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Guide_Opens_WithKeyboardFocusInTheRows_SoArrowsWorkAtOnce()
    {
        var cat = await TestCatalog.CreateAsync(200, groups: 5);
        using var _c = cat;
        await TestGuide.AddAsync(cat.Repo.Database, 20, DateTimeOffset.UtcNow.AddHours(-2), 8);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        await shell.ShowGuideCommand.ExecuteAsync(null);
        var rows = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "GuideRows");

        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return window.FocusManager?.GetFocusedElement() is Visual f && (f == rows || rows.IsVisualAncestorOf(f));
        });
        window.Close();
    }

    [AvaloniaFact]
    public async Task ReloadingTheRows_DoesNotTakeFocusFromTheCategoryPicker()
    {
        var cat = await TestCatalog.CreateAsync(200, groups: 5);
        using var _c = cat;
        await TestGuide.AddAsync(cat.Repo.Database, 20, DateTimeOffset.UtcNow.AddHours(-2), 8);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        await shell.ShowGuideCommand.ExecuteAsync(null);
        var guide = (GuideViewModel)shell.CurrentPage!;
        var rows = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "GuideRows");
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return window.FocusManager?.GetFocusedElement() is Visual f && rows.IsVisualAncestorOf(f);
        });
        var picker = window.GetVisualDescendants().OfType<ComboBox>().First(c => c.Name == "GuideCategory");
        picker.Focus();
        Assert.Same(picker, window.FocusManager?.GetFocusedElement());

        var scrolled = false;
        guide.ScrollToIndexRequested += _ => scrolled = true;
        guide.SelectedCategory = guide.Categories.Last(); // a provider category with channels: // reloads the rows and asks for a scroll
        await TestCatalog.Until(() => scrolled);
        for (var i = 0; i < 5; i++)
        {
            await TestCatalog.SettleAsync();
            window.UpdateLayout();
        }

        Assert.Same(picker, window.FocusManager?.GetFocusedElement());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Header_KeepsItsHeight_ForVeryLongTitlesAndDescriptions()
    {
        var cat = await TestCatalog.CreateAsync(200, groups: 5);
        using var _c = cat;
        await TestGuide.AddAsync(cat.Repo.Database, 20, DateTimeOffset.UtcNow.AddHours(-2), 8);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        await shell.ShowGuideCommand.ExecuteAsync(null);
        var guide = (GuideViewModel)shell.CurrentPage!;
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return guide.SelectedChannel is { IsLoaded: true } && window.GetVisualDescendants().OfType<GuideTimeRuler>().Any(r => r.Bounds.Width > 0);
        });
        var ruler = window.GetVisualDescendants().OfType<GuideTimeRuler>().First();
        var before = ruler.TranslatePoint(new Point(0, 0), window)!.Value.Y;

        var title = string.Join(' ', Enumerable.Repeat("An extremely long programme title", 8));
        var desc = string.Join(' ', Enumerable.Repeat("A very long description that goes on and on.", 20));
        var now = DateTimeOffset.UtcNow;
        guide.Select(guide.SelectedChannel!, new ProgrammeInfo(now.AddMinutes(-10), now.AddMinutes(20), title, desc));
        window.UpdateLayout();

        Assert.Equal(before, ruler.TranslatePoint(new Point(0, 0), window)!.Value.Y, 0.5);
        window.Close();
    }

    [AvaloniaFact]
    public async Task NoGuideMessage_SitsOnAnOpaqueCard()
    {
        var cat = await TestCatalog.CreateAsync(50, groups: 5);
        using var _c = cat;
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        await shell.ShowGuideCommand.ExecuteAsync(null);
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return window.GetVisualDescendants().OfType<Border>().Any(b => b.Name == "NoGuideCard" && b.IsVisible);
        });

        var card = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "NoGuideCard");
        var fill = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(card.Background);
        Assert.Equal(255, fill.Color.A);
        window.Close();
    }
}
