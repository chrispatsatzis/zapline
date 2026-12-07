using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.App.Tests;

public sealed class PagedChannelListTests
{
    private static (PagedChannelList List, List<int> Offsets) Make(int count)
    {
        var offsets = new List<int>();
        var list = new PagedChannelList(ChannelQuery.All, count, async (offset, limit, ct) =>
        {
            offsets.Add(offset);
            await Task.Yield(); // like the real repository: the page arrives after the indexer returns
            return (IReadOnlyList<ChannelSummary>)Enumerable.Range(offset, limit)
                .Select(i => new ChannelSummary("k" + i, i + 1, "Channel " + i, null, "c", false)).ToList();
        });
        return (list, offsets);
    }

    [AvaloniaFact]
    public async Task OnlyTouchedPagesAreFetched()
    {
        var (list, offsets) = Make(25_576);
        _ = list[0];
        _ = list[199];
        _ = list[25_575];
        await list.EnsurePageAsync(0);
        await list.EnsurePageAsync(25_575);

        Assert.Equal([0, 25_400], offsets);
        Assert.Equal("Channel 25575", list[25_575].Name);
    }

    [AvaloniaFact]
    public async Task RowsFillInPlace()
    {
        var (list, _) = Make(10);
        var row = list[3];
        Assert.False(row.IsLoaded);
        await list.EnsurePageAsync(3);
        Assert.Same(row, list[3]);
        Assert.True(row.IsLoaded);
        Assert.Equal("4", row.NumberText);
    }

    [AvaloniaFact]
    public void EnumerationDoesNotFetch()
    {
        var (list, offsets) = Make(1000);
        Assert.Equal(1000, list.Count());
        Assert.Empty(offsets);
    }

    [AvaloniaFact]
    public async Task Cancel_PreventsFill()
    {
        var gate = new TaskCompletionSource();
        var list = new PagedChannelList(ChannelQuery.All, 5, async (o, l, ct) =>
        {
            await gate.Task;
            return new List<ChannelSummary> { new("a", 1, "A", null, "c", false) };
        });
        var row = list[0];
        list.Cancel();
        gate.SetResult();
        await list.EnsurePageAsync(0);
        Assert.False(row.IsLoaded);
    }

    [AvaloniaFact]
    public async Task SetPlaying_MarksLoadedAndFutureRows()
    {
        var (list, _) = Make(400);
        await list.EnsurePageAsync(0);
        list.SetPlaying("k5");
        Assert.True(list[5].IsPlaying);
        list.SetPlaying("k300");
        Assert.False(list[5].IsPlaying);
        await list.EnsurePageAsync(300);
        Assert.True(list[300].IsPlaying);
    }
}
