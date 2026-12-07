using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Zapline.App.Services;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.App.ViewModels;

/// <summary>
/// Spec §6.4 Guide. Rows are a <see cref="PagedChannelList"/> (virtualized like Live); time is virtualized by fetching
/// each page's programmes for a window around the view and drawing only the visible 3 hours (<c>GuideRowStrip</c>).
/// Created when the Guide page opens and disposed when it closes. UI thread; every read is awaited off it.
/// </summary>
public sealed partial class GuideViewModel : ObservableObject, IDisposable
{
    public const double VisibleMinutes = 180;
    private static readonly TimeSpan FetchBefore = TimeSpan.FromHours(3);
    private static readonly TimeSpan FetchAfter = TimeSpan.FromHours(9);
    private readonly CatalogRepository _repo;
    private readonly EpgRepository _epg;
    private readonly LiveViewModel _live;
    private readonly TimeProvider _time;
    private CancellationTokenSource? _listCts;
    private CancellationTokenSource? _tickCts;
    private (DateTimeOffset From, DateTimeOffset To)? _window;
    private DateTimeOffset _focus;
    private bool _suppress;
    private bool _disposed;

    public GuideViewModel(CatalogRepository repo, EpgRepository epg, LiveViewModel live, TimeProvider time)
    {
        _repo = repo;
        _epg = epg;
        _live = live;
        _time = time;
        var now = time.GetUtcNow();
        Now = now;
        GuideStart = Floor30(now.AddDays(-1));
        GuideEnd = now.AddDays(7);
        _focus = now;
        ViewStart = Floor30(now.AddMinutes(-30));
    }

    public TimeZoneInfo Zone => _time.LocalTimeZone;

    /// <summary>The earliest time the view can show (the guide keeps a day of the past).</summary>
    public DateTimeOffset GuideStart { get; }

    public DateTimeOffset GuideEnd { get; }

    public double MaxScrollMinutes => Math.Max(0, (GuideEnd - GuideStart).TotalMinutes - VisibleMinutes);

    /// <summary>The horizontal scroll bar's value: minutes from <see cref="GuideStart"/> to the view start.</summary>
    public double ScrollMinutes
    {
        get => (ViewStart - GuideStart).TotalMinutes;
        set => ViewStart = GuideStart.AddMinutes(Math.Clamp(value, 0, MaxScrollMinutes));
    }

    public string ViewDayText => GuideText.Day(ViewStart, Zone, Now);

    public ObservableCollection<CategoryItem> Categories { get; } = [];

    public event Action<int>? ScrollToIndexRequested;

    /// <summary>Enter / double-click / Watch: (category key, channel key). The shell hands off to Live.</summary>
    public event Action<string?, string>? WatchRequested;

    [ObservableProperty]
    public partial CategoryItem? SelectedCategory { get; set; }

    [ObservableProperty]
    public partial PagedChannelList? Channels { get; set; }

    [ObservableProperty]
    public partial ChannelItem? SelectedChannel { get; set; }

