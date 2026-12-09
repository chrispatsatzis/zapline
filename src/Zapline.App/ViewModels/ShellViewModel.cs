using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;
using Zapline.Core.Storage;
using Zapline.Core.Sync;

namespace Zapline.App.ViewModels;

public sealed record ProfileItem(string Id, string Name, string KindText, bool IsActive);

/// <summary>
/// Spec §6.2 shell: nav rail (Live, Guide), the active profile and switcher, the current page (onboarding or Live),
/// the background sync and its follow-ups (guide, library) (startup when stale, manual Refresh) and its banner.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly ProfileStore _store;
    private readonly SyncService _sync;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly LiveTimings _timings;
    private CancellationTokenSource? _syncCts;
    private CancellationTokenSource? _bannerCts;
    private CancellationTokenSource? _refreshTimerCts;
    private bool _disposed;
    private LiveViewModel? _live;
    private GuideViewModel? _guide;
    private OnboardingViewModel? _onboarding;
    private int _openGeneration;
    private int _syncGeneration;
    private string? _syncProfileId;

    public ShellViewModel(ProfileStore store, SyncService sync, PlayerViewModel player, HttpClient http, TimeProvider time,
        LiveTimings? timings = null, UpdatesViewModel? updates = null)
    {
        _store = store;
        _sync = sync;
        _http = http;
        _time = time;
        _timings = timings ?? LiveTimings.Default;
        Player = player;
        Updates = updates ?? new UpdatesViewModel(() => UnsupportedUpdater.Instance, store, time);
        LoadWarning = store.LoadWarning;
        var ui = Avalonia.Threading.Dispatcher.UIThread; // captured on the UI thread: sync events come from background threads
        _sync.CatalogSwapped += id => ui.Post(() => Forget(OnCatalogSwappedAsync(id)));
        _sync.LibraryKindSwapped += (id, kind) => ui.Post(() => Forget(OnLibraryKindSwappedAsync(id, kind)));
        _sync.LibrarySwapped += id => ui.Post(() => ScheduleSearchIndex(id));
        _sync.GuideSwapped += id => ui.Post(() => Forget(OnGuideSwappedAsync(id)));
    }

    public PlayerViewModel Player { get; }

    /// <summary>M5: the update check, the title-bar notice and Settings → About.</summary>
    public UpdatesViewModel Updates { get; }

    public ObservableCollection<ProfileItem> Profiles { get; } = [];

    /// <summary>Spec §6.2: the remembered window placement (null on first run).</summary>
    public WindowPlacement? SavedWindow => _store.Window;

    public void SaveWindow(WindowPlacement placement) => _store.SaveWindow(placement);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNavigation), nameof(Live), nameof(IsLivePage), nameof(IsGuidePage), nameof(IsMoviesPage), nameof(IsSeriesPage), nameof(IsFavoritesPage), nameof(IsSettingsPage))]
    public partial object? CurrentPage { get; set; }

    public LiveViewModel? Live => CurrentPage as LiveViewModel;

    /// <summary>The rail and title-bar actions hide during first-run onboarding.</summary>
    public bool ShowNavigation => CurrentPage is LiveViewModel or GuideViewModel or LibraryPageViewModel or FavoritesViewModel or SettingsViewModel;

    public bool IsLivePage => CurrentPage is LiveViewModel;

    public bool IsGuidePage => CurrentPage is GuideViewModel;

    public bool IsMoviesPage => CurrentPage is MoviesViewModel;

    public bool IsSeriesPage => CurrentPage is SeriesViewModel;

    public bool IsFavoritesPage => CurrentPage is FavoritesViewModel;

    public bool IsSettingsPage => CurrentPage is SettingsViewModel;

    [RelayCommand]
    private async Task ShowGuideAsync()
    {
        if (_live is not { } live || _epg is not { } epg || CurrentPage is GuideViewModel)
        {
            return;
        }

        var guide = _guide = new GuideViewModel(live.Repository, epg, live, _time);
        guide.WatchRequested += OnGuideWatchRequested;
        CurrentPage = guide;
        if (_store.Active is { } active)
        {
            await LoadGuideSettingsAsync(active);
        }

        await guide.InitializeAsync();
        await RefreshGuideStatusAsync();
    }

    [RelayCommand]
    private void ShowLive()
    {
        DisposeGuide();
        if (_live is { } live)
        {
            CurrentPage = live;
            if (_stoppedLiveKey is { } key && !Player.IsVodActive)
            {
                Forget(ResumeLiveAsync(live, key));
            }
        }
    }

    // The key is kept until the resume has really started, so leaving Live again before it does keeps it (D13).
    private async Task ResumeLiveAsync(LiveViewModel live, string key)
    {
        if (await live.ResumePlaybackAsync(key) && _stoppedLiveKey == key)
        {
            _stoppedLiveKey = null;
        }
    }

    private void OnGuideWatchRequested(string? categoryKey, string channelKey)
    {
        DisposeGuide();
        _stoppedLiveKey = null; // the Guide starts a channel itself
        if (_live is not { } live)
        {
            return;
        }

        CurrentPage = live;
        Forget(live.PlayFromGuideAsync(categoryKey, channelKey, fullscreen: true));
    }

    private void DisposeGuide()
    {
        var old = _guide;
        _guide = null;
        if (old is not null)
        {
            old.WatchRequested -= OnGuideWatchRequested;
            old.Dispose();
        }
    }

    [ObservableProperty]
    public partial string ActiveProfileName { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ActivityText))]
    public partial bool IsSyncing { get; set; }

    partial void OnIsSyncingChanged(bool value)
    {
        if (_live is { } live)
        {
            live.IsSyncing = value && _syncProfileId == live.Profile.Id;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivityText))]
    public partial string? SyncText { get; set; }

    [ObservableProperty]
    public partial string? BannerText { get; set; }

    /// <summary>
    /// <see cref="ProfileStore.LoadWarning"/>: settings.json was unreadable (reset) or written by a newer version
    /// (read-only). A non-blocking banner, shown until dismissed; null when settings loaded cleanly.
    /// </summary>
    [ObservableProperty]
    public partial string? LoadWarning { get; set; }

    [ObservableProperty]
    public partial bool BannerIsError { get; set; }

    public async Task StartAsync()
    {
        Updates.Start(); // D7: independent of the source; onboarding included
        RefreshProfiles();
        if (_store.Active is not { } profile)
        {
            ShowOnboarding();
            return;
        }

        await OpenLiveAsync(profile);
        StartRefreshTimer(profile);
        if (_timings.StartupSyncDelay > TimeSpan.Zero)
        {
            Forget(SyncIfStaleAfterAsync(profile, _timings.StartupSyncDelay)); // the first rows paint before any sync work starts
        }
        else
        {
            await SyncIfStaleAsync(profile);
        }
    }

    /// <summary>Spec §4.5: while the app runs, the active source is re-checked every hour (or its own interval if shorter).</summary>
    private void StartRefreshTimer(Profile profile)
    {
        _refreshTimerCts?.Cancel();
        _refreshTimerCts = null;
        if (_disposed || _timings.RefreshCheck <= TimeSpan.Zero)
        {
            return;
        }

        var period = TimeSpan.FromTicks(Math.Min(_timings.RefreshCheck.Ticks, profile.RefreshInterval.Ticks));
        var cts = _refreshTimerCts = new CancellationTokenSource();
        Forget(RefreshLoopAsync(period, cts.Token));
    }

    private async Task RefreshLoopAsync(TimeSpan period, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(period, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                // Not while the wizard is open, and always the profile that is active now.
                if (CurrentPage is not OnboardingViewModel && _store.Active is { } active)
                {
                    await SyncIfStaleAsync(active);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // restarted for another profile, or disposed
        }
    }

    private async Task SyncIfStaleAfterAsync(Profile profile, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _time, _refreshTimerCts?.Token ?? CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            return; // switched profiles or shut down before the delay ended
        }

        if (_store.Active?.Id == profile.Id)
        {
            await SyncIfStaleAsync(profile);
        }
    }

    public void Dispose()
    {
        Updates.Dispose();
        Vod?.Dispose();
        _disposed = true;
        _refreshTimerCts?.Cancel();
        _syncCts?.Cancel();
        CancelBackground();
        _bannerCts?.Cancel();
        DisposeLive();
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        if (_store.Active is { } profile)
        {
            await RunSyncAsync(profile, manual: true);
        }
    }

    private bool CanRefresh() => !IsSyncing;

    [RelayCommand]
    private void AddSource()
    {
        Player.Stop(); // no audio behind the wizard
        ShowOnboarding();
    }

    [RelayCommand]
    private async Task SwitchProfileAsync(ProfileItem? item)
    {
        if (item is null || item.IsActive)
        {
            return;
        }

        // Order matters: the old Live view model goes first, so a pending preview/zap/number entry can't restart the
        // old channel after the player is stopped, and the old profile's sync and banner stop owning the shell.
        DisposeLive();
        CurrentPage = null; // no disposed page stays on screen while the new profile opens (review M9)
        CancelRunningSync();
        CancelBackground();
        _refreshTimerCts?.Cancel(); // restarted below for the profile that ends up active
        string? failure = null;
        try
        {
            await Task.Run(() => _store.SetActive(item.Id)); // writes settings.json: off the UI thread
        }
        catch (SettingsReadOnlyException ex)
        {
            failure = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            failure = SwitchFailedText;
        }

        Player.Stop();
        RefreshProfiles();
        var profile = _store.Active;
        if (profile is not null)
        {
            await OpenLiveAsync(profile); // on failure this re-opens the profile that is still active
            StartRefreshTimer(profile);
        }

        if (failure is not null)
        {
            ShowBanner(failure, error: true);
        }
        else if (profile is not null)
        {
            await SyncIfStaleAsync(profile);
        }
    }

    private const string SwitchFailedText = "Couldn't switch source. Check that Zapline can write to its data folder, then try again.";

    [RelayCommand]
    private void DismissBanner() => BannerText = null;

    [RelayCommand]
    private void DismissLoadWarning() => LoadWarning = null;

    [RelayCommand]
    private void CancelSync() => _syncCts?.Cancel();

    private void ShowOnboarding()
    {
        DisposeGuide();
        DetachOnboarding();
        var onboarding = _onboarding = new OnboardingViewModel(_store, _sync, _http, _time);
        onboarding.Completed += OnOnboardingCompleted;
        onboarding.Cancelled += OnOnboardingCancelled;
        CurrentPage = onboarding;
    }

    /// <summary>The wizard page is being abandoned or has finished: nothing it raises later may steer the shell.</summary>
    private void DetachOnboarding()
    {
        if (_onboarding is { } onboarding)
        {
            onboarding.Completed -= OnOnboardingCompleted;
            onboarding.Cancelled -= OnOnboardingCancelled;
            _onboarding = null;
        }
    }

    private void OnOnboardingCompleted(Profile profile) => Forget(OnOnboardingCompletedAsync(profile));

    private void OnOnboardingCancelled() => Forget(ReturnToLiveAsync());

    private async Task OnOnboardingCompletedAsync(Profile profile)
    {
        var handoff = _onboarding?.Handoff; // read before the first await: the wizard is detached while Live opens
        DisposeLive();
        CancelRunningSync();
        CancelBackground();
        Player.Stop();
        RefreshProfiles();
        if (handoff is not null)
        {
            AdoptSync(profile, handoff);
        }

        await OpenLiveAsync(profile);
        StartRefreshTimer(profile);
        if (handoff is null)
        {
            Forget(RunFollowUpsAsync(profile)); // the first sync finished inside the wizard: no hand-off will start the guide
        }
    }

    private async Task ReturnToLiveAsync()
    {
        if (_store.Active is not { } profile)
        {
            return;
        }

        if (_live is { } live && live.Profile.Id == profile.Id)
        {
            // Cancelled the wizard: the page we left is still this profile's, so keep it (no reload, no lost scroll/selection).
            DetachOnboarding();
            CurrentPage = live;
            return;
        }

        await OpenLiveAsync(profile);
    }

    private void DisposeLive()
    {
        CloseLibrary();
        DisposeGuide();
        var old = _live;
        _live = null;
        old?.Dispose();
    }

    private async Task OpenLiveAsync(Profile profile, string? categoryKey = null, string? channelKey = null)
    {
        var generation = ++_openGeneration;
        ActiveProfileName = profile.Name;
        try
        {
            await _indexerStop; // the previous profile's indexer has stopped touching its database
            var repo = await _sync.OpenRepositoryAsync(profile);
            if (generation != _openGeneration)
            {
                return; // a newer open owns the page: this one must not leak a subscribed view model
            }

            var epg = new EpgRepository(repo.Database) { Offset = profile.EpgOffset };
            OpenLibrary(profile, repo.Database);
            OpenSearchIndex(repo.Database);
            var live = new LiveViewModel(repo, profile, () => _store.GetSecrets(profile), Player, _timings, _time, epg);
            live.RequestGuideUpdate = () => _store.Active is { } p && p.Id == profile.Id ? UpdateGuideAfterAddressChangeAsync(p) : Task.CompletedTask; // a pick that finishes after a switch must not update the other source
            _epg = epg;
            var old = _live;
            _live = live;
            live.IsSyncing = IsSyncing && _syncProfileId == profile.Id;
            old?.Dispose();
            DetachOnboarding();
            CurrentPage = live;
            await live.InitializeAsync(categoryKey, channelKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (generation == _openGeneration)
            {
                ErrorLog.Write("Opening the channel list", ex);
                ShowBanner(ex is SchemaTooNewException ? SyncService.SchemaTooNewText
                    : "Couldn't open this source's channel list. Try Refresh, or switch sources.", error: true);
            }
        }
    }

    private async Task SyncIfStaleAsync(Profile profile)
    {
        try
        {
            if (await _sync.IsStaleAsync(profile))
            {
                Forget(RunSyncAsync(profile));
            }
            else
            {
                Forget(RunFollowUpsAsync(profile));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the staleness check is best effort: Refresh still works
            ErrorLog.Write("Staleness check", ex);
        }
    }

    /// <summary>One sync at a time, always for the active profile. Starting another profile's sync supersedes the running one.</summary>
    private async Task RunSyncAsync(Profile profile, bool manual = false)
    {
        if (IsSyncing && _syncProfileId == profile.Id)
        {
            return;
        }

        _syncCts?.Cancel(); // another profile's sync: its result no longer matters
        _libraryCts?.Cancel(); // the library phase and a channel sync never hit the provider together; the follow-ups rerun it afterwards
        var generation = ++_syncGeneration;
        var cts = _syncCts = new CancellationTokenSource();
        _syncProfileId = profile.Id;
        IsSyncing = true;
        SyncText = "Updating channels…";
        var progress = new Progress<SyncProgress>(p =>
        {
            if (generation == _syncGeneration)
            {
                SyncText = SyncProgressText.Banner(p, CultureInfo.CurrentCulture);
            }
        });
        await CompleteSyncAsync(profile, _sync.SyncAsync(profile, progress, cts.Token), generation, cts, manual);
    }

    /// <summary>
    /// The wizard finished early (a partial catalog is browsable) and left its sync running: show its progress in the
    /// banner, let Cancel stop it, and deal with its result like any other sync.
    /// </summary>
    private void AdoptSync(Profile profile, SyncHandoff handoff)
    {
        var generation = ++_syncGeneration;
        _syncCts = handoff.Cts;
        _syncProfileId = profile.Id;
        IsSyncing = true;
        SyncText = "Still loading";
        handoff.Relay.Target = p =>
        {
            if (generation == _syncGeneration)
            {
                SyncText = SyncProgressText.Banner(p, CultureInfo.CurrentCulture);
            }
        };
        Forget(CompleteSyncAsync(profile, handoff.Task, generation, handoff.Cts));
    }

    private async Task CompleteSyncAsync(Profile profile, Task<SyncResult> syncTask, int generation, CancellationTokenSource cts, bool manual = false)
    {
        SyncResult result;
        try
        {
            result = await syncTask;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            result = FailedSync(SyncErrorKind.Cancelled, SyncResult.Describe(SyncErrorKind.Cancelled));
        }
        catch (Exception ex)
        {
            // SyncService reports its failures as results; this is the last line of defence (disposed service, bug).
            ErrorLog.Write("Sync", ex);
            result = FailedSync(null, SyncResult.Describe((SyncErrorKind)(-1)));
        }

        if (generation != _syncGeneration)
        {
            return; // superseded or the user switched profiles: the newer owner resets the state, and the banner isn't ours
        }

        IsSyncing = false; // always, even when the result is dropped below: the Refresh command must not stay disabled
        SyncText = null;
        _syncProfileId = null;
        if (_store.Active?.Id != profile.Id)
        {
            return;
        }

        if (result.Error != SyncErrorKind.Cancelled)
        {
            Forget(RunFollowUpsAsync(profile, manual)); // the guide is matched against the catalog that just landed
        }

        if (result.Success)
        {
            var (text, isError) = SyncResultText.Banner(result, CultureInfo.CurrentCulture);
            ShowBanner(text, error: isError);
        }
        else if (result.Error != SyncErrorKind.Cancelled)
        {
            ShowBanner("Couldn't update channels: " + (result.Message ?? SyncResult.Describe(result.Error!.Value)), error: true);
        }
    }

    private SyncResult FailedSync(SyncErrorKind? kind, string message) =>
        new(false, 0, 0, 0, 0, TimeSpan.Zero, _time.GetUtcNow(), kind, message);

    /// <summary>The profile changed: the running sync (if any) stops, and its progress and banner are dropped.</summary>
    private void CancelRunningSync()
    {
        _syncGeneration++;
        _syncCts?.Cancel();
        _syncProfileId = null;
        IsSyncing = false;
        SyncText = null;
        _bannerCts?.Cancel();
        BannerText = null;
    }

    private async Task OnCatalogSwappedAsync(string profileId)
    {
        ScheduleSearchIndex(profileId);
        if (_live is { } live && live.Profile.Id == profileId)
        {
            await live.ReloadAsync();
        }

        if (_guide is { } guide && _live?.Profile.Id == profileId)
        {
            await guide.ReloadAsync();
        }
    }

    private async Task OnLibraryKindSwappedAsync(string profileId, string kind)
    {
        ScheduleSearchIndex(profileId); // the kind's index rebuilds as soon as it swaps
        if (_store.Active?.Id != profileId)
        {
            return;
        }

        // Only a page that is on screen refreshes; a hidden one refreshes on its next visit (review M3).
        switch (CurrentPage)
        {
            case MoviesViewModel movies when kind == ItemKind.Movie:
                await movies.RefreshAsync();
                break;
            case SeriesViewModel series when kind == ItemKind.Series:
                await series.RefreshAsync();
                break;
            case FavoritesViewModel favorites:
                await favorites.RefreshAsync();
                break;
        }
    }

    private static async void Forget(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Shell background task", ex);
        }
    }

    private async void ShowBanner(string text, bool error)
    {
        _bannerCts?.Cancel();
        var cts = _bannerCts = new CancellationTokenSource();
        BannerText = text;
        BannerIsError = error;
        if (error)
        {
            return; // errors stay until dismissed or retried
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), _time, cts.Token);
            BannerText = null;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RefreshProfiles()
    {
        var active = _store.Active?.Id;
        Profiles.Clear();
        foreach (var p in _store.Profiles)
        {
            var kind = p.Kind switch
            {
                SourceKind.Xtream => "Xtream Codes",
                SourceKind.M3uUrl => "M3U playlist (URL)",
                _ => "M3U playlist (file)",
            };
            Profiles.Add(new ProfileItem(p.Id, p.Name, kind, p.Id == active));
        }
    }
}
