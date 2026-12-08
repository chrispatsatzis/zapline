using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Sources;

namespace Zapline.App.ViewModels;

public sealed partial class ShellViewModel
{
    private IDetailFetcher? _details;
    private DetailService? _ownDetails;
    private MoviesViewModel? _movies;
    private SeriesViewModel? _series;
    private string? _stoppedLiveKey;
    private FavoritesViewModel? _favorites;
    private string? _favoritesTab; // the Favorites page's last tab (an instance field: never shared between shells)

    /// <summary>The active profile's library (Movies, Series, Favorites, Search); null until a profile is open.</summary>
    [ObservableProperty]
    public partial LibraryRepository? Library { get; private set; }

    [ObservableProperty]
    public partial VodSession? Vod { get; private set; }

    internal IDetailFetcher? Details => _details;

    /// <summary>Tests set this before the page opens; <see cref="OpenLibrary"/> uses it in place of the real service.</summary>
    internal Func<IDetailFetcher?>? DetailsOverride { get; set; }

    /// <summary>D13: library and settings pages stop live playback and remember the channel.</summary>
    private void LeaveLiveForLibrary()
    {
        DisposeGuide();
        if (_live is not { } live)
        {
            return;
        }

        live.CancelPendingPlay(); // D13: nothing pending may start behind the page
        if (Player.HasStream && !Player.IsVodActive && live.PlayingKey is { } key)
        {
            _stoppedLiveKey = key;
            Player.Stop();
        }
    }

    [RelayCommand]
    private async Task ShowFavoritesAsync()
    {
        if (Library is not { } repo || _live is not { } live)
        {
            return;
        }

        LeaveLiveForLibrary();
        var page = _favorites ??= new FavoritesViewModel(live.Repository, repo, OpenFavoriteChannelAsync, OpenFavoriteLibraryItemAsync,
            live.FillLogo, () => _favoritesTab, kind => _favoritesTab = kind);
        CurrentPage = page;
        await page.InitializeAsync();
    }

    private async Task OpenFavoriteChannelAsync(string channelKey)
    {
        if (_live is not { } live)
        {
            return;
        }

        var stopped = _stoppedLiveKey;
        _stoppedLiveKey = null;
        CurrentPage = live;
        if (!await live.PlayFromGuideAsync(CategoryItem.FavoritesKey, channelKey, fullscreen: false))
        {
            await ChannelGoneAsync(live, stopped);
        }
    }

    /// <summary>A search hit or favorite whose channel a sync removed: say so, and let Live resume what it was playing.</summary>
    private async Task ChannelGoneAsync(LiveViewModel live, string? stopped)
    {
        Player.ShowMessage(ChannelGoneText);
        if (stopped is not null && !Player.IsVodActive)
        {
            _stoppedLiveKey = stopped;
            await ResumeLiveAsync(live, stopped);
        }
    }

    internal const string ChannelGoneText = "This channel is no longer in the playlist";

    private async Task OpenFavoriteLibraryItemAsync(string kind, string key)
    {
        if (kind == ItemKind.Movie)
        {
            await ShowMoviesAsync();
            await (_movies?.SelectAsync(LibraryCategoryItem.FavoritesKey, key) ?? Task.CompletedTask);
        }
        else
        {
            await ShowSeriesAsync();
            await (_series?.SelectAsync(LibraryCategoryItem.FavoritesKey, key) ?? Task.CompletedTask);
        }
    }

    [RelayCommand]
    private async Task ShowMoviesAsync()
    {
        if (Library is not { } repo || _store.Active is not { } profile)
        {
            return;
        }

        LeaveLiveForLibrary();
        var page = _movies ??= new MoviesViewModel(repo, _details, profile, () => _store.GetSecrets(profile), PlayVodAsync, Player.ShowMessage, _time);
        CurrentPage = page;
        await page.InitializeAsync();
    }

    [RelayCommand]
    private async Task ShowSeriesAsync()
    {
        if (Library is not { } repo)
        {
            return;
        }

        LeaveLiveForLibrary();
        var page = _series ??= new SeriesViewModel(repo, _details, PlayEpisodeAsync, _time);
        CurrentPage = page;
        await page.InitializeAsync();
    }

    public async Task PlayVodAsync(VodItem item)
    {
        if (Library is not { } repo)
        {
            return;
        }

        // Re-entrant (a double click or Enter): the slot is emptied before each await and re-checked after, so no session is orphaned.
        while (Vod is { } old)
        {
            Vod = null;
            old.Closed -= OnVodClosed;
            await old.CloseAsync();
        }

        var session = new VodSession(item, Player, repo, _time, ResolveNextEpisodeAsync);
        session.Closed += OnVodClosed;
        Vod = session;
        session.Start();
    }

    /// <summary>Plays an episode by key, resolving its stream and title from the cached episode list (Task 9 calls this).</summary>
    public async Task PlayEpisodeAsync(string seriesKey, string episodeKey, double? startSeconds)
    {
        if (Library is not { } repo || _store.Active is not { } profile)
        {
            return;
        }

        var details = await repo.GetSeriesDetailsAsync(seriesKey, CancellationToken.None);
        if (details?.Episodes.FirstOrDefault(e => e.Key == episodeKey) is not { } episode)
        {
            return;
        }

        var item = await EpisodeItemAsync(profile, seriesKey, episode, startSeconds);
        if (item is not null)
        {
            await PlayVodAsync(item);
        }
    }

