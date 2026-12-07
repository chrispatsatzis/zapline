using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>Review I1: a catalog swap replaces the list's ItemsSource, recycling the focused row; the arrow keys must keep working.</summary>
public sealed class LiveFocusTests
{
    private static async Task<(TestCatalog Cat, ShellViewModel Shell, MainWindow Window, ListBox List)> OpenAsync()
    {
        var cat = await TestCatalog.CreateAsync(200, groups: 5);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is { IsListLoading: false });
        ListBox? list = null;
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            list ??= window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "ChannelList");
            return list is not null && list.GetRealizedContainers().Any() && window.FocusManager?.GetFocusedElement() is ListBoxItem;
        });
        return (cat, shell, window, list!);
    }

    private static bool FocusIsOnARowOf(Window window, ListBox list) =>
        window.FocusManager?.GetFocusedElement() is ListBoxItem item && list.IsVisualAncestorOf(item);

    [AvaloniaFact]
    public async Task AfterACatalogSwap_FocusIsBackOnARow_AndDownMovesTheSelection()
    {
        var (cat, shell, window, list) = await OpenAsync();
        using var _c = cat;
        using var _s = shell;

        await shell.Live!.ReloadAsync(); // what a catalog swap does
        await TestCatalog.Until(() =>
        {
            window.UpdateLayout();
            return FocusIsOnARowOf(window, list);
        });
        var before = list.SelectedIndex;
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        await TestCatalog.SettleAsync();

        Assert.True(list.SelectedIndex > before, $"Down did nothing: selection {before} -> {list.SelectedIndex}"); // from the focused first row
        window.Close();
    }

    [AvaloniaFact]
    public async Task AfterACatalogSwap_TheFilterBoxKeepsItsFocus()
    {
        var (cat, shell, window, list) = await OpenAsync();
        using var _c = cat;
        using var _s = shell;
        var filter = window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "FilterBox");
        filter.Focus();
        Assert.Same(filter, window.FocusManager?.GetFocusedElement());

        await shell.Live!.ReloadAsync();
        for (var i = 0; i < 5; i++)
        {
            await TestCatalog.SettleAsync();
            window.UpdateLayout();
        }

        Assert.Same(filter, window.FocusManager?.GetFocusedElement());
        window.Close();
    }
}
