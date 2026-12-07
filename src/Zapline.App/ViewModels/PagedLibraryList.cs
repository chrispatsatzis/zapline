using System.Collections;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>
/// The library twin of <see cref="PagedChannelList"/> (spec §3.2 "the UI never holds a whole list"): a fixed-size
/// virtual list for ListBox + VirtualizingStackPanel, one stable row per index, 200-row pages fetched on first touch and
/// filled in place. UI thread only. Poster URLs pass through <c>resolvePoster</c> (M3U placeholders) first.
/// </summary>
public sealed class PagedLibraryList : IList, IReadOnlyList<LibraryItem>
{
    public const int DefaultPageSize = 200;
    private readonly LibraryItem?[] _items;
    private readonly Func<int, int, CancellationToken, Task<IReadOnlyList<LibrarySummary>>> _fetch;
    private readonly Func<string?, string?>? _resolvePoster;
    private readonly int _pageSize;
    private readonly Dictionary<int, Task> _pages = [];
    private readonly CancellationTokenSource _cts = new();

    public PagedLibraryList(LibraryQuery query, int count, Func<int, int, CancellationToken, Task<IReadOnlyList<LibrarySummary>>> fetch,
        int pageSize = DefaultPageSize, Func<string?, string?>? resolvePoster = null)
    {
        Query = query;
        _items = new LibraryItem?[count];
        _fetch = fetch;
        _pageSize = pageSize;
        _resolvePoster = resolvePoster;
    }

    public LibraryQuery Query { get; }

    public int Count => _items.Length;

    public int PagesRequested => _pages.Count;

    public bool IsCancelled => _cts.IsCancellationRequested;

    bool IList.IsFixedSize => true;

    bool IList.IsReadOnly => true;

    bool ICollection.IsSynchronized => false;

    object ICollection.SyncRoot => this;

    public LibraryItem this[int index]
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

    public IEnumerable<LibraryItem> LoadedItems => _items.Where(i => i is { IsLoaded: true }).Select(i => i!);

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

    public LibraryItem? FindLoaded(string key) => LoadedItems.FirstOrDefault(i => i.Key == key);

    public void Cancel() => _cts.Cancel();

    public IEnumerator<LibraryItem> GetEnumerator()
    {
        for (var i = 0; i < _items.Length; i++)
        {
            yield return GetOrCreate(i);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    int IList.IndexOf(object? value) =>
        value is LibraryItem item && item.Index < _items.Length && ReferenceEquals(_items[item.Index], item) ? item.Index : -1;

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

    private LibraryItem GetOrCreate(int index) => _items[index] ??= new LibraryItem(index);

    private async Task LoadPageAsync(int page)
    {
        var offset = page * _pageSize;
        var limit = Math.Min(_pageSize, _items.Length - offset);
        IReadOnlyList<LibrarySummary> rows;
        try
        {
            rows = await _fetch(offset, limit, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            _pages.Remove(page); // transient (busy during a swap) or the profile is closing: the next access retries
            return;
        }

        if (_cts.IsCancellationRequested)
        {
            return;
        }

        for (var i = 0; i < rows.Count && offset + i < _items.Length; i++)
        {
            GetOrCreate(offset + i).Fill(rows[i], _resolvePoster is null ? rows[i].Poster : _resolvePoster(rows[i].Poster));
        }
    }
}
