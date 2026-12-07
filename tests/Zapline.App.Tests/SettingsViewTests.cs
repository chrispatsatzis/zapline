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
