using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Storage;
using Zapline.Player;

namespace Zapline.App.ViewModels;

/// <summary>Debounces and delays; tests pass short ones.</summary>
/// <param name="RefreshCheck">Spec §4.5: how often the shell checks whether the active source is stale (Zero: never).</param>
/// <param name="StartupSyncDelay">How long after the first rows the launch-time stale sync waits (Zero: immediately).</param>
/// <param name="FollowUps">After the channels, refresh the guide and the library when stale (the app: true; hand-built test timings: false).</param>
public sealed record LiveTimings(TimeSpan Filter, TimeSpan Preview, TimeSpan Zap, TimeSpan History, TimeSpan NumberEntry,
    TimeSpan RefreshCheck = default, TimeSpan StartupSyncDelay = default, bool FollowUps = false)
{
    /// <summary>Spec §5.5, §6.3, §6.8: filter 150 ms, preview 300 ms, zap 300 ms, Recent after 10 s; number entry 1.5 s.</summary>
    public static readonly LiveTimings Default = new(
        TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300),
        TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1500), TimeSpan.FromHours(1), TimeSpan.FromSeconds(2.5), FollowUps: true);
}

/// <summary>
/// Spec §6.3 Live (layout A) and §5.5 zapping. State that must survive paging or a catalog swap is held as stable
/// keys, never row ids (§4.5). Every repository call is awaited off the UI thread; continuations return to it.
/// </summary>
public sealed partial class LiveViewModel : ObservableObject, IDisposable
{
    private readonly CatalogRepository _repo;
    private readonly Profile _profile;
    private readonly Func<ProfileSecrets> _secrets;
    private ProfileSecrets? _secretsCache;
    private SourceException? _secretsError;
    private IReadOnlyList<StreamCredential> _logoPairs = [];
    private readonly LiveTimings _timings;
    private readonly TimeProvider _time;
    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _zapCts;
    private CancellationTokenSource? _historyCts;
    private CancellationTokenSource? _noticeCts;
    private (ChannelQuery Query, int Index, int Count)? _launch;
    private int _playGeneration;
    private int _categoriesGeneration;
    private ListPrefetch? _prefetch;

    /// <summary>Count and page 0 of the list the first load is about to show, started alongside the categories.</summary>
    private sealed record ListPrefetch(ChannelQuery Query, Task<int> Count, Task<IReadOnlyList<ChannelSummary>> FirstPage);
    private bool _disposed;
    private string? _playingKey;
    private string? _lastKey;
    private string? _historyPendingKey;
    private bool _suppressPreview;
    private bool _suppressCategoryReload;
    private bool _refreshing;

    public LiveViewModel(CatalogRepository repo, Profile profile, Func<ProfileSecrets> secrets, PlayerViewModel player,
        LiveTimings? timings = null, TimeProvider? time = null, EpgRepository? epg = null)
    {
        _repo = repo;
        _epg = epg;
        _profile = profile;
        _secrets = secrets;
        _timings = timings ?? LiveTimings.Default;
        _time = time ?? TimeProvider.System;
        Player = player;
        NumberEntry = new NumberEntry(_timings.NumberEntry, _time);
        NumberEntry.Committed += OnNumberCommitted;
        Player.StatusApplied += OnPlayerStatus;
        Player.AspectChosen += OnAspectChosen;
        Player.FilmModeChosen += OnFilmModeChosen;
    }

    public PlayerViewModel Player { get; }

    public NumberEntry NumberEntry { get; }

    public Profile Profile => _profile;

    internal CatalogRepository Repository => _repo;

    public ObservableCollection<CategoryItem> Categories { get; } = [];

    /// <summary>Asks the view to scroll a row into view (zapping / number entry select off-screen rows).</summary>
    public event Action<int>? ScrollToIndexRequested;

