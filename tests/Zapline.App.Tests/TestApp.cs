using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Controls;

[assembly: AvaloniaTestApplication(typeof(Zapline.App.Tests.TestApp))]

namespace Zapline.App.Tests;

/// <summary>Headless Avalonia with the real App resources (Midnight, Fluent), so views load their styles.
/// Avalonia.Skia comes transitively through Avalonia.Desktop (via the App project reference).</summary>
public static class TestApp
{
    // Real Skia drawing (not the headless stub) so bitmaps decode and frames can be captured for layout checks.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Zapline.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed class HeadlessSmokeTests
{
    [AvaloniaFact]
    public void Window_CanBeCreatedHeadless()
    {
        var window = new Window { Width = 200, Height = 100 };
        window.Show();
        Assert.True(window.IsVisible);
        window.Close();
    }
}