    [ObservableProperty]
    public partial ProgrammeInfo? SelectedProgramme { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScrollMinutes), nameof(ViewDayText))]
    public partial DateTimeOffset ViewStart { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewDayText))]
    public partial DateTimeOffset Now { get; set; }

    [ObservableProperty]
    public partial bool HasGuide { get; set; } = true;

    [ObservableProperty]
    public partial bool IsListLoading { get; set; } = true;

    [ObservableProperty]
    public partial bool IsListEmpty { get; set; }

    /// <summary>"Guide updated 2 h ago · 2,345 channels" (set by the shell, Task 11).</summary>
    [ObservableProperty]
    public partial string? StatusText { get; set; }

    [ObservableProperty]
    public partial string DetailTitle { get; set; } = "";

    [ObservableProperty]
    public partial string? DetailTimes { get; set; }

    [ObservableProperty]
    public partial string? DetailDescription { get; set; }

    [ObservableProperty]
    public partial string? DetailChannel { get; set; }

    [ObservableProperty]
    public partial bool DetailIsOn { get; set; }

    internal bool IsTicking => _tickCts is { IsCancellationRequested: false };

    public async Task InitializeAsync()
    {
        CopyCategories(_live.SelectedCategory?.Key);
        await RefreshHasGuideAsync();
        await LoadListAsync(_live.Detail?.Key ?? _live.SelectedChannel?.Key);
        ArmTick();
    }

    /// <summary>
    /// The catalog was swapped: re-copy Live's (already reloaded) categories, keeping the selected one by key (All
    /// if it is gone), then reload the rows, keeping the selected channel by key.
    /// </summary>
    public async Task ReloadAsync()
    {
        var channel = SelectedChannel?.Key;
        CopyCategories(SelectedCategory?.Key);
        await LoadListAsync(channel);
    }

    /// <summary>Live's categories without Recent, selecting <paramref name="key"/> if present (no reload is triggered).</summary>
    private void CopyCategories(string? key)
    {
        _suppress = true;
        try
        {
            Categories.Clear();
            foreach (var c in _live.Categories.Where(c => c.Key != CategoryItem.RecentKey))
            {
                Categories.Add(c);
            }

            SelectedCategory = Categories.FirstOrDefault(c => c.Key == key)
                               ?? Categories.FirstOrDefault(c => c.Key == CategoryItem.AllKey)
                               ?? Categories.FirstOrDefault();
        }
        finally
        {
            _suppress = false;
        }
    }

    /// <summary>The guide was swapped or its offset changed: re-read the programmes of every loaded row.</summary>
    public async Task GuideChangedAsync()
    {
        if (_disposed)
        {
            return;
        }

        await RefreshHasGuideAsync();
        _window = null;
        await RefetchLoadedAsync();
        ArmTick();
    }

    /// <summary>The Guide row's "Choose guide channel…" (Task 12): the same panel as Live's; this page's rows re-read after a pick.</summary>
    public GuideMatchViewModel OpenGuideMatch(ChannelItem row) =>
        _live.NewGuideMatch(row.Key, row.Name, async () =>
        {
            if (!_disposed)
            {
                await GuideChangedAsync();
            }
        });

    [RelayCommand]
    public void Watch()
    {
        if (SelectedChannel is { IsLoaded: true } row)
        {
            WatchRequested?.Invoke(SelectedCategory?.Key, row.Key);
        }
    }

    [RelayCommand]
    public void JumpToNow()
    {
        Now = _time.GetUtcNow();
        _focus = Now;
        ViewStart = Floor30(Now.AddMinutes(-30));
        SelectAtFocus();
    }

    /// <summary>← / →: the previous / next programme of the selected row (the view follows).</summary>
    public void MoveProgramme(int delta)
    {
        if (SelectedChannel is not { } row || row.Programmes is not { Count: > 0 } list)
        {
            ScrollMinutes += delta * 30;
            return;
        }

        var index = SelectedProgramme is { } current ? FindIndex(list, current.Start) : -1;
        var next = index >= 0
            ? (index + delta >= 0 && index + delta < list.Count ? list[index + delta] : null)
            : delta > 0 ? list.FirstOrDefault(p => p.Start >= _focus) : list.LastOrDefault(p => p.End <= _focus);
        if (next is null)
        {
            ScrollMinutes += delta * 30; // the edge of the fetched window: moving the view fetches more
            return;
        }

        Select(row, next);
    }

    /// <summary>A programme (or an empty part of a row) was clicked.</summary>
    public void Select(ChannelItem row, ProgrammeInfo? programme)
    {
        _suppress = true;
        try
        {
            SelectedChannel = row;
        }
        finally
        {
            _suppress = false;
        }

        if (programme is not null)
        {
            EnsureVisible(programme);
            _focus = programme.Start > ViewStart ? programme.Start : ViewStart;
        }

        SelectedProgramme = programme;
        UpdateDetail();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _listCts?.Cancel();
        _tickCts?.Cancel();
        Channels?.Cancel();
    }

    partial void OnSelectedCategoryChanged(CategoryItem? value)
    {
        if (!_suppress && value is not null)
        {
            Forget(LoadListAsync(null));
        }
    }

    partial void OnSelectedChannelChanged(ChannelItem? value)
    {
        if (!_suppress)
        {
            SelectAtFocus();
        }

        UpdateDetail();
    }

    partial void OnSelectedProgrammeChanged(ProgrammeInfo? value) => UpdateDetail();

    partial void OnNowChanged(DateTimeOffset value) => UpdateDetail();

    partial void OnViewStartChanged(DateTimeOffset value)
    {
        if (_disposed || Channels is null)
        {
            return;
        }

        if (_window is { } w && value >= w.From && value.AddMinutes(VisibleMinutes) <= w.To)
        {
            return;
        }

        _window = null;
        Forget(RefetchLoadedAsync());
    }

    private async Task LoadListAsync(string? keepKey)
    {
        _listCts?.Cancel();
        var cts = _listCts = new CancellationTokenSource();
        if (_disposed || SelectedCategory is not { } category)
        {
            IsListLoading = false;
            IsListEmpty = true;
            return;
        }

        IsListLoading = true;
        try
        {
            var query = category.Query;
            var count = await _repo.CountAsync(query, cts.Token);
            var index = keepKey is null || count == 0 ? 0 : Math.Max(0, await _repo.IndexOfAsync(query, keepKey, cts.Token));
            _window = null;
            var list = new PagedChannelList(query, count, (o, l, c) => _repo.GetPageAsync(query, o, l, c), resolveLogo: _live.FillLogo);
            list.PageLoaded += items => Forget(FillProgrammesAsync(list, items));
            if (count > 0)
            {
                using var registration = cts.Token.Register(static l => ((PagedChannelList)l!).Cancel(), list);
                await list.EnsurePageAsync(index);
            }

            cts.Token.ThrowIfCancellationRequested();
            Channels?.Cancel();
            _suppress = true;
            try
            {
                Channels = list;
                SelectedChannel = count > 0 ? list[index] : null;
            }
            finally
            {
                _suppress = false;
            }

            SelectAtFocus();
            IsListEmpty = count == 0;
            IsListLoading = false;
            if (count > 0)
            {
                ScrollToIndexRequested?.Invoke(index);
            }
        }
        catch (OperationCanceledException)
        {
            // superseded
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            if (!cts.IsCancellationRequested)
            {
                IsListLoading = false;
                IsListEmpty = true;
            }
        }
    }

    private async Task RefetchLoadedAsync()
    {
        if (Channels is not { } list)
        {
            return;
        }

        foreach (var chunk in list.LoadedItems.Chunk(PagedChannelList.DefaultPageSize))
        {
            await FillProgrammesAsync(list, chunk);
        }
    }

    private async Task FillProgrammesAsync(PagedChannelList list, IReadOnlyList<ChannelItem> items)
    {
        var window = _window ??= (ViewStart - FetchBefore, ViewStart.AddMinutes(VisibleMinutes) + FetchAfter);
        IReadOnlyDictionary<string, IReadOnlyList<ProgrammeInfo>> found;
        try
        {
            found = await _epg.GetWindowAsync(items.Select(i => i.Key).ToArray(), window.From, window.To, CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return; // the guide is being swapped: the swap's refresh re-reads
        }

        if (_disposed || list.IsCancelled || _window is not { } current || current != window)
        {
            return; // superseded by another list or another window
        }

        foreach (var item in items)
        {
            item.Programmes = found.GetValueOrDefault(item.Key) ?? [];
        }

        if (SelectedChannel is { } selected && items.Contains(selected))
        {
            SelectAtFocus();
        }
    }

    private void SelectAtFocus()
    {
        var programme = SelectedChannel?.Programmes?.FirstOrDefault(p => p.IsOn(_focus));
        if (programme != SelectedProgramme)
        {
            SelectedProgramme = programme;
        }
    }

    private void EnsureVisible(ProgrammeInfo p)
    {
        var viewEnd = ViewStart.AddMinutes(VisibleMinutes);
        if (p.End <= ViewStart || (p.Start < ViewStart && p.End < ViewStart.AddMinutes(30)))
        {
            ScrollMinutes = (Floor30(p.Start) - GuideStart).TotalMinutes;
        }
        else if (p.Start >= viewEnd.AddMinutes(-30))
        {
            ScrollMinutes = (Floor30(p.Start.AddMinutes(-30)) - GuideStart).TotalMinutes;
        }
    }

    private void UpdateDetail()
    {
        DetailChannel = SelectedChannel is { IsLoaded: true } row ? row.Name : null;
        if (SelectedProgramme is { } p)
        {
            var on = p.IsOn(Now);
            DetailTitle = p.Title;
            DetailTimes = $"{GuideText.Day(p.Start, Zone, Now)} · {GuideText.Range(p, Zone)}" + (on ? " · " + GuideText.Left(p, Now) : "");
            DetailDescription = p.Description;
            DetailIsOn = on;
        }
        else
        {
            DetailTitle = SelectedChannel is null ? "" : LiveViewModel.NoProgrammeText;
            DetailTimes = null;
            DetailDescription = null;
            DetailIsOn = true; // the channel itself can always be watched
        }
    }

    private async Task RefreshHasGuideAsync()
    {
        try
        {
            HasGuide = await _epg.HasProgrammesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            HasGuide = false;
        }
    }

    private void ArmTick()
    {
        if (_disposed || !HasGuide)
        {
            _tickCts?.Cancel();
            _tickCts = null;
            return;
        }

        if (IsTicking)
        {
            return;
        }

        var cts = _tickCts = new CancellationTokenSource();
        Forget(TickAsync(cts.Token));
    }

    private async Task TickAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = _time.GetUtcNow();
                await Task.Delay(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(now.UtcTicks % TimeSpan.TicksPerMinute), _time, ct);
                Now = _time.GetUtcNow();
            }
        }
        catch (OperationCanceledException)
        {
            // closed
        }
    }

    private static int FindIndex(IReadOnlyList<ProgrammeInfo> list, DateTimeOffset start)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].Start == start)
            {
                return i;
            }
        }

        return -1;
    }

    private static DateTimeOffset Floor30(DateTimeOffset t) =>
        new(t.UtcTicks - t.UtcTicks % TimeSpan.FromMinutes(30).Ticks, TimeSpan.Zero);

    private static bool IsStorageFailure(Exception ex) => ex is SqliteException or ObjectDisposedException or IOException or UnauthorizedAccessException;

    private static async void Forget(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Guide", ex);
        }
    }
}
