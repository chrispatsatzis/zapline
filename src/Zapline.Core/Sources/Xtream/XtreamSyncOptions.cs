namespace Zapline.Core.Sources.Xtream;

/// <summary>
/// Tuning for <see cref="XtreamSourceClient"/>. Defaults are for real providers: per-category requests are slow to
/// start (the server builds each answer) but scale in parallel, so 8 run at once and the width is halved (down to 1)
/// on repeated failures.
/// </summary>
/// <param name="Concurrency">Per-category requests in flight.</param>
/// <param name="RetryBackoff">Pause before the one retry of a failed category (default 1 s).</param>
/// <param name="ProgressInterval">Progress is reported at least this often while data arrives (default 1 s).</param>
/// <param name="SlowAfter">After this long on the bulk list, progress says the server is slow (default 5 s).</param>
/// <param name="BulkUnsupportedAfter">A bulk list that breaks after at least this long can never succeed on this
/// server (a server-side execution limit): default 100 s.</param>
/// <param name="SkipBulk">The server is known not to finish the bulk list (remembered from an earlier sync): go straight
/// to the per-category pass.</param>
/// <param name="StreamWorkersAfter">When the category list is still arriving after this long (a slow server builds it
/// request by request, so the bulk list will be slow too), stop waiting for it: skip the bulk list and fetch each
/// category as soon as it is parsed. Default 3 s.</param>
/// <param name="BulkUnsupportedListAfter">A category list that needed workers started early (see
/// <paramref name="StreamWorkersAfter"/>) only proves "this server can't build the bulk list" when the list itself took
/// at least this long (default 30 s). A list that merely took a few seconds says nothing about the server's limits, and
/// a wrong verdict would send every later sync down the slow per-category road for two weeks.</param>
/// <param name="BreakerThreshold">This many failures in a row without any answer from the server (connection errors,
/// timeouts) trip the circuit breaker: the workers pause, and after <paramref name="BreakerPause"/> the login is probed.
/// A probe that fails fails the sync (default 8).</param>
/// <param name="BreakerPause">How long the breaker waits before its first probe (default 30 s); the next probe waits twice
/// as long.</param>
/// <param name="BreakerProbes">Probes before the sync gives up (default 2).</param>
/// <param name="RetryPassPause">Categories that failed twice get one last try, one at a time, after this pause (default 10 s).</param>
/// <param name="UnknownCategoryFirstByte">How long a category of unknown size may take to send its first byte (default
/// 15 min). Known sizes (from the last sync) scale with <paramref name="FirstBytePerChannel"/>, never below the
/// timeouts' own first-byte limit.</param>
/// <param name="FirstBytePerChannel">First-byte allowance per channel of a category whose size is known (default 0.5 s: the
/// slowest real panel needs about 0.27 s per channel).</param>
/// <param name="CategoryCounts">Channels per category from the last successful sync. When present (a re-sync) the
/// biggest categories are fetched first, which minimises the total time; otherwise the list order is kept.</param>
public sealed record XtreamSyncOptions(
    int Concurrency = 8,
    TimeSpan? RetryBackoff = null,
    TimeSpan? ProgressInterval = null,
    TimeSpan? SlowAfter = null,
    TimeSpan? BulkUnsupportedAfter = null,
    bool SkipBulk = false,
    TimeSpan? StreamWorkersAfter = null,
    IReadOnlyDictionary<string, int>? CategoryCounts = null,
    TimeSpan? BulkUnsupportedListAfter = null,
    int BreakerThreshold = 8,
    TimeSpan? BreakerPause = null,
    int BreakerProbes = 2,
    TimeSpan? RetryPassPause = null,
    TimeSpan? UnknownCategoryFirstByte = null,
    TimeSpan? FirstBytePerChannel = null)
{
    public TimeSpan BulkUnsupportedListAfterOrDefault => BulkUnsupportedListAfter ?? TimeSpan.FromSeconds(30);

    public TimeSpan BreakerPauseOrDefault => BreakerPause ?? TimeSpan.FromSeconds(30);

    public TimeSpan RetryPassPauseOrDefault => RetryPassPause ?? TimeSpan.FromSeconds(10);

    public TimeSpan UnknownCategoryFirstByteOrDefault => UnknownCategoryFirstByte ?? TimeSpan.FromMinutes(15);

    public TimeSpan FirstBytePerChannelOrDefault => FirstBytePerChannel ?? TimeSpan.FromSeconds(0.5);

    public TimeSpan StreamWorkersAfterOrDefault => StreamWorkersAfter ?? TimeSpan.FromSeconds(3);

    public TimeSpan RetryBackoffOrDefault => RetryBackoff ?? TimeSpan.FromSeconds(1);

    public TimeSpan ProgressIntervalOrDefault => ProgressInterval ?? TimeSpan.FromSeconds(1);

    public TimeSpan SlowAfterOrDefault => SlowAfter ?? TimeSpan.FromSeconds(5);

    public TimeSpan BulkUnsupportedAfterOrDefault => BulkUnsupportedAfter ?? TimeSpan.FromSeconds(100);
}
