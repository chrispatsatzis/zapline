using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

/// <summary>The "Choose guide channel" panel (Task 12). <see cref="ShowAsync"/> hosts it in a flyout under any control.</summary>
public partial class GuideMatchPanel : UserControl
{
    public GuideMatchPanel()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Keeps the flyout inside the window (visual review V15/V16): it opens under the anchor, aligned to its right edge when the
    /// panel would run past the window's right side, above the anchor when there is more room there, and the result list shrinks to
    /// the room that is left. A popup is positioned against the screen, so without this it hangs out of a small window.
    /// </summary>
    internal static PlacementMode Fit(Control anchor, GuideMatchPanel panel)
    {
        if (TopLevel.GetTopLevel(anchor) is not { } top || anchor.TranslatePoint(default, top) is not { } origin)
        {
            return PlacementMode.BottomEdgeAlignedLeft;
        }

        const double Chrome = 250; // the panel without its result list
        var below = top.Bounds.Height - (origin.Y + anchor.Bounds.Height) - 12;
        var above = origin.Y - 12;
        var useAbove = below < Chrome + 160 && above > below;
        var room = useAbove ? above : below;
        panel.ResultsScroll.Height = Math.Clamp(room - Chrome, 96, 320);
        var alignRight = origin.X + panel.Width + 24 > top.Bounds.Width;
        return (useAbove, alignRight) switch
        {
            (false, false) => PlacementMode.BottomEdgeAlignedLeft,
            (false, true) => PlacementMode.BottomEdgeAlignedRight,
            (true, false) => PlacementMode.TopEdgeAlignedLeft,
            _ => PlacementMode.TopEdgeAlignedRight,
        };
    }

    /// <summary>Loads the panel's state, then shows it in a flyout anchored to <paramref name="anchor"/>; a choice closes it.</summary>
    public static async Task ShowAsync(Control anchor, GuideMatchViewModel match)
    {
        await match.InitializeAsync();
        var panel = new GuideMatchPanel { DataContext = match };
        var flyout = new Flyout { Content = panel, Placement = Fit(anchor, panel) };
        match.Closed += flyout.Hide;
        flyout.Closed += (_, _) => match.Closed -= flyout.Hide;
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.Post(() => panel.SearchBox.Focus());
    }
}
