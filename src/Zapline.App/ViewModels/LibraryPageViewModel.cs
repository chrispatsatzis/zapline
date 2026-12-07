using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Library;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

public sealed record SortOption(LibrarySort Sort, string Label);

/// <summary>
/// Layout A browsing shared by Movies and Series (spec §6.5/§6.6): pinned + provider categories, a paged list with sort
/// and a debounced filter, a selection that survives swaps, and a debounced detail load. UI thread; every query is a
/// repository read (off the UI thread).
/// </summary>
public abstract partial class LibraryPageViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan FilterDebounce = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan DetailDebounce = TimeSpan.FromMilliseconds(300);

    private readonly TimeProvider _time;
    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _detailCts;
    private string? _rememberedCategory;
    private bool _suppress;

    protected LibraryPageViewModel(string kind, LibraryRepository repo, TimeProvider time)
    {
        Kind = kind;
        Repo = repo;
        _time = time;
        SelectedSort = Sorts[0];
    }

    public string Kind { get; }

    protected LibraryRepository Repo { get; }

    protected TimeProvider Time => _time;

    protected bool Disposed { get; private set; }

    public ObservableCollection<LibraryCategoryItem> Categories { get; } = [];

    public IReadOnlyList<SortOption> Sorts { get; } =
    [
        new(LibrarySort.Default, "Provider order"),
        new(LibrarySort.Name, "A–Z"),
        new(LibrarySort.Year, "Year"),
        new(LibrarySort.Added, "Recently added"),
    ];

    [ObservableProperty]
    public partial LibraryCategoryItem? SelectedCategory { get; set; }

    [ObservableProperty]
    public partial SortOption SelectedSort { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    [ObservableProperty]
    public partial PagedLibraryList? Items { get; private set; }

    [ObservableProperty]
    public partial LibraryItem? SelectedItem { get; set; }

    [ObservableProperty]
    public partial bool IsListLoading { get; private set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial string? EmptyTitle { get; private set; }

    public bool IsEmpty => EmptyTitle is not null;

    /// <summary>Raised after a reload re-selected a row, so the view can put the keyboard focus back on it (review I3).</summary>
    public event Action<int>? SelectionRestored;

    protected abstract string AllName { get; }

    protected abstract string Noun { get; } // "movies" / "series"

    /// <summary>Opens (or re-opens) the page: categories, then the remembered or default category.</summary>
    public async Task InitializeAsync()
    {
        await RefreshAsync();
    }

    /// <summary>Re-reads categories and the current list, keeping the selection (after the player view closes or a swap).</summary>
    public async Task RefreshAsync()
    {
        var provider = await Repo.GetCategoriesAsync(Kind, CancellationToken.None);
        var continueCount = await Repo.CountAsync(LibraryQuery.Continue(Kind), CancellationToken.None);
        var favoriteCount = await Repo.CountAsync(LibraryQuery.Favorites(Kind), CancellationToken.None);
        var allCount = await Repo.CountAsync(LibraryQuery.All(Kind), CancellationToken.None);
        if (Disposed)
        {
            return;
        }

        // Read now, not before the reads: a click made while they ran wins (review I4).
        var keepCategory = SelectedCategory?.Key ?? _rememberedCategory;
        var keepItem = SelectedItem?.Key;
        var items = new List<LibraryCategoryItem>();
        if (continueCount > 0)
        {
            items.Add(new LibraryCategoryItem(LibraryCategoryItem.ContinueKey, "Continue watching", "", LibraryQuery.Continue(Kind)) { Count = continueCount });
        }

        items.Add(new LibraryCategoryItem(LibraryCategoryItem.FavoritesKey, "Favorites", "", LibraryQuery.Favorites(Kind)) { Count = favoriteCount });
        items.Add(new LibraryCategoryItem(LibraryCategoryItem.AllKey, AllName, "", LibraryQuery.All(Kind)) { Count = allCount });
        items.AddRange(provider.Select(c => new LibraryCategoryItem(c.Key, c.Name, null, LibraryQuery.ForCategory(Kind, c.Key)) { Count = c.ChannelCount }));

        _suppress = true;
        try
        {
            Categories.Clear();
            foreach (var item in items)
            {
                Categories.Add(item);
            }

            SelectedCategory = items.FirstOrDefault(c => c.Key == keepCategory)
                ?? (continueCount > 0 ? items[0] : items.First(c => c.Key == LibraryCategoryItem.AllKey));
        }
        finally
        {
            _suppress = false;
        }

        await ReloadListAsync(keepItem, debounce: false);
    }

    partial void OnSelectedCategoryChanged(LibraryCategoryItem? value)
    {
        if (Disposed)
        {
            return;
        }

        if (value is not null)
        {
            _rememberedCategory = value.Key;
        }

        if (!_suppress)
        {
            Forget(ReloadListAsync(null, debounce: false));
        }
    }

    partial void OnSelectedSortChanged(SortOption value)
    {
        if (!_suppress && !Disposed)
        {
            Forget(ReloadListAsync(SelectedItem?.Key, debounce: false));
        }
    }

    partial void OnFilterTextChanged(string value)
    {
        if (!_suppress && !Disposed)
        {
            Forget(ReloadListAsync(null, debounce: true));
        }
    }

    partial void OnSelectedItemChanged(LibraryItem? value)
    {
        if (Disposed)
        {
            return;
        }

        _detailCts?.Cancel();
        var cts = _detailCts = new CancellationTokenSource();
        Forget(LoadDetailCoreAsync(value, cts.Token));
    }

    [RelayCommand]
    private async Task HideCategoryAsync(LibraryCategoryItem? category)
    {
        if (category is not { CanHide: true })
        {
            return;
        }

        await Repo.SetCategoryHiddenAsync(Kind, category.Key, true, CancellationToken.None);
        if (SelectedCategory == category)
        {
            _rememberedCategory = LibraryCategoryItem.AllKey;
            SelectedCategory = null;
        }

        await RefreshAsync();
    }

    /// <summary>Puts a row's new favorite/watched/progress state on the loaded row, if it is loaded.</summary>
    protected LibraryItem? LoadedRow(string key) => Items?.FindLoaded(key);

    /// <summary>Selects an item by key, loading its page (used by Search and Favorites navigation).</summary>
    public async Task SelectAsync(string? categoryKey, string itemKey)
    {
        _suppress = true;
        try
        {
            FilterText = "";
            SelectedCategory = Categories.FirstOrDefault(c => c.Key == (categoryKey ?? LibraryCategoryItem.AllKey))
                ?? Categories.First(c => c.Key == LibraryCategoryItem.AllKey);
        }
        finally
        {
            _suppress = false;
        }

        await ReloadListAsync(itemKey, debounce: false);
    }

    /// <summary>Search's "Show all": the All category with the filter set to <paramref name="text"/> (no debounce).</summary>
    public async Task ShowAllWithFilterAsync(string text)
    {
        _suppress = true;
        try
        {
            SelectedCategory = Categories.FirstOrDefault(c => c.Key == LibraryCategoryItem.AllKey);
            FilterText = text;
        }
        finally
        {
            _suppress = false;
        }

        await ReloadListAsync(null, debounce: false);
    }

    protected abstract Task LoadDetailAsync(LibraryItem? item, CancellationToken ct);

    private async Task LoadDetailCoreAsync(LibraryItem? item, CancellationToken ct)
    {
        try
        {
            if (item is { IsLoaded: false } && Items is { } list)
            {
                await list.EnsurePageAsync(item.Index); // a row selected before its page arrived: wait for it
                if (ct.IsCancellationRequested)
                {
                    return; // a newer selection owns the pane (review M1)
                }
            }

            await LoadDetailAsync(item, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Waits the detail debounce on the injected clock (spec §4.5: requests only after the selection settles).</summary>
    protected Task SettleAsync(CancellationToken ct) => Task.Delay(DetailDebounce, _time, ct);

    private async Task ReloadListAsync(string? selectKey, bool debounce)
    {
        _listCts?.Cancel();
        var cts = _listCts = new CancellationTokenSource();
        var ct = cts.Token;
        try
        {
            if (debounce)
            {
                await Task.Delay(FilterDebounce, _time, ct);
            }

            if (SelectedCategory is not { } category)
            {
                return;
            }

            IsListLoading = true;
            var query = category.Query with { Sort = category.Query.List is LibraryListKind.All or LibraryListKind.Category ? SelectedSort.Sort : category.Query.Sort };
            query = query.WithFilter(FilterText);
            var count = await Repo.CountAsync(query, ct);
            var index = selectKey is null ? -1 : await Repo.IndexOfAsync(query, selectKey, ct);
            if (ct.IsCancellationRequested || Disposed)
            {
                return;
            }

            Items?.Cancel();
            var list = new PagedLibraryList(query, count, (offset, limit, token) => Repo.GetPageAsync(query, offset, limit, token));
            Items = list;
            EmptyTitle = count > 0 ? null : EmptyText(category, FilterText.Trim());
            if (index >= 0)
            {
                await list.EnsurePageAsync(index);
                if (ct.IsCancellationRequested || !ReferenceEquals(Items, list))
                {
                    return; // a newer reload replaced this list (review M2)
                }

                SelectedItem = list[index];
                SelectionRestored?.Invoke(index);
            }
            else
            {
                SelectedItem = null;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsListLoading = false;
            }
        }
    }

    private string EmptyText(LibraryCategoryItem category, string filter) => filter.Length > 0
        ? $"No {Noun} match \"{filter}\""
        : category.Key switch
        {
            LibraryCategoryItem.ContinueKey => "Nothing to continue yet",
            LibraryCategoryItem.FavoritesKey => $"No favorite {Noun} yet",
            _ => $"No {Noun} here",
        };

    public virtual void Dispose()
    {
        Disposed = true;
        _listCts?.Cancel();
        _detailCts?.Cancel();
        Items?.Cancel();
    }

    protected static async void Forget(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("Library page", ex);
        }
    }
}
