namespace Zapline.Core.Sources.Xtream;

/// <summary>
/// <c>CancellationTokenSource.CancelAfter</c> on an injectable clock: with <see cref="TimeProvider.System"/> it is the
/// ordinary timer, with a test clock the limit elapses when the test advances it. Dispose to disarm.
/// </summary>
internal readonly struct TimeLimit : IDisposable
{
    private readonly ITimer? _timer;

    private TimeLimit(ITimer? timer) => _timer = timer;

    public static TimeLimit After(CancellationTokenSource cts, TimeSpan limit, TimeProvider time)
    {
        if (ReferenceEquals(time, TimeProvider.System))
        {
            cts.CancelAfter(limit);
            return default;
        }

        return new TimeLimit(time.CreateTimer(static state => ((CancellationTokenSource)state!).Cancel(), cts, limit, Timeout.InfiniteTimeSpan));
    }

    public void Dispose() => _timer?.Dispose();
}
