using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.Core.Models;
using Zapline.Core.Search;

namespace Zapline.App.ViewModels;

public sealed partial class ShellViewModel
{
    private SearchRepository? _searchRepo;
    private Task _indexerStop = Task.CompletedTask;

    /// <summary>Builds the FTS tables after swaps (Task 3); null until a profile is open.</summary>
    public SearchIndexer? SearchIndexer { get; private set; }

    /// <summary>The open overlay (D8), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchOpen))]
    public partial SearchViewModel? Search { get; private set; }

    public bool IsSearchOpen => Search is not null;

    [RelayCommand]
    private void OpenSearch()
    {
        if (_searchRepo is not { } repo || !ShowNavigation || Player.IsVodView)
        {
            return;
        }

        Player.IsFullscreen = false;
        Search ??= new SearchViewModel(repo, OpenSearchResultAsync, ShowAllResultsAsync, _live is { } live ? live.FillLogo : s => s, _time);
        SearchIndexer?.Schedule(); // cheap when current; catches up after a swap the user never saw
    }

    public void CloseSearch()
    {
        Search?.Dispose();
        Search = null;
    }

    private async Task OpenSearchResultAsync(SearchRow row, bool fullscreen)
    {
        CloseSearch();
        var hit = row.Hit;
        switch (hit.Kind)
        {
            case ItemKind.Live when _live is { } live:
                DisposeGuide();
                var stopped = _stoppedLiveKey;
                _stoppedLiveKey = null;
                CurrentPage = live;
                if (!await live.PlayFromGuideAsync(hit.CategoryKey, hit.Key, fullscreen))
                {
                    await ChannelGoneAsync(live, stopped);
                }

                break;
            case ItemKind.Movie:
                await ShowMoviesAsync();
                await (_movies?.SelectAsync(LibraryCategoryItem.AllKey, hit.Key) ?? Task.CompletedTask);
                break;
            case ItemKind.Series:
                await ShowSeriesAsync();
                await (_series?.SelectAsync(LibraryCategoryItem.AllKey, hit.Key) ?? Task.CompletedTask);
                break;
        }
    }

    private async Task ShowAllResultsAsync(string kind, string text)
    {
        CloseSearch();
        if (kind == ItemKind.Live && _live is { } live)
        {
            ShowLive();
            await live.ShowAllWithFilterAsync(text);
        }
        else if (kind == ItemKind.Movie)
        {
            await ShowMoviesAsync();
            await (_movies?.ShowAllWithFilterAsync(text) ?? Task.CompletedTask);
        }
        else if (kind == ItemKind.Series)
        {
            await ShowSeriesAsync();
            await (_series?.ShowAllWithFilterAsync(text) ?? Task.CompletedTask);
        }
    }

    /// <summary>Callers await <c>_indexerStop</c> (the previous profile's indexer stopping) first: two indexers never overlap.</summary>
    private void OpenSearchIndex(Zapline.Core.Storage.ProfileDatabase db)
    {
        _searchRepo = new SearchRepository(db);
        SearchIndexer = new SearchIndexer(db);
        SearchIndexer.Schedule();
    }

    /// <summary>
    /// Closes the overlay and stops the indexer (it finishes, so it no longer touches the database), then disposes it. Await
    /// the result before the profile's database is deleted (review I4).
    /// </summary>
    public Task StopSearchIndexAsync()
    {
        CloseSearchIndex();
        return _indexerStop;
    }

    private void CloseSearchIndex()
    {
        CloseSearch();
        var old = SearchIndexer;
        SearchIndexer = null;
        _searchRepo = null;
        if (old is not null)
        {
            _indexerStop = StopIndexerAsync(_indexerStop, old);
        }
    }

    private static async Task StopIndexerAsync(Task previous, SearchIndexer indexer)
    {
        await previous;
        await indexer.StopAsync();
        indexer.Dispose();
    }

    private void ScheduleSearchIndex(string profileId)
    {
        if (_store.Active?.Id == profileId)
        {
            SearchIndexer?.Schedule();
        }
    }
}
