using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Views;

namespace Zapline.App.Tests;

/// <summary>What differs on macOS: ⌘ as the command key, and a fullscreen the user asks for (the green button).</summary>
public sealed class MacOSWindowTests
{
    [Fact]
    public void TheCommandKey_IsCtrl_AndOnMacOSAlsoCmd()
    {
        var mac = OperatingSystem.IsMacOS();

        Assert.True(Shortcut.IsCommand(KeyModifiers.Control));
        Assert.Equal(mac, Shortcut.IsCommand(KeyModifiers.Meta));
        Assert.True(Shortcut.IsCommand(KeyModifiers.Control | KeyModifiers.Shift, KeyModifiers.Shift)); // Ctrl+Shift+S
        Assert.Equal(mac, Shortcut.IsCommand(KeyModifiers.Meta | KeyModifiers.Shift, KeyModifiers.Shift)); // ⌘⇧S
        Assert.False(Shortcut.IsCommand(KeyModifiers.Control | KeyModifiers.Shift)); // exactly: Ctrl+Shift+F isn't Ctrl+F
        Assert.False(Shortcut.IsCommand(KeyModifiers.Control | KeyModifiers.Meta));
        Assert.False(Shortcut.IsCommand(KeyModifiers.None));

        Assert.True(Shortcut.HasCommand(KeyModifiers.Control | KeyModifiers.Shift)); // Ctrl+Enter in search: fullscreen
        Assert.Equal(mac, Shortcut.HasCommand(KeyModifiers.Meta | KeyModifiers.Shift)); // ⌘↩
        Assert.False(Shortcut.HasCommand(KeyModifiers.Shift | KeyModifiers.Alt));
    }

    [AvaloniaFact]
    public async Task CmdF_OpensSearch_AndCmd7_OpensSettings_OnMacOS()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "⌘ is the command key on macOS only");
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Meta);
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.GetVisualDescendants().OfType<TextBox>().First(t => t.Name == "SearchBox").IsFocused);
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(PhysicalKey.Digit7, RawInputModifiers.Meta);
        await TestCatalog.Until(() => lib.Shell.IsSettingsPage);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AWindowFullscreen_IsThePlayers_ExceptOnMacOS_WhereThePagesStay()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.WindowState = WindowState.FullScreen;
        Dispatcher.UIThread.RunJobs();

        if (!OperatingSystem.IsMacOS())
        {
            Assert.True(lib.Shell.Player.IsFullscreen); // Windows: only the player makes the window fullscreen
            window.Close();
            return;
        }

        Assert.False(lib.Shell.Player.IsFullscreen);

        // The player's own fullscreen works inside it, and leaving it comes back to the pages, still fullscreen.
        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        lib.Shell.Player.IsFullscreen = false;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(WindowState.FullScreen, window.WindowState);

        // Leaving the window's fullscreen ends the player's too.
        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        window.WindowState = WindowState.Normal;
        Dispatcher.UIThread.RunJobs();
        Assert.False(lib.Shell.Player.IsFullscreen);
        window.Close();
    }
}
