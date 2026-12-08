using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class LiveViewModelTests
{
    private static readonly TimeSpan Zap = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Preview = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan History = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Digits = TimeSpan.FromMilliseconds(1500);

    /// <summary>The real timings, except the filter and preview debounces are off (tests that need them pass their own).</summary>
    private static readonly LiveTimings Fast = new(Filter: TimeSpan.Zero, Preview: TimeSpan.Zero, Zap: Zap, History: History, NumberEntry: Digits);

    private static async Task<(TestCatalog Cat, FakePlayer Player, LiveViewModel Vm, TestClock Clock)> Open(int channels = 30, int groups = 3,
        LiveTimings? timings = null)
    {
        var cat = await TestCatalog.CreateAsync(channels, groups);
        var player = new FakePlayer();
        var clock = new TestClock();
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(player, null),
            timings ?? Fast, clock);
        await vm.InitializeAsync();
        return (cat, player, vm, clock);
    }

    private static async Task Select(LiveViewModel vm, int index)
    {
        await vm.Channels!.EnsurePageAsync(index);
        vm.SelectedChannel = vm.Channels[index];
    }

    [AvaloniaFact]
    public async Task StorageFailure_OnFavoriteAndHide_RevertsTheStar_ShowsANotice_DoesNotThrow()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;
        await vm.Channels!.EnsurePageAsync(2);
        var row = vm.Channels[2];
        await Select(vm, 2);
        await TestCatalog.Until(() => vm.Detail is not null);
        cat.Repo.Database.Dispose(); // every write now fails with ObjectDisposedException

        await vm.ToggleFavoriteCommand.ExecuteAsync(row);

        Assert.False(row.IsFavorite);
        Assert.NotNull(vm.Notice);
        vm.Notice = null;

        await vm.ToggleDetailFavoriteCommand.ExecuteAsync(null);

        Assert.False(vm.IsDetailFavorite);
        Assert.NotNull(vm.Notice);
        vm.Notice = null;

        await vm.HideCategoryCommand.ExecuteAsync(vm.Categories.Single(c => c.Key == "Group 1"));

        Assert.NotNull(vm.Notice);
        Assert.Contains(vm.Categories, c => c.Key == "Group 1");
    }

    [AvaloniaFact]
    public async Task Initialize_PinnedThenProviderCategories_AllSelected()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;

        Assert.Equal(["@favorites", "@recent", "@all", "Group 0", "Group 1", "Group 2"], vm.Categories.Select(c => c.Key));
        Assert.Equal([0, 0, 30, 10, 10, 10], vm.Categories.Select(c => c.Count));
        Assert.Equal("@all", vm.SelectedCategory?.Key);
        Assert.Equal(30, vm.Channels?.Count);
        Assert.False(vm.IsListLoading);
        Assert.Equal("30 channels", vm.ListCountText);
    }

    [AvaloniaFact]
    public async Task SelectingChannel_PreviewsWithBuiltUrl()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;

        await Select(vm, 4);
        await TestCatalog.Until(() => player.Loads.Count == 1);

        var load = player.Loads[0];
        Assert.Equal("http://h/live/u/p/1004.ts", load.Url);
        Assert.Equal(StreamKind.Live, load.Kind);
        Assert.Equal(Profile.DefaultUserAgent, load.UserAgent);
        Assert.Equal("Channel 4", vm.Detail?.Name);
        Assert.True(vm.Channels![4].IsPlaying);
    }

    [AvaloniaFact]
    public async Task SelectingUnloadedRow_PreviewsOnceItsPageArrives()
    {
        var (cat, player, vm, clock) = await Open(channels: 450);
        using var _c = cat;

        var row = vm.Channels![420]; // page 2 (rows 400..449) is not loaded yet
        Assert.False(row.IsLoaded);
        vm.SelectedChannel = row;
        await TestCatalog.Until(() => player.Loads.Count == 1);

        Assert.Equal("http://h/live/u/p/1420.ts", player.Loads[0].Url);
        Assert.Equal("Channel 420", vm.Detail?.Name);
    }

    [AvaloniaFact]
    public async Task Filter_NarrowsAndKeepsSelection()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;
        await Select(vm, 12);

        vm.FilterText = "channel 1";
        await TestCatalog.Until(() => vm.Channels?.Count == 11 && !vm.IsListLoading); // 1, 10..19
        await TestCatalog.Until(() => vm.SelectedChannel?.Key is { Length: > 0 });
        Assert.Equal("Channel 12", vm.SelectedChannel?.Name);

        vm.FilterText = "zzz";
        await TestCatalog.Until(() => vm.IsListEmpty);
        Assert.Equal("No channels match “zzz”", vm.EmptyTitle);
    }

    [AvaloniaFact]
    public async Task Favorite_TogglesAndCounts()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;
        await Select(vm, 2);

        await vm.ToggleFavoriteCommand.ExecuteAsync(vm.Channels![2]);

        Assert.True(vm.Channels[2].IsFavorite);
        Assert.Equal(1, vm.Categories[0].Count);
        vm.SelectedCategory = vm.Categories[0];
        await TestCatalog.Until(() => vm.Channels?.Count == 1 && !vm.IsListLoading);
        await vm.Channels.EnsurePageAsync(0);
        Assert.Equal("Channel 2", vm.Channels[0].Name);
    }

    [AvaloniaFact]
    public async Task Zap_Wraps_AndBurstLoadsOnlyFinal()
    {
        var (cat, player, vm, clock) = await Open(channels: 5, groups: 1);
        using var _c = cat;
        await Select(vm, 4);
        await TestCatalog.Until(() => player.Loads.Count == 1);

        var z1 = vm.ZapAsync(+1);
        await TestCatalog.Until(() => vm.Player.Now?.Name == "Channel 0"); // overlay updates before the load
        Assert.Single(player.Loads);
        var z2 = vm.ZapAsync(+1);
        var z3 = vm.ZapAsync(+1);
        await clock.AdvanceAsync(Zap);
        await Task.WhenAll(z1, z2, z3);

        Assert.Equal(2, player.Loads.Count); // the burst loaded only its final channel
        Assert.Equal("Channel 2", player.Loads[^1].Title);
        var z4 = vm.ZapAsync(-3);
        await clock.AdvanceAsync(Zap);
        await z4;
        await TestCatalog.Until(() => player.Loads.Count == 3);
        Assert.Equal("Channel 4", player.Loads[^1].Title);
    }

    [AvaloniaFact]
    public async Task LastChannel_TogglesBack()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;
        await Select(vm, 1);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        await Select(vm, 7);
        await TestCatalog.Until(() => player.Loads.Count == 2);

        await vm.LastChannelAsync();
        await TestCatalog.Until(() => player.Loads.Count == 3);
        Assert.Equal("Channel 1", player.Loads[^1].Title);
    }

    [AvaloniaFact]
    public async Task NumberEntry_PlaysAndSelects()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;

        vm.NumberEntry.Append(1);
        vm.NumberEntry.Append(2);
        await clock.AdvanceAsync(Digits);
        await TestCatalog.Until(() => player.Loads.Count == 1);

        Assert.Equal("Channel 11", player.Loads[0].Title); // number 12 = position 11
        await TestCatalog.Until(() => vm.SelectedChannel?.Number == 12);
    }

    [AvaloniaFact]
    public async Task NumberEntry_Unknown_ShowsNotFound()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;

        vm.NumberEntry.Append(9);
        vm.NumberEntry.Append(9);
        await clock.AdvanceAsync(Digits);
        await TestCatalog.Until(() => vm.Notice is not null);
        Assert.Equal("No channel 99", vm.Notice);
        Assert.Empty(player.Loads);

        await clock.AdvanceAsync(TimeSpan.FromSeconds(2)); // the notice clears itself
        Assert.Null(vm.Notice);
    }

    [AvaloniaFact]
    public async Task History_RecordedOnlyAfterPlayingLongEnough()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;
        await Select(vm, 3);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        await clock.AdvanceAsync(TimeSpan.FromSeconds(5));
        await Select(vm, 5); // switched before History elapsed
        await TestCatalog.Until(() => player.Loads.Count == 2);
        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing));

        await clock.AdvanceAsync(History);
        await TestCatalog.Until(() => vm.Categories[1].Count == 1);

        Assert.Equal(1, await cat.Repo.CountAsync(new(Core.Storage.ChannelListKind.Recent), default));
        var recent = await cat.Repo.GetPageAsync(new(Core.Storage.ChannelListKind.Recent), 0, 5, default);
        Assert.Equal("Channel 5", Assert.Single(recent).Name);
    }

    [AvaloniaFact]
    public async Task History_AStalePlayingFromThePreviousChannel_DoesNotStartTheClock()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;
        await Select(vm, 3);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        await Select(vm, 5);
        await TestCatalog.Until(() => player.Loads.Count == 2);

        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing)); // channel 3's Playing, queued before the switch landed
        await clock.WaitForTimersAsync();
        clock.Advance(TimeSpan.FromSeconds(6));
        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing)); // channel 5 really starts playing now
        await TestCatalog.Until(() => vm.Player.Status.State == PlayerState.Playing);
        await TestCatalog.SettleAsync();

        clock.Advance(TimeSpan.FromSeconds(6)); // 12 s after the stale status, but only 6 s after the real one
        await TestCatalog.SettleAsync();
        Assert.Equal(0, vm.Categories[1].Count);

        await clock.AdvanceAsync(TimeSpan.FromSeconds(4));
        await TestCatalog.Until(() => vm.Categories[1].Count == 1);
    }

    [AvaloniaFact]
    public async Task HideCategory_RemovesAndUpdatesAll()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;

        await vm.HideCategoryCommand.ExecuteAsync(vm.Categories.Single(c => c.Key == "Group 1"));

        Assert.DoesNotContain(vm.Categories, c => c.Key == "Group 1");
        Assert.Equal(20, vm.Categories.Single(c => c.Key == "@all").Count);
    }

    private static ChannelRecord Chan(string key, string category, long sort) =>
        new(key, category, null, "Chan " + key, null, "http://h/live/u/p/" + key + ".ts", null, null, null, sort);

    [AvaloniaFact]
    public async Task PartialCatalog_CategoriesNotLoadedYetShowAnEllipsis_LoadedEmptyOnesShowZero()
    {
        using var cat = await TestCatalog.CreateAsync(sync: false);
        var writer = new CatalogWriter(cat.Repo.Database);
        await writer.BeginAsync(default);
        await writer.AddCategoryAsync(new("a", "Loaded A", 0, Loaded: false), default);
        await writer.AddCategoryAsync(new("b", "Not yet B", 1, Loaded: false), default);
        await writer.AddCategoryAsync(new("c", "Really empty C", 2), default);
        await writer.AddChannelAsync(Chan("a1", "a", 10), default);
        await writer.AddChannelAsync(Chan("a2", "a", 11), default);
        await writer.MarkCategoryLoadedAsync("a", default);
        await writer.CheckpointAsync(default);
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(new FakePlayer(), null), Fast,
            new TestClock());

        await vm.InitializeAsync();

        var (a, b, c) = (vm.Categories.Single(x => x.Key == "a"), vm.Categories.Single(x => x.Key == "b"), vm.Categories.Single(x => x.Key == "c"));
        Assert.Equal(("2", false), (a.CountText, a.IsPending));
        Assert.Equal(("…", true), (b.CountText, b.IsPending)); // unknown, not zero
        Assert.Equal(("0", false), (c.CountText, c.IsPending)); // loaded and really empty
        Assert.Equal("2", vm.Categories.Single(x => x.Key == "@all").CountText);

        vm.IsSyncing = true; // the shell says a sync is running
        vm.SelectedCategory = b;
        await TestCatalog.Until(() => vm.IsListEmpty && !vm.IsListLoading);
        Assert.Equal("Still loading this category", vm.EmptyTitle);

        vm.IsSyncing = false; // it was cancelled or failed: "loading" would be a promise nobody keeps
        Assert.Equal("Not loaded yet", vm.EmptyTitle);
        Assert.Equal("Press Refresh to load this category.", vm.EmptyMessage);
        vm.IsSyncing = true;
        Assert.Equal("Still loading this category", vm.EmptyTitle);

        await writer.AddChannelAsync(Chan("b1", "b", 1_000), default);
        await writer.MarkCategoryLoadedAsync("b", default);
        await writer.CheckpointAsync(default);
        await vm.ReloadAsync(); // a checkpoint landed

        Assert.Equal("b", vm.SelectedCategory?.Key); // the selection stays put
        Assert.Equal("1", vm.Categories.Single(x => x.Key == "b").CountText);
        await TestCatalog.Until(() => vm.Channels?.Count == 1 && !vm.IsListEmpty);
    }

    [AvaloniaFact]
    public async Task AFinalSwap_LoadsEveryCategory_EvenAnEmptyOne()
    {
        using var cat = await TestCatalog.CreateAsync(sync: false);
        var writer = new CatalogWriter(cat.Repo.Database);
        await writer.BeginAsync(default);
        await writer.AddCategoryAsync(new("a", "A", 0, Loaded: false), default);
        await writer.AddCategoryAsync(new("b", "B", 1, Loaded: false), default);
        await writer.AddChannelAsync(Chan("a1", "a", 10), default);
        await writer.CommitAsync(default);
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(new FakePlayer(), null), Fast,
            new TestClock());

        await vm.InitializeAsync();

        Assert.Equal(["1", "0"], vm.Categories.Where(c => c.Key is "a" or "b").Select(c => c.CountText));
        Assert.All(vm.Categories, c => Assert.False(c.IsPending));
    }

    [AvaloniaFact]
    public async Task ARefreshOfTheSameList_KeepsTheScrollPosition_ButANewListStartsAtTheTop()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;
        var flags = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LiveViewModel.Channels))
            {
                flags.Add(vm.KeepsScrollPosition);
            }
        };

        await vm.ReloadAsync();
        await TestCatalog.Until(() => !vm.IsListLoading && flags.Count > 0);
        Assert.Equal([true], flags);
        Assert.False(vm.KeepsScrollPosition); // only while the list is being replaced

        flags.Clear();
        vm.SelectedCategory = vm.Categories.Single(c => c.Key == "Group 1");
        await TestCatalog.Until(() => vm.Channels?.Count == 10 && !vm.IsListLoading);

        Assert.NotEmpty(flags);
        Assert.All(flags, f => Assert.False(f));
    }

    private static async Task Rewrite(TestCatalog cat, IEnumerable<int> ids)
    {
        var sb = new System.Text.StringBuilder("#EXTM3U\n");
        foreach (var i in ids)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"#EXTINF:-1 group-title=\"Group {i % 3}\",Channel {i}\nhttp://h/live/u/p/{1000 + i}.ts\n");
        }

        await File.WriteAllTextAsync(cat.PlaylistPath, sb.ToString());
        await cat.Sync.SyncAsync(cat.Profile, null, default);
    }

    [AvaloniaFact]
    public async Task ASyncWhileAChannelPlays_UpdatesTheListInPlace_AndKeepsTheSelectionAndThePlayingChannel()
    {
        var (cat, player, vm, _) = await Open(channels: 30, groups: 3);
        using var _c = cat;
        await Select(vm, 10);
        await TestCatalog.Until(() => vm.Player.HasStream);
        var list = vm.Channels!;
        var (selectedKey, playingKey) = (vm.SelectedChannel!.Key, vm.PlayingKey);
        var loads = player.Loads.Count;
        var changes = new List<System.Collections.Specialized.NotifyCollectionChangedEventArgs>();
        list.CollectionChanged += (_, e) => changes.Add(e);
        var replaced = 0;
        vm.PropertyChanged += (_, e) => replaced += e.PropertyName == nameof(LiveViewModel.Channels) ? 1 : 0;

        // The first five channels are gone, ten new ones come at the end: Channel 10 moves from row 10 to row 5.
        await Rewrite(cat, Enumerable.Range(5, 35));
        await vm.ReloadAsync();

        Assert.Same(list, vm.Channels); // the list on screen was updated, not replaced
        Assert.Equal(0, replaced);
        Assert.Equal(35, list.Count);
        Assert.Equal("35 channels", vm.ListCountText);
        Assert.Equal(Enumerable.Range(5, 35).Select(i => "Channel " + i), list.Select(r => r.Name));
        Assert.Equal(Enumerable.Range(1, 35), list.Select(r => r.Number));
        Assert.Equal(selectedKey, vm.SelectedChannel?.Key); // the selection followed its channel ...
        Assert.Equal(5, vm.SelectedChannel!.Index);
        Assert.Equal(playingKey, vm.PlayingKey); // ... and the playing channel is untouched
        Assert.Equal(loads, player.Loads.Count);
        Assert.Equal(0, player.Stops);
        Assert.True(vm.Player.HasStream);
        Assert.Equal([selectedKey], list.Where(r => r.IsPlaying).Select(r => r.Key));
        var change = Assert.Single(changes);
        Assert.Equal((System.Collections.Specialized.NotifyCollectionChangedAction.Add, 30, 5), (change.Action, change.NewStartingIndex, change.NewItems!.Count));

        // And down again: the list shrinks past the selection's old row.
        changes.Clear();
        await Rewrite(cat, Enumerable.Range(10, 8));
        await vm.ReloadAsync();

        Assert.Same(list, vm.Channels);
        Assert.Equal(Enumerable.Range(10, 8).Select(i => "Channel " + i), list.Select(r => r.Name));
        Assert.Equal(0, vm.SelectedChannel?.Index);
        Assert.Equal(selectedKey, vm.SelectedChannel?.Key);
        change = Assert.Single(changes);
        Assert.Equal((System.Collections.Specialized.NotifyCollectionChangedAction.Remove, 8, 27), (change.Action, change.OldStartingIndex, change.OldItems!.Count));
        Assert.Equal(loads, player.Loads.Count);
        Assert.Equal(0, player.Stops);
    }

    [AvaloniaFact]
    public async Task ASyncThatRemovesTheSelectedChannelWhileItPlays_KeepsItPlaying_AndClearsTheSelection()
    {
        var (cat, player, vm, _) = await Open(channels: 30, groups: 3);
        using var _c = cat;
        await Select(vm, 10);
        await TestCatalog.Until(() => vm.Player.HasStream);
        var playingKey = vm.PlayingKey;

        await Rewrite(cat, Enumerable.Range(0, 30).Where(i => i != 10));
        await vm.ReloadAsync();

        Assert.Equal(29, vm.Channels!.Count);
        Assert.Null(vm.SelectedChannel);
        Assert.Equal(playingKey, vm.PlayingKey);
        Assert.True(vm.Player.HasStream);
        Assert.Equal(0, player.Stops);
        Assert.DoesNotContain(vm.Channels, r => r.IsPlaying);
    }

    [AvaloniaFact]
    public async Task Reload_KeepsCategoryAndChannelByKey()
    {
        var (cat, _, vm, _) = await Open();
        using var _c = cat;
        vm.SelectedCategory = vm.Categories.Single(c => c.Key == "Group 2");
        await TestCatalog.Until(() => vm.Channels?.Count == 10 && !vm.IsListLoading);
        await Select(vm, 3);
        var key = vm.SelectedChannel!.Key;

        await cat.Sync.SyncAsync(cat.Profile, null, default);
        await vm.ReloadAsync();

        Assert.Equal("Group 2", vm.SelectedCategory?.Key);
        await TestCatalog.Until(() => vm.SelectedChannel?.Key == key);
    }

    [AvaloniaFact]
    public async Task Logos_HaveCredentialPlaceholdersFilled_InRowsDetailAndOverlay()
    {
        using var cat = await TestCatalog.CreateAsync(10, 1, logo: i => $"http://alice:s3cret@logos.example/{i}.png");
        var player = new FakePlayer();
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(player, null), Fast, new TestClock());
        await vm.InitializeAsync();

        // The catalog really stores placeholders (not the account), and the view model hands out fetchable URLs.
        var stored = await cat.Repo.GetPageAsync(Core.Storage.ChannelQuery.All, 3, 1, default);
        Assert.Contains("{zl:", stored[0].Logo, StringComparison.Ordinal);
        await vm.Channels!.EnsurePageAsync(0);
        Assert.Equal("http://alice:s3cret@logos.example/3.png", vm.Channels[3].Logo);

        await Select(vm, 3);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        Assert.Equal("http://alice:s3cret@logos.example/3.png", vm.Detail?.Logo);
        Assert.Equal("http://alice:s3cret@logos.example/3.png", vm.Player.Now?.Logo);
    }

    [AvaloniaFact]
    public async Task Secrets_AreReadOnceOffTheUiThread_NotPerRowOrPlay()
    {
        using var cat = await TestCatalog.CreateAsync(450, 1);
        var player = new FakePlayer();
        var calls = new List<bool>();
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () =>
        {
            calls.Add(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
            return cat.Store.GetSecrets(cat.Profile);
        }, new PlayerViewModel(player, null), Fast, new TestClock());
        await vm.InitializeAsync();
        await vm.Channels!.EnsurePageAsync(2);
        await Select(vm, 5);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        await Select(vm, 6);
        await TestCatalog.Until(() => player.Loads.Count == 2);

        Assert.Equal([false], calls);
    }

    [AvaloniaFact]
    public async Task UnreadableCredentials_ShowMessage_NoCrash()
    {
        using var cat = await TestCatalog.CreateAsync(5, 1);
        var player = new FakePlayer();
        var vm = new LiveViewModel(cat.Repo, cat.Profile,
            () => throw new Core.Sources.SourceException(SyncErrorKind.CredentialsNeeded, "Saved credentials can't be read on this PC. Enter them again."),
            new PlayerViewModel(player, null), Fast, new TestClock());
        await vm.InitializeAsync();

        await Select(vm, 1);
        await TestCatalog.Until(() => vm.Player.OverlayText is not null);

        Assert.Equal("Saved credentials can't be read on this PC. Enter them again.", vm.Player.OverlayText);
        Assert.Empty(player.Loads);
    }

    [AvaloniaFact]
    public async Task Xtream_BuildsApiUrlWithProfileFormat()
    {
        var (cat, player, _, _) = await Open();
        using var _c = cat;
        var xt = cat.Profile with { Kind = SourceKind.Xtream, XtreamServer = "http://xt:8080", LiveFormat = LiveFormat.M3u8 };
        var vm = new LiveViewModel(cat.Repo, xt, () => new ProfileSecrets(null, "alice", "pw"), new PlayerViewModel(player, null), Fast, new TestClock());
        await vm.InitializeAsync();

        await Select(vm, 0);
        await TestCatalog.Until(() => player.Loads.Count == 1);

        // The M3U-file catalog stores full URLs as the stream; for an Xtream profile that column holds the stream id.
        Assert.StartsWith("http://xt:8080/live/alice/pw/", player.Loads[0].Url);
        Assert.EndsWith(".m3u8", player.Loads[0].Url);
    }

    [AvaloniaFact]
    public async Task Dispose_WhileANumberJumpIsResolving_NeverPlays()
    {
        var (cat, player, vm, _) = await Open();
        using var _c = cat;

        vm.NumberEntry.Append(5);
        vm.NumberEntry.CommitNow(); // the lookup is now in flight
        vm.Dispose();
        await TestCatalog.SettleAsync();

        Assert.Empty(player.Loads);
    }

    [AvaloniaFact]
    public async Task Dispose_CancelsPendingDigits_AndUnsubscribes()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;
        vm.NumberEntry.Append(5);

        vm.Dispose();
        clock.Advance(TimeSpan.FromSeconds(5));
        vm.NumberEntry.Append(6);
        vm.NumberEntry.CommitNow(); // a stale committed event must not reach the disposed view model
        await TestCatalog.SettleAsync();

        Assert.Empty(player.Loads);
    }

    [AvaloniaFact]
    public async Task Dispose_WhileEnterIsLoading_NeitherPlaysNorGoesFullscreen()
    {
        var (cat, player, vm, _) = await Open();
        using var _c = cat;
        await vm.Channels!.EnsurePageAsync(0);
        vm.SelectedChannel = vm.Channels[2]; // starts a preview (no debounce here)

        var enter = vm.PlaySelectedFullscreenAsync(); // supersedes the preview; its channel lookup is now in flight
        vm.Dispose();
        await enter;
        await TestCatalog.SettleAsync();

        Assert.Empty(player.Loads);
        Assert.False(vm.Player.IsFullscreen);
    }

    [AvaloniaFact]
    public async Task Dispose_WhileLastChannelResolves_NeverPlays()
    {
        var (cat, player, vm, _) = await Open();
        using var _c = cat;
        await Select(vm, 1);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        await Select(vm, 2);
        await TestCatalog.Until(() => player.Loads.Count == 2);

        var last = vm.LastChannelAsync();
        vm.Dispose();
        await last;

        Assert.Equal(2, player.Loads.Count);
    }

    [AvaloniaFact]
    public async Task NumberEntry_SupersedesAPendingPreview()
    {
        var (cat, player, vm, clock) = await Open(timings: Fast with { Preview = Preview });
        using var _c = cat;
        await vm.Channels!.EnsurePageAsync(0);
        vm.SelectedChannel = vm.Channels[2]; // preview of "Channel 2" is now waiting for its debounce
        Assert.Equal(1, clock.ActiveTimers);

        vm.NumberEntry.Append(8);
        vm.NumberEntry.CommitNow();
        await TestCatalog.Until(() => player.Loads.Count == 1);
        clock.Advance(Preview);
        await TestCatalog.SettleAsync();

        Assert.Equal(["Channel 7"], player.Loads.Select(l => l.Title));
    }

    [AvaloniaFact]
    public async Task LastChannel_SupersedesAPendingZap()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;
        await Select(vm, 1);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        await Select(vm, 7);
        await TestCatalog.Until(() => player.Loads.Count == 2);
        var zap = vm.ZapAsync(+1);
        await clock.WaitForTimersAsync(); // the zap to "Channel 8" is waiting for its debounce

        await vm.LastChannelAsync();
        clock.Advance(Zap);
        await zap;
        await TestCatalog.SettleAsync();

        Assert.Equal(["Channel 1", "Channel 7", "Channel 1"], player.Loads.Select(l => l.Title));
    }

    [AvaloniaFact]
    public async Task Enter_SupersedesAPendingZap()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;
        await Select(vm, 7);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        var zap = vm.ZapAsync(+1);
        await clock.WaitForTimersAsync(); // "Channel 8" is shown and waiting for its debounce; the list selection follows it
        await TestCatalog.Until(() => vm.SelectedChannel?.Name == "Channel 8");

        await vm.PlaySelectedFullscreenAsync(); // Enter: play the selected row now
        clock.Advance(Zap);
        await zap;
        await TestCatalog.SettleAsync();

        Assert.Equal(["Channel 7", "Channel 8"], player.Loads.Select(l => l.Title)); // the zap did not start it a second time
        Assert.True(vm.Player.IsFullscreen);
    }

    [AvaloniaFact]
    public async Task Zap_CancelsThePreviousZapTimerBeforeReadingTheNextRow()
    {
        var (cat, player, vm, clock) = await Open();
        using var _c = cat;
        await Select(vm, 2);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        var z1 = vm.ZapAsync(+1);
        await clock.WaitForTimersAsync();
        Assert.Equal(1, clock.ActiveTimers);

        var z2 = vm.ZapAsync(+1); // returns at its first await (the row read): z1's timer must already be gone
        Assert.Equal(0, clock.ActiveTimers);

        await clock.AdvanceAsync(Zap);
        await Task.WhenAll(z1, z2);
        Assert.Equal(["Channel 2", "Channel 4"], player.Loads.Select(l => l.Title));
    }

    [AvaloniaFact]
    public async Task UnreadableCredentials_StopPlayback_AndKeepTheCurrentChannelState()
    {
        using var cat = await TestCatalog.CreateAsync(5, 1);
        var player = new FakePlayer();
        var broken = false;
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => broken
            ? throw new Core.Sources.SourceException(SyncErrorKind.CredentialsNeeded, "Saved credentials can't be read on this PC. Enter them again.")
            : cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(player, null), Fast, new TestClock());
        await vm.InitializeAsync();
        await Select(vm, 1);
        await TestCatalog.Until(() => player.Loads.Count == 1);
        var stopsBefore = player.Stops;

        // Force the failure on the next Start(): a fresh view model reads the secrets again (they are cached per load).
        broken = true;
        await vm.ReloadAsync();
        await Select(vm, 3);
        await TestCatalog.Until(() => vm.Player.OverlayText is not null);

        Assert.Single(player.Loads);
        Assert.Equal(stopsBefore + 1, player.Stops);
        Assert.Equal("Channel 1", vm.Detail?.Name); // nothing was switched to the channel that couldn't be resolved
        Assert.Equal("Saved credentials can't be read on this PC. Enter them again.", vm.Player.OverlayText);
    }

    [AvaloniaFact]
    public async Task NowPlayingAndDetail_ToString_NeverPrintTheLogoAccount()
    {
        using var cat = await TestCatalog.CreateAsync(3, 1, logo: i => $"http://alice:s3cret@logos.example/{i}.png");
        var player = new FakePlayer();
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(player, null), Fast,
            new TestClock());
        await vm.InitializeAsync();
        await Select(vm, 1);
        await TestCatalog.Until(() => player.Loads.Count == 1);

        Assert.Equal("http://alice:s3cret@logos.example/1.png", vm.Player.Now!.Logo); // views still get the fetchable URL
        Assert.DoesNotContain("s3cret", vm.Player.Now.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", vm.Detail!.ToString(), StringComparison.Ordinal);
    }
}
