using Avalonia;
using Avalonia.Data.Converters;

namespace Zapline.App.Controls;

/// <summary>
/// U1: in the VOD player view the stats panel and the volume indicator start below the VOD top bar
/// (<c>VodChrome</c>'s TopBar: 8 px margin + 64 px height), in the window and in fullscreen alike.
/// </summary>
public static class VodOffsets
{
    public const double TopBarBottom = 8 + 64;

    public static readonly IValueConverter StatsMargin =
        new FuncValueConverter<bool, Thickness>(vod => new Thickness(12, vod ? TopBarBottom + 12 : 12, 12, 12));

    public static readonly IValueConverter VolumeMargin =
        new FuncValueConverter<bool, Thickness>(vod => new Thickness(0, vod ? TopBarBottom + 12 : 24, 0, 0));
}
