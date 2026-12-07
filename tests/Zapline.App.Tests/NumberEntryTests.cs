using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;

namespace Zapline.App.Tests;

public sealed class NumberEntryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1500);

    [AvaloniaFact]
    public async Task Digits_CommitAfterTimeout()
    {
        var clock = new TestClock();
        var entry = new NumberEntry(Timeout, clock);
        int? committed = null;
        entry.Committed += n => committed = n;
        entry.Append(1);
        entry.Append(2);
        Assert.Equal("12", entry.Text);

        await clock.AdvanceAsync(Timeout);

        Assert.Equal(12, committed);
        Assert.Null(entry.Text);
    }

    [AvaloniaFact]
    public async Task EachDigit_RestartsTheTimeout()
    {
        var clock = new TestClock();
        var entry = new NumberEntry(Timeout, clock);
        int? committed = null;
        entry.Committed += n => committed = n;
        entry.Append(1);
        clock.Advance(TimeSpan.FromMilliseconds(1000));
        entry.Append(2);

        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(1499)); // 2.5 s after the first digit, 1.499 s after the last
        Assert.Null(committed);
        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(1));

        Assert.Equal(12, committed);
    }

    [AvaloniaFact]
    public async Task Cancel_NeverCommits()
    {
        var clock = new TestClock();
        var entry = new NumberEntry(Timeout, clock);
        var fired = false;
        entry.Committed += _ => fired = true;
        entry.Append(4);

        entry.Cancel();
        clock.Advance(TimeSpan.FromSeconds(10));
        await TestCatalog.SettleAsync();

        Assert.False(fired);
        Assert.Null(entry.Text);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [AvaloniaFact]
    public void FifthDigit_StartsOver()
    {
        var entry = new NumberEntry(TimeSpan.FromSeconds(10), new TestClock());
        foreach (var d in new[] { 1, 2, 3, 4, 5 })
        {
            entry.Append(d);
        }

        Assert.Equal("5", entry.Text);
    }

    [AvaloniaFact]
    public void CommitNow_FiresImmediately()
    {
        var entry = new NumberEntry(TimeSpan.FromSeconds(10), new TestClock());
        int? committed = null;
        entry.Committed += n => committed = n;
        entry.Append(7);
        entry.CommitNow();
        Assert.Equal(7, committed);
    }

    [AvaloniaFact]
    public void Zero_IsNotAChannel()
    {
        var entry = new NumberEntry(TimeSpan.FromSeconds(10), new TestClock());
        var fired = false;
        entry.Committed += _ => fired = true;
        entry.Append(0);
        entry.CommitNow();
        Assert.False(fired);
    }
}
