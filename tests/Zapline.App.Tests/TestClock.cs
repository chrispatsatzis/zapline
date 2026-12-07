using Avalonia.Threading;
using Microsoft.Extensions.Time.Testing;

namespace Zapline.App.Tests;

/// <summary>
/// A fake clock that also knows how many timers are armed, so a test can wait for "the debounce is pending"
/// (instead of sleeping) and then advance exactly past it. Nothing here depends on wall-clock time.
/// </summary>
internal sealed class TestClock : FakeTimeProvider
{
    private int _active;

    public TestClock(DateTimeOffset? start = null)
        : base(start ?? new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero))
    {
        SetLocalTimeZone(TimeZoneInfo.Utc); // guide times and "today" are local: same on every test machine
    }

    /// <summary>Timers created through this clock (Task.Delay, CancelAfter, ...) that are neither fired-and-disposed nor cancelled.</summary>
    public int ActiveTimers => Volatile.Read(ref _active);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var inner = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref _active);
        return new CountingTimer(inner, this);
    }

    /// <summary>Pumps the dispatcher until at least <paramref name="count"/> timers are armed.</summary>
    public Task WaitForTimersAsync(int count = 1) => TestCatalog.Until(() => ActiveTimers >= count);

    /// <summary>Waits for a pending timer, advances the clock past it, and lets the continuations run.</summary>
    public async Task AdvanceAsync(TimeSpan by)
    {
        await WaitForTimersAsync();
        Advance(by);
        await TestCatalog.SettleAsync();
    }

    private sealed class CountingTimer(ITimer inner, TestClock owner) : ITimer
    {
        private int _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._active);
            }

            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
