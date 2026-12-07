namespace Zapline.Core.Sources.Xtream;

/// <summary>
/// A response body that fails with a <see cref="TimeoutException"/> when a read gets no bytes for <c>idle</c> once data has started (a
/// stalled connection; <c>firstByte</c> applies before the first byte), and reports the cumulative byte count to <c>onBytes</c> as data arrives.
/// </summary>
internal sealed class IdleTimeoutStream(Stream inner, TimeSpan firstByte, TimeSpan idle, Action<long>? onBytes, TimeProvider? time = null)
    : SourceStreams.ReadOnlyStream
{
    private long _total;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limit = _total == 0 ? firstByte : idle;
        using var armed = TimeLimit.After(window, limit, time ?? TimeProvider.System);
        int n;
        try
        {
            n = await inner.ReadAsync(buffer, window.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && window.IsCancellationRequested)
        {
            throw new TimeoutException("No data for " + limit.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " s.");
        }

        if (n > 0)
        {
            _total += n;
            onBytes?.Invoke(_total);
        }

        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
