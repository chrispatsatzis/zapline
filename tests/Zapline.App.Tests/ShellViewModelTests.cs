using System.Net;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sync;

namespace Zapline.App.Tests;

public sealed class ShellViewModelTests
{
    private static readonly LiveTimings NoDebounce = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));

    private static ShellViewModel Shell(TestCatalog cat, FakePlayer? player = null, TestClock? clock = null, LiveTimings? timings = null) =>
        new(cat.Store, cat.Sync, new PlayerViewModel(player ?? new FakePlayer(), null), TestHttp.Client(), clock ?? new TestClock(),
            timings ?? NoDebounce);

    private static async Task<Profile> AddFileProfile(TestCatalog cat, string id, int channels, bool sync)
    {
        var path = Path.Combine(cat.Root, id + ".m3u");
        await File.WriteAllTextAsync(path, TestCatalog.Playlist(channels, 2));
        var profile = new Profile(id, "Second TV", SourceKind.M3uFile, path, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        cat.Store.Add(profile, ProfileSecrets.None);
        if (sync)
        {
            Assert.True((await cat.Sync.SyncAsync(profile, null, default)).Success);
        }

        return profile;
    }

    /// <summary>An M3U-link profile whose download hangs until it is cancelled (a sync that is "in progress").</summary>
    private static Profile AddHangingProfile(TestCatalog cat, string id)
    {
        var profile = new Profile(id, "Hanging TV", SourceKind.M3uUrl, null, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        cat.Store.Add(profile, new ProfileSecrets("http://prov.example/list.m3u", null, null));
        return profile;
    }

    private static FakeHttpHandler HangingHandler() => new(async (_, ct) =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    });

    private static int StatusSubscribers(PlayerViewModel player) =>
        ((Delegate?)typeof(PlayerViewModel).GetField(nameof(PlayerViewModel.StatusApplied), BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(player))?.GetInvocationList().Length ?? 0;

    [AvaloniaFact]
    public async Task NoProfiles_ShowsOnboarding()
    {
        using var cat = await TestCatalog.CreateAsync(sync: false);
        cat.Store.Remove(cat.Profile.Id);
        var shell = Shell(cat);

        await shell.StartAsync();

        Assert.IsType<OnboardingViewModel>(shell.CurrentPage);
        Assert.False(shell.ShowNavigation);
    }

    [AvaloniaFact]
    public async Task FreshProfile_ShowsLive_NoSync()
    {
        using var cat = await TestCatalog.CreateAsync();
        var shell = Shell(cat);

        await shell.StartAsync();

        var live = Assert.IsType<LiveViewModel>(shell.CurrentPage);
        Assert.Equal(30, live.Categories.Single(c => c.Key == CategoryItem.AllKey).Count);
        Assert.False(shell.IsSyncing);
        Assert.Equal("Test TV", shell.ActiveProfileName);
    }

    [AvaloniaFact]
    public async Task NeverSynced_ShowsLive_ThenSyncsInBackground_WithBanner()
    {
        using var cat = await TestCatalog.CreateAsync(sync: false);
        var clock = new TestClock();
        var shell = Shell(cat, clock: clock);

        await shell.StartAsync();
        Assert.IsType<LiveViewModel>(shell.CurrentPage);
        await TestCatalog.Until(() => shell.BannerText is not null && !shell.IsSyncing);

        Assert.Equal("Updated · 30 channels", shell.BannerText);
        Assert.False(shell.BannerIsError);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(4)); // the success banner dismisses itself
        Assert.Null(shell.BannerText);
        var live = (LiveViewModel)shell.CurrentPage!;
        await TestCatalog.Until(() => live.Categories.Any(c => c.Key == CategoryItem.AllKey && c.Count == 30));
    }

    [AvaloniaFact]
    public async Task RefreshFailure_ShowsErrorBanner_KeepsData()
    {
        using var cat = await TestCatalog.CreateAsync();
        var shell = Shell(cat);
        await shell.StartAsync();
        await File.WriteAllTextAsync(cat.PlaylistPath, "<html/>");

        await shell.RefreshCommand.ExecuteAsync(null);

        Assert.True(shell.BannerIsError);
        Assert.Equal("Couldn't update channels: That doesn't look like an M3U playlist.", shell.BannerText);
        var live = (LiveViewModel)shell.CurrentPage!;
        Assert.Equal(30, live.Categories.Single(c => c.Key == CategoryItem.AllKey).Count);
    }

    [AvaloniaFact]
    public async Task LoadWarning_IsExposedAndDismissible()
    {
        using var cat = await TestCatalog.CreateAsync(sync: false);
        Assert.Null(Shell(cat).LoadWarning);
        await File.WriteAllTextAsync(cat.Paths.SettingsFile, "{ not json");
        var store = ProfileStore.Load(cat.Paths, new FakeProtector());
        var shell = new ShellViewModel(store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), new TestClock());

        Assert.StartsWith("Your settings file was unreadable", shell.LoadWarning, StringComparison.Ordinal);
        shell.DismissLoadWarningCommand.Execute(null);
        Assert.Null(shell.LoadWarning);
    }

    [AvaloniaFact]
    public async Task AddSource_ShowsOnboarding_CancelReturnsToLive()
    {
        using var cat = await TestCatalog.CreateAsync();
        var shell = Shell(cat);
        await shell.StartAsync();

        shell.AddSourceCommand.Execute(null);
        var onboarding = Assert.IsType<OnboardingViewModel>(shell.CurrentPage);
        Assert.True(onboarding.CanCancel);
        onboarding.CancelCommand.Execute(null);

        await TestCatalog.Until(() => shell.CurrentPage is LiveViewModel);
    }

    [AvaloniaFact]
    public async Task SwitchProfile_DisposesTheOldLive_BeforeStoppingThePlayer()
    {
        using var cat = await TestCatalog.CreateAsync();
        await AddFileProfile(cat, "p2", 12, sync: true);
        var clock = new TestClock();
        var player = new FakePlayer();
        var shell = Shell(cat, player, clock, NoDebounce with { Preview = TimeSpan.FromMilliseconds(300) });
        await shell.StartAsync();
        var live = shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[2]; // a preview is now waiting out its debounce
        Assert.Equal(1, clock.ActiveTimers);
        int? timersWhenStopped = null;
        player.OnStop = () => timersWhenStopped = clock.ActiveTimers;

        await shell.SwitchProfileCommand.ExecuteAsync(shell.Profiles.Single(p => p.Id == "p2"));
        clock.Advance(TimeSpan.FromSeconds(1));
        await TestCatalog.SettleAsync();

        Assert.Equal(0, timersWhenStopped); // the old view model was already disposed: nothing can restart its channel
        Assert.Empty(player.Loads);
        Assert.Equal("Second TV", shell.ActiveProfileName);
        Assert.Equal("p2", shell.Live!.Profile.Id);
    }

    [AvaloniaFact]
    public async Task OverlappingOpens_DoNotLeakALiveViewModel()
    {
        using var cat = await TestCatalog.CreateAsync();
        await AddFileProfile(cat, "p2", 12, sync: false); // its database is opened by the switch itself
        var shell = Shell(cat);
        await shell.StartAsync();
        var item = shell.Profiles.Single(p => p.Id == "p2");
        var baseline = StatusSubscribers(shell.Player);

        var first = shell.SwitchProfileCommand.ExecuteAsync(item);
        var second = shell.SwitchProfileCommand.ExecuteAsync(item);
        await Task.WhenAll(first, second);
        await TestCatalog.Until(() => !shell.IsSyncing);

        Assert.Equal(baseline, StatusSubscribers(shell.Player)); // one live view model, subscribed once
        Assert.Equal("p2", shell.Live!.Profile.Id);
    }

    [AvaloniaFact]
    public async Task SwitchingProfiles_CancelsTheRunningSync_AndSyncsTheNewOneIfStale()
    {
        var handler = HangingHandler();
        using var cat = await TestCatalog.CreateAsync(http: new HttpClient(handler));
        AddHangingProfile(cat, "pa");
        await AddFileProfile(cat, "pb", 12, sync: false);
        cat.Store.SetActive("pa");
        var shell = Shell(cat);

        await shell.StartAsync(); // pa is stale: its sync starts and hangs
        await TestCatalog.Until(() => handler.Urls.Count == 1);
        Assert.True(shell.IsSyncing);

        await shell.SwitchProfileCommand.ExecuteAsync(shell.Profiles.Single(p => p.Id == "pb"));
        await TestCatalog.Until(() => shell.BannerText is not null, failAfterMs: 5000);

        Assert.Equal("Updated · 12 channels", shell.BannerText);
        Assert.False(shell.BannerIsError);
        Assert.False(shell.IsSyncing);
    }

    [AvaloniaFact]
    public async Task SwitchingAway_DropsTheOldProfilesSyncState_AndBanner()
    {
        var handler = HangingHandler();
        using var cat = await TestCatalog.CreateAsync(http: new HttpClient(handler));
        AddHangingProfile(cat, "pa");
        cat.Store.SetActive("pa");
        var shell = Shell(cat);
        await shell.StartAsync();
        await TestCatalog.Until(() => handler.Urls.Count == 1);
        Assert.True(shell.IsSyncing);

        await shell.SwitchProfileCommand.ExecuteAsync(shell.Profiles.Single(p => p.Id == "p1")); // fresh: needs no sync
        await TestCatalog.SettleAsync();

        Assert.False(shell.IsSyncing);
        Assert.Null(shell.SyncText);
        Assert.Null(shell.BannerText); // the cancelled sync of "pa" reports nothing over "p1"
        Assert.True(shell.RefreshCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task AbandonedOnboarding_CannotSteerTheShell()
    {
        using var cat = await TestCatalog.CreateAsync();
        var shell = Shell(cat);
        await shell.StartAsync();
        shell.AddSourceCommand.Execute(null);
        var first = Assert.IsType<OnboardingViewModel>(shell.CurrentPage);

        shell.AddSourceCommand.Execute(null); // the first wizard page is abandoned for a fresh one
        var second = Assert.IsType<OnboardingViewModel>(shell.CurrentPage);
        await first.CancelCommand.ExecuteAsync(null); // a late event from the abandoned page
        await TestCatalog.SettleAsync();

        Assert.NotSame(first, second);
        Assert.Same(second, shell.CurrentPage);
    }

    [AvaloniaFact]
    public async Task RefreshTimer_SyncsAStaleSource_AndIsRestartedPerProfile()
    {
        var clock = new TestClock();
        using var cat = await TestCatalog.CreateAsync(time: clock); // synced "now", refresh interval 24 h
        await AddFileProfile(cat, "p2", 12, sync: true);
        var shell = Shell(cat, clock: clock, timings: NoDebounce with { RefreshCheck = TimeSpan.FromHours(1) });
        await shell.StartAsync();
        Assert.Equal(1, clock.ActiveTimers); // the refresh timer

        await clock.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.False(shell.IsSyncing); // not stale yet
        Assert.Null(shell.BannerText);

        await clock.AdvanceAsync(TimeSpan.FromHours(24));
        await TestCatalog.Until(() => shell.BannerText == "Updated · 30 channels");

        await shell.SwitchProfileCommand.ExecuteAsync(shell.Profiles.Single(p => p.Id == "p2"));
        Assert.Equal("p2", shell.Live!.Profile.Id);
        // The old profile's timer is cancelled and a new one armed: waited for, as a slow machine can be mid-way.
        await TestCatalog.Until(() => clock.ActiveTimers == 1);

        shell.Dispose();
        await TestCatalog.Until(() => clock.ActiveTimers == 0);
    }

    [AvaloniaFact]
    public async Task StartupSync_WaitsForTheConfiguredDelayAfterTheRows()
    {
        var clock = new TestClock();
        using var cat = await TestCatalog.CreateAsync(sync: false, time: clock);
        var shell = Shell(cat, clock: clock, timings: NoDebounce with { StartupSyncDelay = TimeSpan.FromSeconds(2.5) });

        await shell.StartAsync();
        await TestCatalog.SettleAsync();
        Assert.IsType<LiveViewModel>(shell.CurrentPage);
        Assert.False(shell.IsSyncing); // the first rows come first

        await clock.AdvanceAsync(TimeSpan.FromSeconds(3));
        await TestCatalog.Until(() => shell.BannerText == "Updated · 30 channels");
    }

    [AvaloniaFact]
    public async Task RefreshAfterTheSyncServiceIsGone_IsABanner_NotACrash_AndRefreshStaysUsable()
    {
        using var cat = await TestCatalog.CreateAsync();
        var shell = Shell(cat);
        await shell.StartAsync();
        cat.Sync.Dispose(); // every later sync call throws ObjectDisposedException

        await shell.RefreshCommand.ExecuteAsync(null);

        Assert.False(shell.IsSyncing);
        Assert.True(shell.BannerIsError);
        Assert.StartsWith("Couldn't update channels", shell.BannerText, StringComparison.Ordinal);
        Assert.True(shell.RefreshCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task ChannelListFromANewerVersion_ShowsAClearBanner()
    {
        using var cat = await TestCatalog.CreateAsync(sync: false);
        var db = cat.Paths.ProfileDatabase(cat.Profile.Id);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version=999";
            cmd.ExecuteNonQuery();
        }

        using var fresh = new SyncService(cat.Store, cat.Paths, TestHttp.Client(), TimeProvider.System); // opens the file anew
        var shell = new ShellViewModel(cat.Store, fresh, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), new TestClock(), NoDebounce);
        await shell.StartAsync();

        Assert.True(shell.BannerIsError);
        Assert.Equal(SyncService.SchemaTooNewText, shell.BannerText);
    }

    [AvaloniaFact]
    public async Task AddSource_StopsPlayback_AndCancelKeepsTheSameLiveViewModel()
    {
        using var cat = await TestCatalog.CreateAsync();
        var player = new FakePlayer();
        var shell = Shell(cat, player);
        await shell.StartAsync();
        var live = shell.Live!;
        var stopsBefore = player.Stops;

        shell.AddSourceCommand.Execute(null);
        Assert.Equal(stopsBefore + 1, player.Stops);
        var onboarding = Assert.IsType<OnboardingViewModel>(shell.CurrentPage);
        await onboarding.CancelCommand.ExecuteAsync(null);
        await TestCatalog.SettleAsync();

        Assert.Same(live, shell.CurrentPage);
    }
}
