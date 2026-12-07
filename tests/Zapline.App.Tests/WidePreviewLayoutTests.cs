using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>User report: on a maximized 2560×1440 window the preview stopped at 1100 px and left empty space on the right.</summary>
public sealed class WidePreviewLayoutTests
{
    [AvaloniaTheory]
    [InlineData(2560, 1400)]
    [InlineData(3840, 2100)]
    [InlineData(1360, 820)]
    public async Task Preview_UsesTheColumn_And_LeavesRoomForTheDetails(int width, int height)
    {
        using var cat = await TestCatalog.CreateAsync(200, 5);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = width, Height = height };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        await shell.Live!.Channels!.EnsurePageAsync(0);
        shell.Live.SelectedChannel = shell.Live.Channels[2];
        await TestCatalog.Until(() => shell.Live.Detail is not null);
        for (var i = 0; i < 5; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        var preview = window.GetVisualDescendants().OfType<DockPanel>().First(d => d.Name == "Preview");
        var slot = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Slot");
        var card = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "NowNextCard");
        var row = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "DetailRow");

        Assert.Equal(slot.Bounds.Width * 9 / 16, slot.Bounds.Height, 0);                       // 16:9
        Assert.Equal(preview.Bounds.Width, row.Bounds.Width, 0);                                // the text uses the full column
        var fillsWidth = Math.Abs(slot.Bounds.Width - preview.Bounds.Width) < 1;
        var heightBound = preview.Bounds.Height - slot.Bounds.Height >= LiveView.DetailsReserve - 1;
        Assert.True(fillsWidth || heightBound, $"slot {slot.Bounds.Width}×{slot.Bounds.Height} in {preview.Bounds.Width}×{preview.Bounds.Height}");
        Assert.True(card.Bounds.Bottom <= preview.Bounds.Height + 0.5, $"now/next card ends at {card.Bounds.Bottom} of {preview.Bounds.Height}");
        var schedule = window.GetVisualDescendants().OfType<DockPanel>().First(d => d.Name == "ScheduleBlock");
        var wide = preview.Bounds.Width >= LiveView.WideLower;
        Assert.Equal(wide ? 2 : 0, Grid.GetColumn(schedule));                                  // beside now/next when wide, under it otherwise
        Assert.Equal(wide ? 0 : 1, Grid.GetRow(schedule));
        if (width >= 2560)
        {
            Assert.True(wide, $"column {preview.Bounds.Width} should be wide");
            Assert.True(slot.Bounds.Width > 1100, $"slot {slot.Bounds.Width} still capped");
        }
        window.Close();
    }
}
