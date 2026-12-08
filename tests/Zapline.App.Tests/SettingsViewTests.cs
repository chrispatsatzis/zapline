using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Views;

namespace Zapline.App.Tests;

public sealed class SettingsViewTests
{
    /// <summary>The section titles the page renders.</summary>
    internal static readonly string[] Sections = ["Sources", "Playback", "Guide", "Library", "About"];

    [AvaloniaFact]
    public async Task RendersEverySection_TheRailItemIsChecked()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        foreach (var section in Sections)
        {
            Assert.Contains(section, texts);
        }

        Assert.True(window.GetVisualDescendants().OfType<RadioButton>().Single(r => r.Name == "SettingsNav").IsChecked);
        window.Close();
    }

    /// <summary>V26: the Guide card's content fills the card instead of stopping at a fixed width.</summary>
    [AvaloniaFact]
    public async Task GuideCard_ContentFillsTheCard()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        var card = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "GuideCard");
        var panel = card.GetVisualDescendants().OfType<GuideSettingsPanel>().Single();
        var inner = card.Bounds.Width - card.Padding.Left - card.Padding.Right - card.BorderThickness.Left - card.BorderThickness.Right;
        Assert.True(panel.Bounds.Width >= inner - 0.5, $"panel {panel.Bounds.Width} in a card with {inner} to fill");
        window.Close();
    }

    [AvaloniaFact]
    public async Task CtrlSeven_OpensSettings_AndLeavesFullscreen()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(lib.Shell.Player.IsFullscreen);

        window.KeyPressQwerty(PhysicalKey.Digit7, RawInputModifiers.Control);
        await TestCatalog.Until(() => lib.Shell.IsSettingsPage);
        Assert.False(lib.Shell.Player.IsFullscreen);
        window.Close();
    }
}
