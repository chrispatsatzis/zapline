using Avalonia.Headless.XUnit;
using Microsoft.Data.Sqlite;
using Zapline.App.ViewModels;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

public sealed class PagedLibraryListTests
{
    private static (PagedLibraryList List, List<int> Offsets) Make(int count, Func<int, Exception?>? fail = null)
    {
        var offsets = new List<int>();
        var list = new PagedLibraryList(LibraryQuery.All(ItemKind.Movie), count, async (offset, limit, ct) =>
        {
            offsets.Add(offset);
            await Task.Yield();
            if (fail?.Invoke(offsets.Count) is { } ex)
            {
                throw ex;
            }

            return (IReadOnlyList<LibrarySummary>)Enumerable.Range(offset, limit)
                .Select(i => new LibrarySummary(ItemKind.Movie, "m" + i, "Movie " + i, null, 2000 + i % 20, i % 3 == 0 ? null : 7.5, "c", false,
                    Progress: i == 1 ? 0.25 : null, Watched: i == 2))
                .ToList();
        });
        return (list, offsets);
    }

    [AvaloniaFact]
    public async Task OnlyTouchedPagesAreFetched_AndRowsFillInPlace()
    {
        var (list, offsets) = Make(120_000);
        var row = list[119_999];
        Assert.False(row.IsLoaded);
        await list.EnsurePageAsync(119_999);

        Assert.Same(row, list[119_999]);
        Assert.True(row.IsLoaded);
        Assert.Equal("Movie 119999", row.Name);
        Assert.Equal([119_800], offsets);
    }

    [AvaloniaFact]
    public async Task Subtitle_Progress_Watched()
    {
        var (list, _) = Make(10);
        _ = list[0];
        await list.EnsurePageAsync(0);
        Assert.Equal("2000", list[0].Subtitle);
        Assert.Equal("2001 · ★ 7.5", list[1].Subtitle);
        Assert.True(list[1].HasProgress);
        Assert.Equal(0.25, list[1].Progress);
        Assert.True(list[2].IsWatched);
    }

    [AvaloniaFact]
    public async Task CancelledListsNeverFill()
    {
        var (list, _) = Make(10);
        var row = list[0];
        list.Cancel();
        await list.EnsurePageAsync(0);
        Assert.False(row.IsLoaded);
    }

    [AvaloniaFact]
    public async Task ABusyDatabaseRetriesOnTheNextAccess()
    {
        var (list, offsets) = Make(10, n => n == 1 ? new SqliteException("busy", 5) : null);
        _ = list[0];
        await list.EnsurePageAsync(0);
        Assert.False(list[0].IsLoaded);
        await list.EnsurePageAsync(0);
        Assert.True(list[0].IsLoaded);
        Assert.Equal([0, 0], offsets);
    }

    [AvaloniaFact]
    public async Task ADisposedDatabase_DropsThePage_InsteadOfFaultingItForever()
    {
        var (list, offsets) = Make(10, n => n == 1 ? new ObjectDisposedException("db") : null);
        _ = list[0];
        await list.EnsurePageAsync(0);
        Assert.False(list[0].IsLoaded);
        await list.EnsurePageAsync(0);
        Assert.True(list[0].IsLoaded);
        Assert.Equal([0, 0], offsets);
    }
}
