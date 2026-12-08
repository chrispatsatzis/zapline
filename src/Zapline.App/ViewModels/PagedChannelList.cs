using System.Collections;
using System.Collections.Specialized;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.App.ViewModels;

/// <summary>
/// Spec §3.2 "the UI never holds a whole playlist": a fixed-size virtual list for ListBox + VirtualizingStackPanel.
/// The indexer hands out one stable <see cref="ChannelItem"/> per index (a skeleton until loaded) and requests that
/// index's page (200 rows) once. Rows are filled in place, so no collection-change events are needed and the
/// ListBox selection is never disturbed. Enumeration does not trigger loads. UI thread only.
/// Stored logo URLs may hold credential placeholders; <c>resolveLogo</c> turns them into fetchable URLs.
/// </summary>
public sealed class PagedChannelList : IList, IReadOnlyList<ChannelItem>, INotifyCollectionChanged
{
    public const int DefaultPageSize = 200;
    private ChannelItem?[] _items;
    private readonly Func<int, int, CancellationToken, Task<IReadOnlyList<ChannelSummary>>> _fetch;
    private readonly int _pageSize;
    private readonly Func<string?, string?>? _resolveLogo;
    private readonly Dictionary<int, Task> _pages = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, ProgrammeInfo>>>? _fetchNow;
    private readonly Func<DateTimeOffset> _now;
    private string? _playingKey;
    private int _generation; // bumped by an in-place refresh: page loads started before it are dropped

