using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;

namespace Zapline.App.Tests;

public sealed class ControlsStyleTests
{
    [AvaloniaFact]
    public void AppResourcesAndControlStyles_LoadAndResolveMidnightTokens()
    {
        var app = Application.Current!;
        Assert.True(app.TryFindResource("SurfaceCardBrush", app.ActualThemeVariant, out var card));
        Assert.IsAssignableFrom<IBrush>(card);

        var button = new Button { Content = "x" };
        var list = new ListBoxItem { Content = "y" };
        var window = new Window { Content = new StackPanel { Children = { button, list, new TextBox(), new ScrollViewer() } } };
        window.Show(); // applies the Controls.axaml styles and templates; a bad StaticResource or XAML error throws here
        window.UpdateLayout();

        Assert.True(button.IsMeasureValid);
        Assert.True(button.TryFindResource("TextPrimaryBrush", button.ActualThemeVariant, out var text));
        Assert.Equal(Color.Parse("#E6E9EF"), ((ISolidColorBrush)text!).Color);
        window.Close();
    }
}