    public Task CloseVodAsync() => Vod?.CloseAsync() ?? Task.CompletedTask;

    /// <summary>
    /// App exit: the session's last save, bounded so a stuck disk never holds the window open. Accepted exception to "no
    /// .Wait() on the UI thread" (spec §5 threading rules): capped at <paramref name="limit"/>, runs only at exit, and the save
    /// runs in Task.Run (no context capture), so it can't deadlock.
    /// </summary>
    public void FlushVod(TimeSpan limit)
    {
        if (Vod is { } session)
        {
            try
            {
                session.FlushAsync().Wait(limit);
            }
            catch (AggregateException)
            {
                // logged inside; exit continues
            }
        }
    }

    private void OnVodClosed(VodSession session)
    {
        session.Closed -= OnVodClosed;
        if (ReferenceEquals(Vod, session))
        {
            Vod = null;
        }

        session.Dispose();
        if (CurrentPage is LibraryPageViewModel page)
        {
            Forget(page.RefreshAsync());
        }

        if (CurrentPage is SeriesViewModel series)
        {
            Forget(series.RefreshDetailAsync()); // the episode rows' progress
        }

        if (CurrentPage is FavoritesViewModel favorites)
        {
            Forget(favorites.RefreshAsync());
        }

        VodClosed?.Invoke();
    }

    /// <summary>The player view closed: the page that opened it refreshes its Continue watching/progress (Tasks 8–10).</summary>
    public event Action? VodClosed;

    private async Task<VodItem?> ResolveNextEpisodeAsync(VodItem current, CancellationToken ct)
    {
        if (current.Kind != ItemKind.Episode || current.ParentKey is not { } seriesKey || Library is not { } repo
            || _store.Active is not { } profile)
        {
            return null;
        }

        try
        {
            // Ordered like the page: specials (season 0) after the last season, and no "next" after the last regular episode (review M4).
            var episodes = ((await repo.GetSeriesDetailsAsync(seriesKey, ct))?.Episodes ?? [])
                .OrderBy(e => e.Season == 0 ? int.MaxValue : e.Season).ThenBy(e => e.Episode).ThenBy(e => e.Sort).ToList();
            var index = episodes.ToList().FindIndex(e => e.Key == current.Key);
            return index < 0 || index + 1 >= episodes.Count || (episodes[index].Season != 0 && episodes[index + 1].Season == 0) ? null : await EpisodeItemAsync(profile, seriesKey, episodes[index + 1], null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("Finding the next episode", ex);
            return null;
        }
    }

    /// <summary>
    /// Builds an episode's stream URL. A seam for tests: the App test profile is an M3U file, whose episodes would need
    /// Xtream credentials (review C4). Production always uses <see cref="StreamUrls.ForEpisode"/>.
    /// </summary>
    internal Func<Profile, ProfileSecrets, EpisodeInfo, StreamTarget> EpisodeTarget { get; set; } = StreamUrls.ForEpisode;

    private async Task<VodItem?> EpisodeItemAsync(Profile profile, string seriesKey, EpisodeInfo episode, double? start)
    {
        try
        {
            var secrets = await Task.Run(() => _store.GetSecrets(profile)); // DPAPI off the UI thread (review I6)
            var target = EpisodeTarget(profile, secrets, episode);
            return new VodItem(ItemKind.Episode, episode.Key, seriesKey,
                string.IsNullOrWhiteSpace(episode.Title) ? $"Episode {episode.Episode}" : episode.Title,
                $"S{episode.Season} · E{episode.Episode}", episode.Image, target, start);
        }
        catch (SourceException ex)
        {
            Player.ShowMessage(ex.Message);
            return null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            Player.ShowMessage(SyncResult.Describe(SyncErrorKind.CredentialsNeeded));
            return null;
        }
    }

    private void OpenLibrary(Profile profile, Zapline.Core.Storage.ProfileDatabase db)
    {
        ClosePages(); // pages built on an earlier repository must not survive (review M8)
        Library = new LibraryRepository(db, _time);
        _ownDetails?.Dispose();
        _ownDetails = new DetailService(Library, profile, () => _store.GetSecrets(profile), _http, _time);
        _details = DetailsOverride?.Invoke() ?? _ownDetails;
    }

    private void ClosePages()
    {
        _movies?.Dispose();
        _movies = null;
        _series?.Dispose();
        _series = null;
        _favorites?.Dispose();
        _favorites = null;
        _settings?.Dispose();
        _settings = null;
    }

    private void CloseLibrary()
    {
        CloseSearchIndex();
        if (Vod is { } session)
        {
            session.Closed -= OnVodClosed;
            Forget(session.CloseAsync());
            Vod = null;
        }

        ClosePages();
        _stoppedLiveKey = null;
        _ownDetails?.Dispose();
        _ownDetails = null;
        _details = null;
        Library = null;
    }
}