    [ObservableProperty]
    public partial CategoryItem? SelectedCategory { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    [ObservableProperty]
    public partial PagedChannelList? Channels { get; set; }

    [ObservableProperty]
    public partial ChannelItem? SelectedChannel { get; set; }

    [ObservableProperty]
    public partial bool IsListLoading { get; set; } = true;

    [ObservableProperty]
    public partial bool IsCategoriesLoading { get; set; } = true;

    [ObservableProperty]
    public partial bool IsListEmpty { get; set; }

    /// <summary>
    /// Set by the shell: a sync is running for this profile. A category that has not loaded says "loading" only while
    /// one is; after a cancelled or failed sync it says so and points at Refresh instead of promising channels forever.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSyncing { get; set; }

    partial void OnIsSyncingChanged(bool value)
    {
        if (!_disposed && SelectedCategory is { IsPending: true } pending && IsListEmpty)
        {
            SetEmptyState(pending, 0);
        }
    }

    [ObservableProperty]
    public partial string EmptyTitle { get; set; } = "";

    [ObservableProperty]
    public partial string EmptyMessage { get; set; } = "";

    [ObservableProperty]
    public partial string ListTitle { get; set; } = "";

    [ObservableProperty]
    public partial string ListCountText { get; set; } = "";

    [ObservableProperty]
    public partial ChannelPlayInfo? Detail { get; set; }

    [ObservableProperty]
    public partial string? DetailCategoryName { get; set; }

    [ObservableProperty]
    public partial bool IsDetailFavorite { get; set; }

    /// <summary>Short-lived message near the number-entry badge ("No channel 99").</summary>
    [ObservableProperty]
    public partial string? Notice { get; set; }

    /// <summary>True only while <see cref="Channels"/> is being replaced by a refresh of the very same list: the view keeps its scroll offset.</summary>
    public bool KeepsScrollPosition { get; private set; }

    public async Task InitializeAsync(string? categoryKey = null, string? channelKey = null) =>
        await LoadCategoriesAsync(categoryKey ?? CategoryItem.AllKey, keepChannelKey: channelKey);

    /// <summary>After a catalog swap: re-resolve category, selection and the zapping list by stable key (§4.5).</summary>
    public async Task ReloadAsync()
    {
        if (_disposed)
        {
            return;
        }

        // While a stream plays the list on screen is updated in place (a new list makes the panel realize a whole viewport
        // of rows: a UI stall that drops video frames). Otherwise the old list's in-flight pages must not fill rows of a
        // superseded catalog.
        var inPlace = Player.HasStream && Channels is { IsCancelled: false };
        if (!inPlace)
        {
            Channels?.Cancel();
        }

        var categoryKey = SelectedCategory?.Key ?? CategoryItem.AllKey;
        var channelKey = SelectedChannel?.Key;
        _refreshing = true;
        try
        {
            await LoadCategoriesAsync(categoryKey, channelKey, inPlace);
        }
        finally
        {
            _refreshing = false;
        }

        if (_disposed || _launch is not { } launch || _playingKey is not { } playingKey)
        {
            return;
        }

        try
        {
            var count = await _repo.CountAsync(launch.Query, CancellationToken.None);
            var index = await _repo.IndexOfAsync(launch.Query, playingKey, CancellationToken.None);
            if (!_disposed && _playingKey == playingKey)
            {
                _launch = index >= 0 ? (launch.Query, index, count) : null;
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // keep the old zapping list; the next reload re-resolves it
        }
    }

    /// <summary>Enter / double-click on a row: play it now (no debounce) and go fullscreen.</summary>
    [RelayCommand]
    public async Task PlaySelectedFullscreenAsync()
    {
        if (SelectedChannel is not { IsLoaded: true } row || Channels is null)
        {
            return;
        }

        var generation = NewPlayIntent();
        if (row.Key != _playingKey || !Player.HasStream)
        {
            try
            {
                await PlayKeyAsync(row.Key, (Channels.Query, row.Index, Channels.Count), generation, CancellationToken.None);
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                return;
            }
        }

        if (!_disposed)
        {
            Player.IsFullscreen = true;
        }
    }

    [RelayCommand]
    public async Task ToggleFavoriteAsync(ChannelItem? item)
    {
        item ??= SelectedChannel;
        if (item is not { IsLoaded: true })
        {
            return;
        }

        item.IsFavorite = !item.IsFavorite;
        try
        {
            await _repo.SetFavoriteAsync(item.Key, item.IsFavorite, CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            item.IsFavorite = !item.IsFavorite; // the write did not happen: put the star back
            Forget(ShowNoticeAsync(StorageNotice));
            return;
        }

        if (Detail?.Key == item.Key)
        {
            IsDetailFavorite = item.IsFavorite;
        }

        await RefreshPinnedCountsQuietlyAsync();
    }

    [RelayCommand]
    public async Task ToggleDetailFavoriteAsync()
    {
        if (Detail is not { } detail)
        {
            return;
        }

        IsDetailFavorite = !IsDetailFavorite;
        try
        {
            await _repo.SetFavoriteAsync(detail.Key, IsDetailFavorite, CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            IsDetailFavorite = !IsDetailFavorite; // the write did not happen: put the star back
            Forget(ShowNoticeAsync(StorageNotice));
            return;
        }

        if (Channels?.FindLoaded(detail.Key) is { } row)
        {
            row.IsFavorite = IsDetailFavorite;
        }

        await RefreshPinnedCountsQuietlyAsync();
    }

    [RelayCommand]
    public async Task HideCategoryAsync(CategoryItem? category)
    {
        if (category is not { CanHide: true })
        {
            return;
        }

        try
        {
            await _repo.SetCategoryHiddenAsync(category.Key, true, CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            Forget(ShowNoticeAsync(StorageNotice));
            return;
        }

        var selected = SelectedCategory?.Key == category.Key ? CategoryItem.AllKey : SelectedCategory?.Key;
        await LoadCategoriesAsync(selected ?? CategoryItem.AllKey, SelectedChannel?.Key);
    }

    /// <summary>Fullscreen ↑/↓ (spec §5.5): walk the launch list with wrap; overlay now, load after the debounce.</summary>
    public async Task ZapAsync(int delta)
    {
        if (_disposed || _launch is not { Count: > 0 } launch)
        {
            return;
        }

        var generation = NewPlayIntent(); // also cancels the previous zap's timer BEFORE this zap's row is read
        var next = (((launch.Index + delta) % launch.Count) + launch.Count) % launch.Count;
        _launch = launch with { Index = next };
        try
        {
            var rows = await _repo.GetPageAsync(launch.Query, next, 1, CancellationToken.None);
            if (rows.Count == 0 || !IsCurrent(generation))
            {
                return; // a newer play intent was issued while this row was being read: reads can finish out of order
            }

            var row = rows[0];
            Player.ShowPending(new NowPlaying(row.Key, row.Number, row.Name, FillLogo(row.Logo), CategoryName(row.CategoryKey)));
            Forget(SelectSilentlyAsync(launch.Query, next));

            var cts = _zapCts = new CancellationTokenSource();
            await Task.Delay(_timings.Zap, _time, cts.Token);
            var info = await _repo.GetChannelAsync(row.Key, cts.Token);
            if (info is not null && !cts.IsCancellationRequested && IsCurrent(generation))
            {
                Start(info);
            }
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer play intent
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the catalog is being swapped or closed: the next zap retries
        }
    }

    /// <summary>The channel currently (or last) started on this page; null when nothing played.</summary>
    internal string? PlayingKey => _playingKey;

    /// <summary>D13: Live is shown again after a page that stopped playback: restart the same channel (no zap debounce).</summary>
    public async Task<bool> ResumePlaybackAsync(string key)
    {
        if (_disposed)
        {
            return false;
        }

        var generation = NewPlayIntent();
        try
        {
            var info = await _repo.GetChannelAsync(key, CancellationToken.None);
            if (info is not null && IsCurrent(generation))
            {
                Start(info);
                return true;
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the catalog is being swapped or closed: the next zap retries
        }

        return false;
    }

    /// <summary>D13: a page that stops live cancels every pending start (preview, zap, number entry, resume).</summary>
    internal void CancelPendingPlay()
    {
        NumberEntry.Cancel();
        NewPlayIntent();
    }

    /// <summary>Backspace (spec §5.5): toggle to the previously watched channel.</summary>
    public async Task LastChannelAsync()
    {
        if (_disposed)
        {
            return;
        }

        var generation = NewPlayIntent();
        try
        {
            if (_lastKey is null || await _repo.GetChannelAsync(_lastKey, CancellationToken.None) is not { } info || !IsCurrent(generation))
            {
                return;
            }

            await StartWithCategoryLaunchAsync(info, generation);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the catalog is being swapped or closed
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        GuideMatch?.Dispose();
        _playGeneration++;
        Player.StatusApplied -= OnPlayerStatus;
        Player.AspectChosen -= OnAspectChosen;
        Player.FilmModeChosen -= OnFilmModeChosen;
        NumberEntry.Committed -= OnNumberCommitted;
        NumberEntry.Cancel();
        _listCts?.Cancel();
        _previewCts?.Cancel();
        _zapCts?.Cancel();
        _historyCts?.Cancel();
        _noticeCts?.Cancel();
        _guideTickCts?.Cancel();
        Channels?.Cancel();
    }

    partial void OnSelectedCategoryChanged(CategoryItem? value)
    {
        if (!_suppressCategoryReload && value is not null)
        {
            Forget(ReloadListAsync(SelectedChannel?.Key, debounce: false));
        }
    }

    partial void OnFilterTextChanged(string value)
    {
        if (!_suppressCategoryReload)
        {
            Forget(ReloadListAsync(SelectedChannel?.Key, debounce: true));
        }
    }

    partial void OnSelectedChannelChanged(ChannelItem? value)
    {
        if (_disposed || _suppressPreview || value is null || Channels is null)
        {
            return;
        }

        var generation = NewPlayIntent(); // the user picked a channel: it supersedes any pending zap or earlier preview
        if (value.IsLoaded)
        {
            Forget(PreviewAsync(value.Key, (Channels.Query, value.Index, Channels.Count), generation));
        }
        else
        {
            Forget(PreviewWhenLoadedAsync(value, Channels, generation));
        }
    }

    /// <summary>
    /// End, PgDn bursts and fast scrolling can select a row whose page is still loading. Preview it once the page
    /// fills, but only if it is still the selection in the same list.
    /// </summary>
    private async Task PreviewWhenLoadedAsync(ChannelItem item, PagedChannelList list, int generation)
    {
        await list.EnsurePageAsync(item.Index);
        if (IsCurrent(generation) && !_suppressPreview && item.IsLoaded && ReferenceEquals(SelectedChannel, item) && ReferenceEquals(Channels, list))
        {
            await PreviewAsync(item.Key, (list.Query, item.Index, list.Count), generation);
        }
    }

    private async Task LoadCategoriesAsync(string selectKey, string? keepChannelKey, bool inPlace = false)
    {
        var generation = ++_categoriesGeneration;
        IsCategoriesLoading = true;
        try
        {
            // The first-load reads are independent (each takes its own pooled read connection; WAL lets them overlap), so they
            // run together instead of one after another. When "All channels" is what will be shown, its page 0 starts
            // right away too, instead of after the categories and the counts have been applied.
            var secretsTask = LoadSecretsAsync();
            var providerTask = _repo.GetCategoriesAsync(CancellationToken.None);
            var allTask = _repo.CountAsync(ChannelQuery.All, CancellationToken.None);
            var favoritesTask = _repo.CountAsync(new ChannelQuery(ChannelListKind.Favorites), CancellationToken.None);
            var recentTask = _repo.CountAsync(new ChannelQuery(ChannelListKind.Recent), CancellationToken.None);
            var prefetch = selectKey == CategoryItem.AllKey && FilterText.Trim().Length == 0
                ? new ListPrefetch(ChannelQuery.All, allTask, _repo.GetPageAsync(ChannelQuery.All, 0, PagedChannelList.DefaultPageSize, CancellationToken.None))
                : null;
            await Task.WhenAll(secretsTask, providerTask, allTask, favoritesTask, recentTask, prefetch?.FirstPage ?? Task.CompletedTask); // observes every failure

            var (provider, all, favorites, recent) = (providerTask.Result, allTask.Result, favoritesTask.Result, recentTask.Result);
            if (_disposed || generation != _categoriesGeneration)
            {
                return; // a newer load (or Dispose) owns the categories now
            }

            _suppressCategoryReload = true;
            try
            {
                Categories.Clear();
                Categories.Add(new CategoryItem(CategoryItem.FavoritesKey, "Favorites", "\uE734", new ChannelQuery(ChannelListKind.Favorites)) { Count = favorites });
                Categories.Add(new CategoryItem(CategoryItem.RecentKey, "Recent", "\uE81C", new ChannelQuery(ChannelListKind.Recent)) { Count = recent });
                Categories.Add(new CategoryItem(CategoryItem.AllKey, "All channels", "\uE8FD", ChannelQuery.All) { Count = all });
                foreach (var c in provider)
                {
                    Categories.Add(new CategoryItem(c.Key, c.Name, null, ChannelQuery.ForCategory(c.Key)) { Count = c.ChannelCount, IsLoaded = c.Loaded });
                }

                SelectedCategory = Categories.FirstOrDefault(c => c.Key == selectKey) ?? Categories[2];
            }
            finally
            {
                _suppressCategoryReload = false;
            }

            IsCategoriesLoading = false;
            _prefetch = prefetch;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            if (generation == _categoriesGeneration)
            {
                ShowLoadFailure(); // flags reset: the next Reload/Initialize is a clean retry
            }

            return;
        }

        await ReloadListAsync(keepChannelKey, debounce: false, inPlace);
    }

    private async Task ReloadListAsync(string? keepKey, bool debounce, bool inPlace = false)
    {
        _listCts?.Cancel();
        var cts = _listCts = new CancellationTokenSource();
        var ct = cts.Token;
        try
        {
            if (debounce)
            {
                await Task.Delay(_timings.Filter, _time, ct);
            }

            if (_disposed || SelectedCategory is not { } category)
            {
                return;
            }

            var query = category.Query.WithFilter(FilterText);
            if (inPlace && Channels is { IsCancelled: false, Count: > 0 } current && current.Query == query
                && await RefreshInPlaceAsync(current, category, query, keepKey, ct))
            {
                return;
            }

            IsListLoading = true;
            var pre = _prefetch is { } p && p.Query == query ? p : null; // the first load's head start, used once
            _prefetch = null;
            var count = pre is not null ? await pre.Count : await _repo.CountAsync(query, ct);
            var firstPage = pre?.FirstPage;
            var list = new PagedChannelList(query, count,
                (o, l, c) => o == 0 && l == PagedChannelList.DefaultPageSize && Interlocked.Exchange(ref firstPage, null) is { } started
                    ? started
                    : _repo.GetPageAsync(query, o, l, c),
                resolveLogo: FillLogo,
                fetchNow: _epg is null ? null : FetchNowAsync,
                now: _time.GetUtcNow);
            list.SetPlaying(_playingKey);
            if (count > 0)
            {
                // Superseded while page 0 is in flight: cancel this (not yet published) list's fetch too.
                using var registration = ct.Register(static l => ((PagedChannelList)l!).Cancel(), list);
                await list.EnsurePageAsync(0);
            }

            ct.ThrowIfCancellationRequested();
            Channels?.Cancel();
            _suppressPreview = true;
            // A refresh of the list on screen (a checkpoint of a partial catalog landing) must not throw the user back to the top.
            KeepsScrollPosition = _refreshing && Channels is { } shown && shown.Query == query;
            try
            {
                Channels = list;
                SelectedChannel = null;
            }
            finally
            {
                _suppressPreview = false;
                KeepsScrollPosition = false;
            }

            ListTitle = category.Name;
            ListCountText = count == 1 ? "1 channel" : string.Create(CultureInfo.CurrentCulture, $"{count:N0} channels");
            SetEmptyState(category, count);
            IsListLoading = false;
            Forget(ArmGuideTickAsync());

            if (keepKey is not null && count > 0)
            {
                var index = await _repo.IndexOfAsync(query, keepKey, ct);
                if (index >= 0)
                {
                    SelectSilently(query, index);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // superseded
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            if (!ct.IsCancellationRequested)
            {
                ShowLoadFailure();
            }
        }
    }

    /// <summary>
    /// The same list after a sync, while a channel plays: the rows are updated where they are (no new list, no re-realized
    /// rows), the selection follows its channel, the scroll position stays. False when the list can't be kept (it was
    /// cancelled, or the new one is empty): the caller then replaces it as usual.
    /// </summary>
    private async Task<bool> RefreshInPlaceAsync(PagedChannelList shown, CategoryItem category, ChannelQuery query, string? keepKey, CancellationToken ct)
    {
        var count = await _repo.CountAsync(query, ct);
        if (count == 0)
        {
            return false;
        }

        var pending = await shown.PrepareRefreshAsync(count, ct);
        var keepIndex = pending is null || keepKey is null ? -1 : await _repo.IndexOfAsync(query, keepKey, ct);
        ct.ThrowIfCancellationRequested();
        if (pending is null || _disposed || !ReferenceEquals(Channels, shown) || shown.IsCancelled)
        {
            return false;
        }

        _suppressPreview = true;
        try
        {
            shown.ApplyRefresh(pending);
            var wanted = keepIndex >= 0 && keepIndex < shown.Count ? shown[keepIndex] : null;
            if (!ReferenceEquals(SelectedChannel, wanted))
            {
                SelectedChannel = wanted;
            }
        }
        finally
        {
            _suppressPreview = false;
        }

        _prefetch = null;
        ListTitle = category.Name;
        ListCountText = count == 1 ? "1 channel" : string.Create(CultureInfo.CurrentCulture, $"{count:N0} channels");
        SetEmptyState(category, count);
        IsListLoading = false;
        Forget(ArmGuideTickAsync());
        return true;
    }

    /// <summary>The catalog couldn't be read (busy during a swap, closed): say so and allow a retry.</summary>
    private void ShowLoadFailure()
    {
        IsCategoriesLoading = false;
        IsListLoading = false;
        IsListEmpty = true;
        EmptyTitle = "Couldn't load channels";
        EmptyMessage = "Try again in a moment.";
    }

    private void SetEmptyState(CategoryItem category, int count)
    {
        IsListEmpty = count == 0;
        if (count > 0)
        {
            return;
        }

        (EmptyTitle, EmptyMessage) = FilterText.Trim() is { Length: > 0 } f
            ? ($"No channels match “{f}”", "Check the spelling, or search in All channels.")
            : category.Key switch
            {
                CategoryItem.FavoritesKey => ("No favorites yet", "Press S or click the star on a channel to pin it here."),
                CategoryItem.RecentKey => ("Nothing watched yet", "Channels you watch for more than 10 seconds show up here."),
                _ when category.IsPending && IsSyncing => ("Still loading this category", "Its channels are on the way."),
                _ when category.IsPending => ("Not loaded yet", "Press Refresh to load this category."),
                _ => ("This category is empty", "Your provider sent no channels for it."),
            };
    }

    /// <summary>Selects a row without starting a preview (zapping/number entry already decided what plays).</summary>
    private void SelectSilently(ChannelQuery query, int index) => Forget(SelectSilentlyAsync(query, index));

    private async Task SelectSilentlyAsync(ChannelQuery query, int index)
    {
        if (_disposed || Channels is not { } list || list.Query != query || index >= list.Count)
        {
            return;
        }

        await list.EnsurePageAsync(index);
        if (_disposed || !ReferenceEquals(Channels, list))
        {
            return;
        }

        _suppressPreview = true;
        try
        {
            SelectedChannel = list[index];
        }
        finally
        {
            _suppressPreview = false;
        }

        ScrollToIndexRequested?.Invoke(index);
    }

    private async Task PreviewAsync(string key, (ChannelQuery, int, int) launch, int generation)
    {
        var cts = _previewCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(_timings.Preview, _time, cts.Token);
            if (key != _playingKey || !Player.HasStream)
            {
                await PlayKeyAsync(key, launch, generation, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // the user moved on
        }
    }

    private async Task PlayKeyAsync(string key, (ChannelQuery Query, int Index, int Count) launch, int generation, CancellationToken ct)
    {
        var info = await _repo.GetChannelAsync(key, ct);
        if (info is null || ct.IsCancellationRequested || !IsCurrent(generation))
        {
            return;
        }

        _launch = launch;
        Start(info);
    }

    private async Task StartWithCategoryLaunchAsync(ChannelPlayInfo info, int generation)
    {
        var query = Channels?.Query is { } current && await _repo.IndexOfAsync(current, info.Key, CancellationToken.None) >= 0
            ? current
            : ChannelQuery.ForCategory(info.CategoryKey);
        var count = await _repo.CountAsync(query, CancellationToken.None);
        var index = await _repo.IndexOfAsync(query, info.Key, CancellationToken.None);
        if (!IsCurrent(generation))
        {
            return; // another channel was chosen while these reads were running
        }

        _launch = (query, Math.Max(0, index), count);
        Start(info);
        await SelectSilentlyAsync(query, Math.Max(0, index));
    }

    /// <summary>Every user play intent (preview, zap, number, last, Enter) takes a new generation and cancels pending timers.</summary>
    private int NewPlayIntent()
    {
        _previewCts?.Cancel();
        _zapCts?.Cancel();
        return ++_playGeneration;
    }

    private bool IsCurrent(int generation) => !_disposed && generation == _playGeneration;

    private void Start(ChannelPlayInfo info)
    {
        if (_disposed)
        {
            return;
        }

        StreamTarget target;
        try
        {
            target = StreamUrls.ForChannel(_profile, ResolveSecrets(), info); // fills M3U account placeholders
        }
        catch (SourceException ex)
        {
            // Nothing is switched: the previous channel's identity stays as it was, but its playback is stopped.
            _historyCts?.Cancel();
            _historyPendingKey = null;
            Player.Stop();
            Player.ShowMessage(ex.Message); // "Credentials needed" text, never a URL
            return;
        }

        if (_playingKey != info.Key)
        {
            _lastKey = _playingKey;
        }

        _playingKey = info.Key;
        Channels?.SetPlaying(info.Key);
        var filledLogo = FillLogo(info.Logo);
        Detail = info with { Logo = filledLogo };
        DetailCategoryName = CategoryName(info.CategoryKey);
        IsDetailFavorite = Channels?.FindLoaded(info.Key)?.IsFavorite ?? false;
        Forget(RefreshDetailFavoriteAsync(info.Key));
        Forget(LoadDetailGuideAsync(info.Key));
        Forget(RefreshGuideMatchAsync(info.Key));

        // Every channel starts from Auto (queued ahead of the load); a remembered pref then lands as soon as it is read.
        // Film mode is cleared the same way (queued ahead of the load, so hwdec and the filter are in place before loadfile).
        Player.ApplyAspect(AspectMode.Auto);
        Player.ApplyFilmMode(false);
        Forget(ApplyRememberedAspectAsync(info.Key));
        Forget(ApplyRememberedFilmModeAsync(info.Key));
        Player.Play(new PlayRequest(target.Url, StreamKind.Live, info.Name, target.UserAgent, target.Referrer, CastUrl: target.CastUrl),
            new NowPlaying(info.Key, info.Number, info.Name, filledLogo, DetailCategoryName));
        _historyCts?.Cancel();
        _historyPendingKey = info.Key;
    }

    private async Task ApplyRememberedAspectAsync(string key)
    {
        var stored = await _repo.GetAspectAsync(key, CancellationToken.None); // off the UI thread (SQLite reader)
        if (_disposed || _playingKey != key || Player.Aspect != AspectMode.Auto)
        {
            return; // another channel took over, or the user already picked something for this one
        }

        var mode = AspectModes.FromStoredKey(stored);
        if (mode != AspectMode.Auto)
        {
            Player.ApplyAspect(mode);
        }
    }

    private async Task ApplyRememberedFilmModeAsync(string key)
    {
        var on = await _repo.GetFilmModeAsync(key, CancellationToken.None); // off the UI thread (SQLite reader)
        if (_disposed || _playingKey != key || Player.FilmMode || !on)
        {
            return; // another channel took over, or the user already switched it
        }

        Player.ApplyFilmMode(true);
    }

    private void OnFilmModeChosen(string key, bool on)
    {
        if (Player.IsVodActive)
        {
            return;
        }

        Forget(_repo.SetFilmModeAsync(key, on, CancellationToken.None));
    }

    private void OnAspectChosen(string key, AspectMode mode)
    {
        if (Player.IsVodActive)
        {
            return;
        }

        Forget(_repo.SetAspectAsync(key, AspectModes.StoredKey(mode), CancellationToken.None));
    }

    private async Task RefreshDetailFavoriteAsync(string key)
    {
        var favorite = await _repo.IsFavoriteAsync(key, CancellationToken.None);
        if (!_disposed && Detail?.Key == key)
        {
            IsDetailFavorite = favorite;
        }
    }

    /// <summary>
    /// Spec §6.3: a live channel enters Recent after 10 s of playback, so zapped-past channels don't. The key stays
    /// pending and the timer restarts on every Playing status for the current channel: a stale Playing queued from the
    /// previous channel can't start (or consume) the clock before the new channel really plays.
    /// </summary>
    private void OnPlayerStatus(PlayerStatus status)
    {
        if (Player.IsVodActive)
        {
            return;
        }

        if (_disposed || status.State != PlayerState.Playing || _historyPendingKey is not { } key || key != _playingKey)
        {
            return;
        }

        _historyCts?.Cancel();
        var cts = _historyCts = new CancellationTokenSource();
        Forget(RecordHistoryLaterAsync(key, cts.Token));
    }

    private async Task RecordHistoryLaterAsync(string key, CancellationToken ct)
    {
        try
        {
            await Task.Delay(_timings.History, _time, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested || _disposed || key != _playingKey
            || Player.Status.State is not (PlayerState.Playing or PlayerState.Paused or PlayerState.Buffering) || Player.IsVodActive)
        {
            return;
        }

        await _repo.RecordHistoryAsync(key, _time.GetUtcNow(), CancellationToken.None);
        if (_historyPendingKey == key)
        {
            _historyPendingKey = null;
        }

        await RefreshPinnedCountsAsync();
    }

    private void OnNumberCommitted(int number) => Forget(JumpToNumberAsync(number));

    private async Task JumpToNumberAsync(int number)
    {
        if (_disposed)
        {
            return;
        }

        var generation = NewPlayIntent();
        var info = await _repo.GetChannelByNumberAsync(number, CancellationToken.None);
        if (!IsCurrent(generation))
        {
            return;
        }

        if (info is null)
        {
            Forget(ShowNoticeAsync(string.Create(CultureInfo.InvariantCulture, $"No channel {number}")));
            return;
        }

        await StartWithCategoryLaunchAsync(info, generation);
    }

    private async Task ShowNoticeAsync(string text)
    {
        _noticeCts?.Cancel();
        var cts = _noticeCts = new CancellationTokenSource();
        Notice = text;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _time, cts.Token);
            Notice = null;
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Background work must never take the app down: storage failures and the like end the task quietly.</summary>
    private static async void Forget(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Live view background task failed: " + ex.GetType().Name);
        }
    }

    private static bool IsStorageFailure(Exception ex) => ex is SqliteException or ObjectDisposedException or IOException or UnauthorizedAccessException;

    private const string StorageNotice = "Couldn't save that change. Try again in a moment.";

    /// <summary>The sidebar counts are cosmetic: when the catalog can't be read they stay as they were.</summary>
    private async Task RefreshPinnedCountsQuietlyAsync()
    {
        try
        {
            await RefreshPinnedCountsAsync();
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the next catalog load refreshes them
        }
    }

    private async Task RefreshPinnedCountsAsync()
    {
        var favorites = await _repo.CountAsync(new ChannelQuery(ChannelListKind.Favorites), CancellationToken.None);
        var recent = await _repo.CountAsync(new ChannelQuery(ChannelListKind.Recent), CancellationToken.None);
        if (_disposed)
        {
            return;
        }

        foreach (var c in Categories)
        {
            if (c.Key == CategoryItem.FavoritesKey)
            {
                c.Count = favorites;
            }
            else if (c.Key == CategoryItem.RecentKey)
            {
                c.Count = recent;
            }
        }
    }

    /// <summary>
    /// DPAPI decryption happens once per catalog load, off the UI thread. Play and the logo placeholders then use the
    /// cached secrets; a sync that adds account pairs always ends in <see cref="ReloadAsync"/>, which refreshes them.
    /// </summary>
    private async Task LoadSecretsAsync()
    {
        try
        {
            var secrets = await Task.Run(_secrets);
            _secretsCache = secrets;
            _secretsError = null;
            _logoPairs = secrets.StreamCredentials ?? [];
            PublishStatsSecrets(secrets);
        }
        catch (SourceException ex)
        {
            _secretsCache = null;
            _secretsError = ex;
            _logoPairs = [];
            PublishStatsSecrets(null);
        }
    }

    /// <summary>Hands the account literals to the stats overlay so it can mask them. They are never logged.</summary>
    private void PublishStatsSecrets(ProfileSecrets? secrets)
    {
        var list = new List<string>();
        if (secrets is not null)
        {
            list.AddRange(new[] { secrets.XtreamUsername, secrets.XtreamPassword, secrets.M3uUrl }.OfType<string>());
            foreach (var pair in secrets.StreamCredentials ?? [])
            {
                list.Add(pair.Username);
                list.Add(pair.Password);
            }
        }

        var literals = list.Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).OrderByDescending(x => x.Length).ToArray(); // longest first: masking a prefix must not leave the rest visible
        Player.Stats.Secrets = () => literals;
    }

    /// <exception cref="SourceException">The credentials can't be read (CredentialsNeeded).</exception>
    private ProfileSecrets ResolveSecrets() => _secretsCache ?? (_secretsError is not null ? throw _secretsError : _secrets());

    /// <summary>
    /// Stored logo URLs can carry {zl:u:N}/{zl:p:N} account placeholders. The filled URL goes only to ChannelLogo/LogoCache,
    /// never to a log or to text. Null when a pair is missing (the monogram shows instead).
    /// </summary>
    internal string? FillLogo(string? logo) =>
        string.IsNullOrEmpty(logo) || !logo.Contains("{zl:", StringComparison.Ordinal) ? logo : StreamCredentials.Fill(logo, _logoPairs);

    private string? CategoryName(string key) => Categories.FirstOrDefault(c => c.Key == key)?.Name;
}
