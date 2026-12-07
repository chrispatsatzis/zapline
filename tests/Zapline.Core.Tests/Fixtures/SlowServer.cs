using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>Async fake server that counts requests in flight (the provider has max_connections = 1: concurrency matters).</summary>
internal sealed class AsyncFakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> route) : HttpMessageHandler
{
    private int _current;
    private int _max;

    public ConcurrentQueue<(Uri Url, int InFlight)> Started { get; } = new();

    public int MaxConcurrent => Volatile.Read(ref _max);

    public Task<HttpResponseMessage> Route(HttpRequestMessage request, CancellationToken ct) => route(request, ct);

    public IEnumerable<string> CategoryRequests =>
        Started.Select(s => s.Url).Where(u => u.Query.Contains("category_id=", StringComparison.Ordinal))
            .Select(u => Uri.UnescapeDataString(u.Query.Split("category_id=")[1].Split('&')[0]));

    public int Count(Func<Uri, bool> where) => Started.Count(s => where(s.Url));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var now = Interlocked.Increment(ref _current);
        Started.Enqueue((request.RequestUri!, now));
        int seen;
        while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen)
        {
        }

        try
        {
            return await route(request, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _current);
        }
    }
}

/// <summary>A response body that arrives in chunks with a delay, and optionally never ends (a stalled connection).</summary>
internal sealed class ScriptedStream(byte[] data, int chunk, TimeSpan delayPerChunk, bool stallAtEnd = false) : Stream
{
    private int _pos;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_pos >= data.Length)
        {
            if (stallAtEnd)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }

            return 0;
        }

        if (delayPerChunk > TimeSpan.Zero)
        {
            await Task.Delay(delayPerChunk, ct).ConfigureAwait(false);
        }

        var n = Math.Min(Math.Min(chunk, buffer.Length), data.Length - _pos);
        data.AsMemory(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public static HttpResponseMessage Response(string body, int chunk, TimeSpan delay, bool stall = false) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new ScriptedStream(Encoding.UTF8.GetBytes(body), chunk, delay, stall)) };
}

/// <summary>Generated catalogs of a known shape.</summary>
internal static class Catalog
{
    public static string Categories(int count) =>
        "[" + string.Join(",", Enumerable.Range(1, count).Select(i => $"{{\"category_id\":\"{i}\",\"category_name\":\"Cat {i}\"}}")) + "]";

    public static string Item(int streamId, int category, int num) => string.Create(CultureInfo.InvariantCulture,
        $$"""{"num":{{num}},"name":"Channel {{streamId}}","stream_type":"live","stream_id":{{streamId}},"stream_icon":"","epg_channel_id":"e{{streamId}}","category_id":"{{category}}"}""");

    /// <summary>Stream ids are category * 1000 + index, so a category's channels are easy to recognise.</summary>
    public static string ItemsOf(int category, int perCategory) =>
        string.Join(",", Enumerable.Range(1, perCategory).Select(i => Item(category * 1000 + i, category, category * 1000 + i)));

    /// <summary>The bulk list ordered by category (the common panel layout).</summary>
    public static string Grouped(int categories, int perCategory) =>
        "[" + string.Join(",", Enumerable.Range(1, categories).Select(c => ItemsOf(c, perCategory))) + "]";

    /// <summary>Round-robin over the categories: a truncated body leaves every category incomplete.</summary>
    public static string Interleaved(int categories, int perCategory) =>
        "[" + string.Join(",", Enumerable.Range(1, perCategory).SelectMany(i =>
            Enumerable.Range(1, categories).Select(c => Item(c * 1000 + i, c, c * 1000 + i)))) + "]";

    public static string CategoryBody(string id, int perCategory) => "[" + ItemsOf(int.Parse(id, CultureInfo.InvariantCulture), perCategory) + "]";

    /// <summary>An M3U export of the same catalog, Xtream-shaped URLs (account in the path).</summary>
    public static string M3uExport(int categories, int perCategory, string ext = "ts", bool cleanEnd = true)
    {
        var sb = new StringBuilder("#EXTM3U\n");
        for (var c = 1; c <= categories; c++)
        {
            for (var i = 1; i <= perCategory; i++)
            {
                var id = c * 1000 + i;
                sb.Append(CultureInfo.InvariantCulture,
                    $"#EXTINF:-1 tvg-id=\"e{id}\" tvg-name=\"Channel {id}\" tvg-logo=\"http://logo/{id}.png\" group-title=\"Cat {c}\",Channel {id}\n");
                sb.Append(CultureInfo.InvariantCulture, $"http://xt.example:8080/live/alice/s3cret/{id}.{ext}\n");
            }
        }

        if (!cleanEnd)
        {
            sb.Append("#EXTINF:-1 group-title=\"Cat 1\",Cut off here\n");
        }

        return sb.ToString();
    }
}
