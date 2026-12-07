using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Epg;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class LiveGuideTests
{
    private static readonly LiveTimings Fast = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(300),
        TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1500));

    /// <summary>30 channels in 3 groups; channels 0..9 have hourly programmes from 11:30 (the clock starts at 12:00 UTC).</summary>
    private static async Task<(TestCatalog Cat, FakePlayer Player, LiveViewModel Vm, TestClock Clock)> Open(bool guide = true)
    {
        var cat = await TestCatalog.CreateAsync(30, 3);
        var clock = new TestClock();
        if (guide)
        {
            await TestGuide.AddAsync(cat.Repo.Database, 10, clock.GetUtcNow().AddMinutes(-30), 4);
        }

        var player = new FakePlayer();
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(player, null),
            Fast, clock, new EpgRepository(cat.Repo.Database));
        await vm.InitializeAsync();
        return (cat, player, vm, clock);
    }

    private static async Task<ChannelItem> Row(LiveViewModel vm, int index)
    {
        await vm.Channels!.EnsurePageAsync(index);
        return vm.Channels[index];
    }

    [AvaloniaFact]
    public async Task Rows_ShowTheProgrammeOnNow_WithItsProgress()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;

        var zero = await Row(vm, 0);
        await TestCatalog.Until(() => zero.HasNow);

        Assert.Equal("Show 0-0", zero.NowTitle);
        Assert.Equal(0.5, zero.NowProgress, 3);
        var fifteen = await Row(vm, 15);
        await TestCatalog.SettleAsync();
        Assert.False(fifteen.HasNow);
        Assert.Null(fifteen.NowTitle);
    }

    [AvaloniaFact]
    public async Task Detail_NowNextAndTodaysSchedule()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;

        vm.SelectedChannel = await Row(vm, 1);
        await TestCatalog.Until(() => vm.HasDetailNow);

        Assert.Equal("Show 1-0", vm.DetailNowTitle);
        Assert.Equal("11:30 – 12:30 · 30 min left", vm.DetailNowTimes);
        Assert.Equal("About show 1-0", vm.DetailNowDescription);
        Assert.Equal(0.5, vm.DetailNowProgress, 3);
        Assert.Equal(("Show 1-1", "12:30 – 13:30"), (vm.DetailNextTitle, vm.DetailNextTimes));
        Assert.Equal(["11:30", "12:30", "13:30", "14:30"], vm.Schedule.Select(s => s.TimeText));
        Assert.Equal([true, false, false, false], vm.Schedule.Select(s => s.IsNow));
        Assert.True(vm.HasSchedule);
    }

    /// <summary>Central European time rules (last Sunday of March 02:00 and October 03:00 local), the same on every OS.</summary>
    private static TimeZoneInfo CentralEurope()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("CE-test", TimeSpan.FromHours(1), "CE", "CET", "CEST", [rule]);
    }

    [AvaloniaTheory]
    [InlineData("2026-10-25T12:00:00Z", "2026-10-24T21:00:00Z", 50)] // fall back: a 25 hour day
    [InlineData("2026-03-29T12:00:00Z", "2026-03-28T21:00:00Z", 46)] // spring forward: a 23 hour day
    public async Task TodaysSchedule_CoversTheWholeLocalDay_OnDaylightSavingChangeDays(string nowUtc, string guideFrom, int programmes)
    {
        using var cat = await TestCatalog.CreateAsync(30, 3);
        var clock = new TestClock(DateTimeOffset.Parse(nowUtc, System.Globalization.CultureInfo.InvariantCulture));
        clock.SetLocalTimeZone(CentralEurope());
        await TestGuide.AddAsync(cat.Repo.Database, 1, DateTimeOffset.Parse(guideFrom, System.Globalization.CultureInfo.InvariantCulture), 100, 30);
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(new FakePlayer(), null),
            Fast, clock, new EpgRepository(cat.Repo.Database));
        await vm.InitializeAsync();

        vm.SelectedChannel = await Row(vm, 0);
        await TestCatalog.Until(() => vm.HasSchedule);

        Assert.Equal(programmes, vm.Schedule.Count);
        Assert.Equal("00:00", vm.Schedule[0].TimeText);
        Assert.Equal("23:30", vm.Schedule[^1].TimeText);
    }

    [AvaloniaFact]
    public async Task Detail_WithoutData_SaysSo()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;

        vm.SelectedChannel = await Row(vm, 20);
        await TestCatalog.Until(() => vm.Detail?.Name == "Channel 20");
        await TestCatalog.SettleAsync();

        Assert.False(vm.HasDetailNow);
        Assert.Equal(LiveViewModel.NoProgrammeText, vm.DetailNowTitle);
        Assert.Equal(LiveViewModel.NoGuideDataText, vm.DetailNowTimes);
        Assert.Empty(vm.Schedule);
        Assert.False(vm.HasSchedule);
    }

    [AvaloniaFact]
    public async Task MinuteTick_AdvancesAndRollsOver()
    {
        var (cat, _, vm, clock) = await Open();
        using var _c = cat;
        var zero = await Row(vm, 0);
        vm.SelectedChannel = zero;
        await TestCatalog.Until(() => vm.HasDetailNow && vm.IsGuideTicking);

        clock.Advance(TimeSpan.FromMinutes(1)); // also fires the 10 s history timer of the preview
        await TestCatalog.Until(() => zero.NowProgress > 0.51);
        await clock.WaitForTimersAsync(); // the tick has re-armed for the next minute
        clock.Advance(TimeSpan.FromMinutes(30));

        await TestCatalog.Until(() => zero.NowTitle == "Show 0-1" && vm.DetailNowTitle == "Show 0-1");
        Assert.Equal([false, true, false, false], vm.Schedule.Select(s => s.IsNow));
        Assert.True(vm.Schedule[0].IsPast);
    }

    [AvaloniaFact]
    public async Task NoGuideData_ArmsNoTimer_UntilTheGuideArrives()
    {
        var (cat, _, vm, clock) = await Open(guide: false);
        using var _c = cat;
        await TestCatalog.SettleAsync();

        Assert.False(vm.IsGuideTicking);
        Assert.Equal(0, clock.ActiveTimers);

        await TestGuide.AddAsync(cat.Repo.Database, 10, clock.GetUtcNow().AddMinutes(-30), 4);
        await vm.GuideChangedAsync();

        Assert.True(vm.IsGuideTicking);
        var zero = await Row(vm, 0);
        await TestCatalog.Until(() => zero.NowTitle == "Show 0-0");
    }

    [AvaloniaFact]
    public async Task PlayFromGuide_SelectsTheCategory_PlaysAndGoesFullscreen()
    {
        var (cat, player, vm, _) = await Open();
        using var _c = cat;
        vm.FilterText = "zzz";
        await TestCatalog.Until(() => vm.IsListEmpty);
        var all = await cat.Repo.GetPageAsync(Zapline.Core.Storage.ChannelQuery.All, 4, 1, default);

        await vm.PlayFromGuideAsync("Group 1", all[0].Key, fullscreen: true);

        Assert.Equal("Group 1", vm.SelectedCategory?.Key);
        Assert.Equal("", vm.FilterText);
        Assert.Equal("Channel 4", vm.Detail?.Name);
        Assert.Equal("Channel 4", vm.SelectedChannel?.Name);
        Assert.True(vm.Player.IsFullscreen);
        await TestCatalog.Until(() => player.Loads.Count > 0);
        Assert.Equal("Channel 4", player.Loads[^1].Title);
    }
}
