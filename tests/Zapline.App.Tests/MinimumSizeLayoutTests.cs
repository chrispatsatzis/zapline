using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>Visual-review fix V28: at the 980 px minimum window the preview column must stay usable.</summary>
public sealed class MinimumSizeLayoutTests
{
    [AvaloniaFact]
    public async Task AtMinimumWindowSize_DetailRowWrapsTheActionsAndKeepsTheTitleReadable()
    {
        using var cat = await TestCatalog.CreateAsync(200, 5);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 980, Height = 600 };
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

        var row = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "DetailRow");
        var actions = row.Children.OfType<StackPanel>().First(c => c.Name == "DetailActions");
        var title = row.Children.OfType<StackPanel>().First(c => c.Name != "DetailActions");

        Assert.Contains("compact", row.Classes);
        Assert.True(row.Bounds.Width >= 280, $"detail row {row.Bounds.Width}");     // 340 px column minus its 24 px margins
        Assert.True(title.Bounds.Width >= 150, $"title column {title.Bounds.Width}");
        Assert.True(actions.Bounds.Top >= title.Bounds.Bottom, "actions sit under the title");
        Assert.True(actions.Bounds.Right <= row.Bounds.Width + 0.5, "actions stay inside the column");
        window.Close();
    }
}
