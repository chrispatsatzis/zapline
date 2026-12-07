using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.App.ViewModels;

public sealed partial class FavoritesTab(string kind, string name, string emptyText) : ObservableObject
{
    public string Kind { get; } = kind;

    public string Name { get; } = name;

    public string EmptyText { get; } = emptyText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Header), nameof(IsEmpty))]
    public partial int Count { get; set; }

    public string Header => $"{Name} ({Count.ToString(CultureInfo.CurrentCulture)})";

    public bool IsEmpty => Count == 0;
}

/// <summary>Spec §6.7: favorites per kind, oldest first, each opening on its own page.</summary>
/// <param name="getTab">The tab the user last chose (kept by the shell, so it survives a profile switch but not the session).</param>
/// <param name="setTab">Records the chosen tab with the shell.</param>
public sealed partial class FavoritesViewModel(CatalogRepository channels, LibraryRepository library, Func<string, Task> openChannel,
    Func<string, string, Task> openItem, Func<string?, string?> fillLogo, Func<string?> getTab, Action<string> setTab)
    : ObservableObject, IDisposable
{
    private bool _disposed;

    public IReadOnlyList<FavoritesTab> Tabs { get; } =
    [
        new(ItemKind.Live, "Live", "Press S or click ☆ on a channel to add it here."),
        new(ItemKind.Movie, "Movies", "Click ☆ on a movie to add it here."),
        new(ItemKind.Series, "Series", "Click ☆ on a series to add it here."),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLiveTab), nameof(IsMoviesTab), nameof(IsSeriesTab))]
    public partial FavoritesTab? SelectedTab { get; set; }

    public bool IsLiveTab => SelectedTab?.Kind == ItemKind.Live;

    public bool IsMoviesTab => SelectedTab?.Kind == ItemKind.Movie;

    public bool IsSeriesTab => SelectedTab?.Kind == ItemKind.Series;

    [ObservableProperty]
    public partial bool IsLoading { get; private set; } = true;

    [ObservableProperty]
    public partial PagedChannelList? Channels { get; private set; }

    [ObservableProperty]
    public partial PagedLibraryList? Movies { get; private set; }

    [ObservableProperty]
    public partial PagedLibraryList? Series { get; private set; }

    public async Task InitializeAsync()
    {
        SelectedTab ??= Tabs.FirstOrDefault(t => t.Kind == getTab()) ?? Tabs[0];
        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        IsLoading = true;
        var favorites = new ChannelQuery(ChannelListKind.Favorites);
        Tabs[0].Count = await channels.CountAsync(favorites, CancellationToken.None);
        Tabs[1].Count = await library.CountAsync(LibraryQuery.Favorites(ItemKind.Movie), CancellationToken.None);
        Tabs[2].Count = await library.CountAsync(LibraryQuery.Favorites(ItemKind.Series), CancellationToken.None);
        if (_disposed)
        {
            return;
        }

        Channels?.Cancel();
        Movies?.Cancel();
        Series?.Cancel();
        Channels = new PagedChannelList(favorites, Tabs[0].Count, (o, l, ct) => channels.GetPageAsync(favorites, o, l, ct), resolveLogo: fillLogo);
        Movies = Library(ItemKind.Movie, Tabs[1].Count);
        Series = Library(ItemKind.Series, Tabs[2].Count);
        IsLoading = false;
    }

    private PagedLibraryList Library(string kind, int count)
    {
        var query = LibraryQuery.Favorites(kind);
        return new PagedLibraryList(query, count, (o, l, ct) => library.GetPageAsync(query, o, l, ct));
    }

    partial void OnSelectedTabChanged(FavoritesTab? value)
    {
        if (value is not null)
        {
            setTab(value.Kind); // review I10: no static state, so tests and windows never share a remembered tab
        }
    }

    [RelayCommand]
    private Task OpenChannelAsync(ChannelItem? item) => item is { IsLoaded: true } ? openChannel(item.Key) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenMovieAsync(LibraryItem? item) => item is { IsLoaded: true } ? openItem(ItemKind.Movie, item.Key) : Task.CompletedTask;

    [RelayCommand]
    private Task OpenSeriesAsync(LibraryItem? item) => item is { IsLoaded: true } ? openItem(ItemKind.Series, item.Key) : Task.CompletedTask;

    /// <summary>Raised after a removal reloaded the kind's list: the view re-selects (kind, index) and focuses it (review I6).</summary>
    public event Action<string, int>? PositionRestored;

    /// <summary>Removes a favorite of any kind (the row's star or Delete); the list keeps its position.</summary>
    [RelayCommand]
    private async Task RemoveAsync(object? row)
    {
        string kind;
        int index;
        switch (row)
        {
            case ChannelItem { IsLoaded: true } channel:
                await channels.SetFavoriteAsync(channel.Key, false, CancellationToken.None);
                (kind, index) = (ItemKind.Live, channel.Index);
                break;
            case LibraryItem { IsLoaded: true } item:
                await library.SetFavoriteAsync(item.Kind, item.Key, false, CancellationToken.None);
                (kind, index) = (item.Kind, item.Index);
                break;
            default:
                return;
        }

        await RefreshKindAsync(kind);
        if (_disposed)
        {
            return;
        }

        var count = Tabs.First(t => t.Kind == kind).Count;
        if (count > 0)
        {
            var target = Math.Min(index, count - 1);
            // The new rows are skeletons until their page arrives: wait for it so a second Delete finds a loaded row.
            await (kind switch
            {
                ItemKind.Live => Channels?.EnsurePageAsync(target) ?? Task.CompletedTask,
                ItemKind.Movie => Movies?.EnsurePageAsync(target) ?? Task.CompletedTask,
                _ => Series?.EnsurePageAsync(target) ?? Task.CompletedTask,
            });
            PositionRestored?.Invoke(kind, target);
        }
    }

    /// <summary>Re-reads one kind's count and list, so the other tabs keep their scroll position.</summary>
    private async Task RefreshKindAsync(string kind)
    {
        var tab = Tabs.First(t => t.Kind == kind);
        var favorites = new ChannelQuery(ChannelListKind.Favorites);
        tab.Count = kind == ItemKind.Live
            ? await channels.CountAsync(favorites, CancellationToken.None)
            : await library.CountAsync(LibraryQuery.Favorites(kind), CancellationToken.None);
        if (_disposed)
        {
            return;
        }

        switch (kind)
        {
            case ItemKind.Live:
                Channels?.Cancel();
                Channels = new PagedChannelList(favorites, tab.Count, (o, l, ct) => channels.GetPageAsync(favorites, o, l, ct), resolveLogo: fillLogo);
                break;
            case ItemKind.Movie:
                Movies?.Cancel();
                Movies = Library(kind, tab.Count);
                break;
            default:
                Series?.Cancel();
                Series = Library(kind, tab.Count);
                break;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Channels?.Cancel();
        Movies?.Cancel();
        Series?.Cancel();
    }
}
