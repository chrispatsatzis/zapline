namespace Zapline.Core.Tests.Fixtures;

internal static class TestWait
{
    /// <summary>Polls <paramref name="condition"/> on the thread pool (yields, then 1 ms delays; never a timing assert); fails after ~10 s.</summary>
    public static async Task UntilAsync(Func<bool> condition)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var spins = 0;
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10))
            {
                throw new TimeoutException("condition not reached");
            }

            // A poll, not a timing assert: spin briefly, then stop burning a core while the condition takes its time.
            if (++spins > 1000)
            {
                await Task.Delay(1);
            }
            else
            {
                await Task.Yield();
            }
        }
    }
}