    public PagedChannelList(ChannelQuery query, int count,
        Func<int, int, CancellationToken, Task<IReadOnlyList<ChannelSummary>>> fetch, int pageSize = DefaultPageSize,
        Func<string?, string?>? resolveLogo = null,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, ProgrammeInfo>>>? fetchNow = null,
        Func<DateTimeOffset>? now = null)
    {
        Query = query;
        _items = new ChannelItem?[count];
        _fetch = fetch;
        _pageSize = pageSize;
        _resolveLogo = resolveLogo;
        _fetchNow = fetchNow;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public ChannelQuery Query { get; }

    /// <summary>Raised only by <see cref="ApplyRefresh"/>: rows added or removed at the end after an in-place refresh.</summary>
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public int Count => _items.Length;

    /// <summary>Pages requested so far (diagnostics and tests).</summary>
    public int PagesRequested => _pages.Count;

    bool IList.IsFixedSize => true;

    bool IList.IsReadOnly => true;

    bool ICollection.IsSynchronized => false;

    object ICollection.SyncRoot => this;

    public ChannelItem this[int index]
    {
        get
        {
            var item = GetOrCreate(index);
            if (!item.IsLoaded)
            {
                _ = EnsurePageAsync(index);
            }

            return item;
        }
    }

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    /// <summary>Loads the page containing <paramref name="index"/> (once); completes when its rows are filled.</summary>
    public Task EnsurePageAsync(int index)
    {
        var page = index / _pageSize;
        if (!_pages.TryGetValue(page, out var task))
        {
            task = LoadPageAsync(page);
            _pages[page] = task;
        }

        return task;
    }

    public ChannelItem? FindLoaded(string key)
    {
        foreach (var item in _items)
        {
            if (item is { IsLoaded: true } && item.Key == key)
            {
                return item;
            }
        }

        return null;
    }

    public void SetPlaying(string? key)
    {
        _playingKey = key;
        foreach (var item in _items)
        {
            if (item is { IsLoaded: true })
            {
                item.IsPlaying = item.Key == key;
            }
        }
    }

    /// <summary>The list was replaced: in-flight pages must not fill rows any more.</summary>
    public void Cancel() => _cts.Cancel();

    /// <summary>Raised (UI thread) after a page's rows were filled: the Guide fetches their programmes.</summary>
    public event Action<IReadOnlyList<ChannelItem>>? PageLoaded;

    public bool IsCancelled => _cts.IsCancellationRequested;

    public IEnumerator<ChannelItem> GetEnumerator()
    {
        for (var i = 0; i < _items.Length; i++)
        {
            yield return GetOrCreate(i);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    int IList.IndexOf(object? value) => value is ChannelItem c && c.Index < _items.Length && ReferenceEquals(_items[c.Index], c) ? c.Index : -1;

    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;

    void ICollection.CopyTo(Array array, int index)
    {
        for (var i = 0; i < _items.Length; i++)
        {
            array.SetValue(GetOrCreate(i), index + i);
        }
    }

    int IList.Add(object? value) => throw new NotSupportedException();

    void IList.Clear() => throw new NotSupportedException();

    void IList.Insert(int index, object? value) => throw new NotSupportedException();

    void IList.Remove(object? value) => throw new NotSupportedException();

    void IList.RemoveAt(int index) => throw new NotSupportedException();

    private ChannelItem GetOrCreate(int index) => _items[index] ??= new ChannelItem(index);

    private async Task LoadPageAsync(int page)
    {
        var generation = _generation;
        var offset = page * _pageSize;
        var limit = Math.Min(_pageSize, _items.Length - offset);
        IReadOnlyList<ChannelSummary> rows;
        try
        {
            rows = await _fetch(offset, limit, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            if (generation == _generation)
            {
                _pages.Remove(page); // transient (e.g. busy during a swap): the next access retries
            }

            return;
        }

        if (_cts.IsCancellationRequested || generation != _generation)
        {
            return; // superseded: an in-place refresh re-reads this page
        }

        for (var i = 0; i < rows.Count && offset + i < _items.Length; i++)
        {
            GetOrCreate(offset + i).Fill(rows[i], _playingKey, _resolveLogo is null ? rows[i].Logo : _resolveLogo(rows[i].Logo));
        }

        if (_fetchNow is not null)
        {
            // After the rows, never before them: the first page must not wait for the guide.
            _ = FillNowAsync(Enumerable.Range(offset, Math.Min(rows.Count, _items.Length - offset)).Select(GetOrCreate).ToArray());
        }

        PageLoaded?.Invoke(Enumerable.Range(offset, Math.Min(rows.Count, _items.Length - offset)).Select(GetOrCreate).ToArray());
    }

    /// <summary>The new data for the pages that were loaded, read off the UI thread and waiting for <see cref="ApplyRefresh"/>.</summary>
    public sealed record PendingRefresh(int Count, IReadOnlyList<(int Offset, IReadOnlyList<ChannelSummary> Rows)> Pages);

    /// <summary>
    /// First half of an in-place refresh (the catalog changed under a list that must stay on screen): re-reads, in
    /// <paramref name="newCount"/> terms, every page that was loaded or requested. Touches nothing; null when the list was cancelled.
    /// </summary>
    public async Task<PendingRefresh?> PrepareRefreshAsync(int newCount, CancellationToken ct)
    {
        if (_cts.IsCancellationRequested)
        {
            return null;
        }

        var fetched = new List<(int, IReadOnlyList<ChannelSummary>)>();
        foreach (var page in _pages.Keys.Where(p => p * _pageSize < newCount).Order().ToArray())
        {
            var offset = page * _pageSize;
            fetched.Add((offset, await _fetch(offset, Math.Min(_pageSize, newCount - offset), ct)));
        }

        return _cts.IsCancellationRequested ? null : new PendingRefresh(newCount, fetched);
    }

    /// <summary>
    /// Second half, synchronous on the UI thread: every row keeps its item (so realized rows only update their text, and
    /// nothing is re-realized), the loaded pages are refilled from <paramref name="refresh"/>, and rows past the old or
    /// new end are added or removed with one collection change.
    /// </summary>
    public void ApplyRefresh(PendingRefresh refresh)
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        _generation++;
        var loaded = refresh.Pages.Select(p => p.Offset / _pageSize).ToHashSet();
        var inFlight = _pages.Keys.Where(p => !loaded.Contains(p) && p * _pageSize < refresh.Count).ToArray();
        _pages.Clear();
        var old = _items.Length;
        NotifyCollectionChangedEventArgs? change = null;
        if (refresh.Count < old)
        {
            var removed = Enumerable.Range(refresh.Count, old - refresh.Count).Select(GetOrCreate).ToList();
            Array.Resize(ref _items, refresh.Count);
            change = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, refresh.Count);
        }
        else if (refresh.Count > old)
        {
            Array.Resize(ref _items, refresh.Count);
            change = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add,
                Enumerable.Range(old, refresh.Count - old).Select(GetOrCreate).ToList(), old);
        }

        foreach (var (offset, rows) in refresh.Pages)
        {
            for (var i = 0; i < rows.Count && offset + i < _items.Length; i++)
            {
                GetOrCreate(offset + i).Fill(rows[i], _playingKey, _resolveLogo is null ? rows[i].Logo : _resolveLogo(rows[i].Logo));
            }

            _pages[offset / _pageSize] = Task.CompletedTask;
            if (_fetchNow is not null)
            {
                _ = FillNowAsync(Enumerable.Range(offset, Math.Min(rows.Count, _items.Length - offset)).Select(GetOrCreate).ToArray());
            }
        }

        if (change is not null)
        {
            CollectionChanged?.Invoke(this, change);
        }

        foreach (var page in inFlight)
        {
            _ = EnsurePageAsync(page * _pageSize); // requested while the refresh was read: load it again, from the new data
        }
    }

    /// <summary>The rows filled so far (never creates skeletons, unlike enumerating the list).</summary>
    public IEnumerable<ChannelItem> LoadedItems => _items.Where(i => i is { IsLoaded: true }).Select(i => i!);

    /// <summary>
    /// The minute tick: advances progress in place, and re-reads (one batched query per page of rows) only the rows
    /// whose programme ended or that had none. UI thread.
    /// </summary>
    public async Task RefreshNowAsync()
    {
        if (_fetchNow is null || _cts.IsCancellationRequested)
        {
            return;
        }

        var t = _now();
        var stale = new List<ChannelItem>();
        foreach (var item in _items)
        {
            if (item is not { IsLoaded: true })
            {
                continue;
            }

            if (item is { NowStart: { } start, NowEnd: { } end } && start <= t && t < end)
            {
                item.NowProgress = (t - start).TotalSeconds / (end - start).TotalSeconds;
            }
            else
            {
                stale.Add(item);
            }
        }

        foreach (var chunk in stale.Chunk(_pageSize))
        {
            await FillNowAsync(chunk);
        }
    }

    private async Task FillNowAsync(IReadOnlyList<ChannelItem> items)
    {
        if (_fetchNow is null || items.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, ProgrammeInfo> found;
        try
        {
            found = await _fetchNow(items.Select(i => i.Key).ToArray(), _cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            return; // superseded, or the guide is being swapped: the next tick retries
        }

        if (_cts.IsCancellationRequested)
        {
            return;
        }

        var t = _now();
        foreach (var item in items)
        {
            item.SetNow(found.GetValueOrDefault(item.Key), t);
        }
    }
}
