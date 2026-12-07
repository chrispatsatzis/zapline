using Microsoft.Extensions.Time.Testing;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>
/// Drives code that waits on a <see cref="FakeTimeProvider"/>: time only moves when the test says so, in fixed steps,
/// until the awaited task completes. Nothing here asserts on how long anything took.
/// </summary>
internal static class ClockPump
{
    public static FakeTimeProvider NewClock() => new(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));

    /// <summary>Advances <paramref name="clock"/> by <paramref name="step"/> (letting the thread pool run in between) until <paramref name="task"/> is done.</summary>
    public static async Task<T> RunAsync<T>(FakeTimeProvider clock, Task<T> task, TimeSpan? step = null)
    {
        await PumpAsync(clock, task, step ?? TimeSpan.FromMilliseconds(50));
        return await task;
    }

    public static async Task RunAsync(FakeTimeProvider clock, Task task, TimeSpan? step = null)
    {
        await PumpAsync(clock, task, step ?? TimeSpan.FromMilliseconds(50));
        await task;
    }

    private static async Task PumpAsync(FakeTimeProvider clock, Task task, TimeSpan step)
    {
        // A failure guard, not a measurement: far more simulated time than any test needs.
        for (var i = 0; i < 100_000 && !task.IsCompleted; i++)
        {
            await Task.Yield();
            await Task.Delay(1); // let the pool threads that arm timers run before time moves again
            clock.Advance(step);
        }

        Assert.True(task.IsCompleted, "the simulated clock ran out before the work finished");
    }
}
