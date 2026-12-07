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

    /// <summary>Loads the panel's state, then shows it in a flyout anchored to <paramref name="anchor"/>; a choice closes it.</summary>
    public static async Task ShowAsync(Control anchor, GuideMatchViewModel match)
    {
        await match.InitializeAsync();
        var panel = new GuideMatchPanel { DataContext = match };
        var flyout = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
        match.Closed += flyout.Hide;
        flyout.Closed += (_, _) => match.Closed -= flyout.Hide;
        flyout.ShowAt(anchor);
        Dispatcher.UIThread.Post(() => panel.SearchBox.Focus());
    }
}
