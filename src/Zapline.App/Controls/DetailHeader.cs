using Avalonia;
using Avalonia.Data.Converters;

namespace Zapline.App.Controls;

/// <summary>Sizes the Movies/Series detail header by aspect: a 16:9 backdrop up to the detail column's reading width (review M5).</summary>
public static class DetailHeader
{
    /// <summary>The detail column never reads wider than this.</summary>
    public const double MaxWidth = 880;

    private static double Backdrop(double width) => Math.Clamp(Math.Min(width, MaxWidth) * 9 / 16, 160, 360);

    public static readonly IValueConverter BackdropHeight = new FuncValueConverter<double, double>(w => Backdrop(w));

    /// <summary>The header grid is the backdrop plus the part of the poster that hangs below it.</summary>
    public static readonly IValueConverter HeaderHeight = new FuncValueConverter<double, double>(w => Backdrop(w) + 60);

    /// <summary>The fade that blends the backdrop's lower part into the surface.</summary>
    public static readonly IValueConverter FadeMargin = new FuncValueConverter<double, Thickness>(w => new Thickness(0, Backdrop(w) - 120, 0, 0));
}
