using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.App.Services;
using Zapline.Core.Models;
using Zapline.Core.Search;

namespace Zapline.App.ViewModels;

public sealed partial class SearchRow(SearchHit hit, string? image, string caption) : ObservableObject
{
    public SearchHit Hit { get; } = hit;

    public string? Image { get; } = image;

    public string Caption { get; } = caption;

    public string Name => Hit.Name;

    public string Kind => Hit.Kind;

    public bool IsLive => Hit.Kind == ItemKind.Live;

    public string? NumberText => Hit.Number is { } n ? n.ToString(CultureInfo.InvariantCulture) : null;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

public sealed class SearchGroupItem(string kind, string title, int total, bool capped, IReadOnlyList<SearchRow> rows)
{
    public string Kind { get; } = kind;

    public IReadOnlyList<SearchRow> Rows { get; } = rows;

    public string Header => $"{title} · {total.ToString("N0", CultureInfo.CurrentCulture)}{(capped ? "+" : "")}";

    public bool HasMore => total > Rows.Count;
}

/// <summary>D8 search overlay: debounced, cancellable, grouped; navigation is the shell's job.</summary>
public sealed partial class SearchViewModel(SearchRepository repo, Func<SearchRow, bool, Task> open, Func<string, string, Task> showAll,
    Func<string?, string?> fillLogo, TimeProvider time) : ObservableObject, IDisposable
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(150);
    public const int PerGroup = 8;

    private CancellationTokenSource? _cts;

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    public partial bool IsSearching { get; private set; }

    [ObservableProperty]
    public partial string? Hint { get; private set; } = "Search channels, movies and series";

    [ObservableProperty]
    public partial bool UsedIndex { get; private set; } = true;

    [ObservableProperty]
    public partial SearchRow? SelectedRow { get; set; }

    public ObservableCollection<SearchGroupItem> Groups { get; } = [];

    /// <summary>Tests: how many queries reached the repository.</summary>
    public int QueriesRun { get; private set; }

    partial void OnSelectedRowChanged(SearchRow? oldValue, SearchRow? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }
    }

    partial void OnTextChanged(string value)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        _ = RunAsync(value, cts.Token);
    }

    private async Task RunAsync(string text, CancellationToken ct)
    {
        if (!SearchQuery.IsSearchable(text))
        {
            Groups.Clear();
            SelectedRow = null;
            IsSearching = false;
            Hint = text.Trim().Length == 0 ? "Search channels, movies and series" : "Type at least 2 characters";
            return;
        }

        IsSearching = true;
        try
        {
            await Task.Delay(Debounce, time, ct);
            QueriesRun++;
            var results = await repo.SearchAsync(text, PerGroup, ct); // reader connection, off the UI thread
            if (ct.IsCancellationRequested)
            {
                return;
            }

            Groups.Clear();
            foreach (var group in results.Groups.Where(g => g.Hits.Count > 0))
            {
                Groups.Add(new SearchGroupItem(group.Kind, Title(group.Kind), group.Total, group.TotalCapped,
                    group.Hits.Select(h => new SearchRow(h, h.Kind == ItemKind.Live ? fillLogo(h.Image) : h.Image, Caption(h))).ToList()));
            }

            UsedIndex = results.UsedIndex;
            SelectedRow = null;
            Hint = Groups.Count == 0 ? $"Nothing found for \"{text.Trim()}\"" : null;
            IsSearching = false;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // a newer keystroke, or the profile database was closed under the query: no results, no error
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Search", ex);
            Hint = "Search isn't available right now.";
            IsSearching = false;
        }
    }

    public void MoveSelection(int delta)
    {
        var rows = Groups.SelectMany(g => g.Rows).ToList();
        if (rows.Count == 0)
        {
            return;
        }

        var index = SelectedRow is null ? (delta > 0 ? -1 : rows.Count) : rows.IndexOf(SelectedRow);
        SelectedRow = rows[Math.Clamp(index + delta, 0, rows.Count - 1)];
    }

    public Task OpenSelectedAsync(bool fullscreen) =>
        (SelectedRow ?? Groups.SelectMany(g => g.Rows).FirstOrDefault()) is { } row ? OpenAsync(row, fullscreen) : Task.CompletedTask;

    public Task OpenAsync(SearchRow row, bool fullscreen) => open(row, fullscreen && row.Kind == ItemKind.Live);

    public Task ShowAllAsync(SearchGroupItem group) => showAll(group.Kind, Text.Trim());

    public void Dispose() => _cts?.Cancel();

    private static string Title(string kind) => kind switch
    {
        ItemKind.Live => "Channels",
        ItemKind.Movie => "Movies",
        _ => "Series",
    };

    private static string Caption(SearchHit h) => h.Kind == ItemKind.Live
        ? h.CategoryName ?? ""
        : string.Join(" · ", new[] { h.Year?.ToString(CultureInfo.InvariantCulture), h.CategoryName }.Where(s => !string.IsNullOrEmpty(s)));
}
