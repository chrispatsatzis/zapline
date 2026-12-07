using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Epg;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class GuideViewModelTests
{
    private static readonly LiveTimings Fast = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(300),
        TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1500));

    /// <summary>30 channels in 3 groups; channels 0..9 have hourly programmes 10:00–18:00 (the clock starts at 12:00 UTC).</summary>
    private static async Task<(TestCatalog Cat, LiveViewModel Live, GuideViewModel Guide, TestClock Clock)> Open(bool guide = true,
        string? liveCategory = null)
    {
        var cat = await TestCatalog.CreateAsync(30, 3);
        var clock = new TestClock();
        if (guide)
        {
            await TestGuide.AddAsync(cat.Repo.Database, 10, clock.GetUtcNow().AddHours(-2), 8);
        }

        var epg = new EpgRepository(cat.Repo.Database);
        var live = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile),
            new PlayerViewModel(new FakePlayer(), null), Fast, clock, epg);
        await live.InitializeAsync();
        if (liveCategory is not null)
        {
            live.SelectedCategory = live.Categories.Single(c => c.Key == liveCategory);
            await TestCatalog.Until(() => live.Channels?.Query.CategoryKey == liveCategory || liveCategory.StartsWith('@'));
            await TestCatalog.SettleAsync();
        }

        var vm = new GuideViewModel(cat.Repo, epg, live, clock);
        await vm.InitializeAsync();
        return (cat, live, vm, clock);
    }

    private static DateTimeOffset At(TestClock clock, int hour, int minute = 0) =>
        new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero).AddHours(hour).AddMinutes(minute);

    [AvaloniaFact]
    public async Task Opens_OnAllChannels_AtTheHalfHourBeforeNow_WithTheProgrammeOnNow()
    {
        var (cat, _, vm, clock) = await Open();
        using var _c = cat;

        Assert.Equal(["@favorites", "@all", "Group 0", "Group 1", "Group 2"], vm.Categories.Select(c => c.Key));
        Assert.Equal("@all", vm.SelectedCategory?.Key);
        Assert.Equal(At(clock, 11, 30), vm.ViewStart);
        Assert.Equal("Channel 0", vm.SelectedChannel?.Name);
        await TestCatalog.Until(() => vm.SelectedProgramme is not null);
        Assert.Equal("Show 0-2", vm.SelectedProgramme!.Title);
        Assert.Equal("Today · 12:00 – 13:00 · 60 min left", vm.DetailTimes);
        Assert.True(vm.DetailIsOn);
        Assert.Equal(8, vm.Channels![0].Programmes!.Count);
        Assert.Empty((await Row(vm, 20)).Programmes!);
    }

    private static async Task<ChannelItem> Row(GuideViewModel vm, int index)
    {
        await vm.Channels!.EnsurePageAsync(index);
        var row = vm.Channels[index];
        await TestCatalog.Until(() => row.Programmes is not null);
        return row;
    }

    [AvaloniaFact]
    public async Task Recent_OpensOnAll_AProviderCategoryIsKept()
    {
        var (cat, _, vm, _) = await Open(liveCategory: "@recent");
        using var _c = cat;
        Assert.Equal("@all", vm.SelectedCategory?.Key);

        var (cat2, _, vm2, _) = await Open(liveCategory: "Group 1");
        using var _c2 = cat2;
        Assert.Equal("Group 1", vm2.SelectedCategory?.Key);
        Assert.Equal("Channel 1", vm2.SelectedChannel?.Name);
    }

    [AvaloniaFact]
    public async Task LeftRight_WalkTheRow_AndScrollTheView_RowsKeepTheTime()
    {
        var (cat, _, vm, clock) = await Open();
        using var _c = cat;
        await TestCatalog.Until(() => vm.SelectedProgramme is not null);

        vm.MoveProgramme(+1);
        Assert.Equal("Show 0-3", vm.SelectedProgramme?.Title);
        Assert.Equal(At(clock, 11, 30), vm.ViewStart);

        vm.MoveProgramme(+1); // 14:00 starts in the last half hour of the view
        Assert.Equal("Show 0-4", vm.SelectedProgramme?.Title);
        Assert.Equal(At(clock, 13, 30), vm.ViewStart);
        Assert.Contains("Today · 14:00 – 15:00", vm.DetailTimes);
        Assert.False(vm.DetailIsOn);

        vm.SelectedChannel = await Row(vm, 1);
        Assert.Equal("Show 1-4", vm.SelectedProgramme?.Title);

        vm.MoveProgramme(-1);
        Assert.Equal("Show 1-3", vm.SelectedProgramme?.Title);
    }

    [AvaloniaFact]
    public async Task ScrollingFar_FetchesANewWindow_Now_ComesBack()
    {
        var (cat, _, vm, clock) = await Open();
        using var _c = cat;
        var zero = await Row(vm, 0);

        vm.ScrollMinutes += 600; // view 21:30–00:30 leaves the first window (08:30–23:30): one new fetch, 18:30–09:30
        await TestCatalog.Until(() => zero.Programmes is { Count: 0 });

        vm.JumpToNowCommand.Execute(null);

        Assert.Equal(At(clock, 11, 30), vm.ViewStart);
        await TestCatalog.Until(() => zero.Programmes is { Count: 8 } && vm.SelectedProgramme?.Title == "Show 0-2");
    }

    [AvaloniaFact]
    public async Task Watch_HandsTheChannelAndCategoryToTheShell()
    {
        var (cat, _, vm, _) = await Open(liveCategory: "Group 2");
        using var _c = cat;
        (string? Category, string Channel)? asked = null;
        vm.WatchRequested += (category, channel) => asked = (category, channel);

        vm.WatchCommand.Execute(null);

        Assert.Equal("Group 2", asked?.Category);
        Assert.Equal(vm.SelectedChannel!.Key, asked?.Channel);
    }

    [AvaloniaFact]
    public async Task Tick_MovesNow_OnlyWithGuideData()
    {
        var (cat, _, vm, clock) = await Open();
        using var _c = cat;
        Assert.True(vm.IsTicking);

        await clock.WaitForTimersAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await TestCatalog.Until(() => vm.Now == At(clock, 12, 1));

        var (cat2, _, empty, clock2) = await Open(guide: false);
        using var _c2 = cat2;
        await TestCatalog.SettleAsync();
        Assert.False(empty.HasGuide);
        Assert.False(empty.IsTicking);
        Assert.Equal(0, clock2.ActiveTimers);
    }
}
