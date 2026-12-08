using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

public sealed class GuideMatchTests
{
    // Visual review V15/V16: the flyout hung out of a small window.
    [AvaloniaTheory]
    [InlineData(10, 10, PlacementMode.BottomEdgeAlignedLeft)]
    [InlineData(500, 10, PlacementMode.BottomEdgeAlignedRight)]
    [InlineData(10, 380, PlacementMode.TopEdgeAlignedLeft)]
    [InlineData(500, 380, PlacementMode.TopEdgeAlignedRight)]
    public void TheFlyout_PlacesItselfInsideTheWindow(double x, double y, PlacementMode expected)
    {
        var anchor = new Button { Content = "Change", Width = 60, Height = 24, Margin = new Thickness(x, y, 0, 0), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        var window = new Window { Width = 600, Height = 420, Content = anchor };
        window.Show();
        window.UpdateLayout();

        Assert.Equal(expected, GuideMatchPanel.Fit(anchor, new GuideMatchPanel()));
        window.Close();
    }

    [AvaloniaFact]
    public async Task LiveDetail_ShowsTheMatch_PickingAnotherUpdatesNowNext()
    {
        var (cat, shell, clock, _) = await ShellGuideTests.OpenWithGuideAsync(channels: 30, guideChannels: 30);
        using var _c = cat;
        using var _s = shell;
        var live = shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[1];
        await TestCatalog.Until(() => live.GuideMatchText == "Channel 1 (automatic)");

        var match = live.OpenGuideMatch();
        await match.InitializeAsync();
        match.Text = "Channel 7";
        await clock.AdvanceAsync(GuideMatchViewModel.Debounce);
        await TestCatalog.Until(() => match.Results.Count == 3); // Channel 7, 17, 27 (the unfiltered list has 30)
        Assert.Equal("Channel 7", match.Results[0].DisplayName); // exact name before "Channel 17", "Channel 27"
        await match.ChooseCommand.ExecuteAsync(match.Results.First(r => r.DisplayName == "Channel 7"));

        await TestCatalog.Until(() => live.GuideMatchText == "Channel 7 (chosen)");
        await TestCatalog.Until(() => live.DetailNowTitle?.StartsWith("Show 7-", StringComparison.Ordinal) == true);
    }

    [AvaloniaFact]
    public async Task NoGuide_AndAutomatic()
    {
        var (cat, shell, clock, _) = await ShellGuideTests.OpenWithGuideAsync(channels: 30, guideChannels: 30);
        using var _c = cat;
        using var _s = shell;
        var live = shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[2];
        await TestCatalog.Until(() => live.GuideMatchText is not null);

        var match = live.OpenGuideMatch();
        await match.InitializeAsync();
        await match.ChooseNoGuideCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => live.GuideMatchText == "No guide (chosen)");
        await TestCatalog.Until(() => live.DetailNowTitle == LiveViewModel.NoProgrammeText);

        match = live.OpenGuideMatch();
        await match.InitializeAsync();
        await match.ChooseAutomaticCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => live.GuideMatchText == "Channel 2 (automatic)");
    }

    [AvaloniaFact]
    public async Task PickingAChannelWithoutProgrammes_StartsAGuideUpdate()
    {
        var (cat, shell, clock, http) = await ShellGuideTests.OpenWithGuideAsync(channels: 30, guideChannels: 30, extraGuideOnlyChannels: 3);
        using var _c = cat;
        using var _s = shell;
        var requests = http.Urls.Count;
        var live = shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[1];
        await TestCatalog.Until(() => live.GuideMatchText is not null);
        var match = live.OpenGuideMatch();
        await match.InitializeAsync();
        match.Text = "Guide Only 1";
        await clock.AdvanceAsync(GuideMatchViewModel.Debounce);
        await TestCatalog.Until(() => match.Results.Count == 1);
        Assert.False(match.Results[0].HasProgrammes);

        await match.ChooseCommand.ExecuteAsync(match.Results[0]);
        await TestCatalog.Until(() => http.Urls.Count > requests); // the guide is fetched again
    }

    [Fact]
    public void GuideMatchText_NamesTheAutomaticMatch_WhenTheChoiceIsNotInTheGuide()
    {
        var text = GuideMatchViewModel.GuideMatchText(new Zapline.Core.Epg.GuideMatch("k", "auto", "Auto One", IsManual: true, HasProgrammes: true, ChoiceMissing: true));

        Assert.Equal("Auto One (automatic: your choice isn't in the guide now)", text);
    }
}
