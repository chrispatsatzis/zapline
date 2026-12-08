using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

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

    // Visual review V8: the hidden seek thumb still took its 16 px out of the track and left a hole in it.
    [AvaloniaFact]
    public void SeekBar_HiddenThumbTakesNoRoomInTheTrack()
    {
        var seek = new Slider { Classes = { "seek" }, Minimum = 0, Maximum = 1, Value = 0.5, Width = 400 };
        var window = new Window { Content = seek, Width = 500, Height = 100 };
        window.Show();
        window.UpdateLayout();

        var thumb = seek.GetVisualDescendants().OfType<Thumb>().First();
        Assert.Equal(0, thumb.Bounds.Width);
        window.Close();
    }
}
