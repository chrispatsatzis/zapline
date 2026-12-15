using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;

namespace Zapline.App.Services;

/// <summary>
/// Spec §4.8 logo cache. Requests are served newest-first (LIFO) by at most <c>maxConcurrency</c> workers, so the
/// rows on screen win during fast scrolling; a request whose callers all cancelled (row recycled) is dropped before
/// it starts. Each fetch has an 8 s timeout. Bytes go to an on-disk cache (SHA-1 of the URL, LRU by last access,
/// capped), decoded bitmaps (at display width) to a bounded in-memory LRU, failures to a per-session negative cache.
/// Decoding runs on worker threads; callers await on the UI thread and assign the bitmap there.
/// Callers must pass an already-filled URL (credential placeholders resolved by the view-model layer); this class never sees secrets.
/// </summary>
public sealed class LogoCache : IDisposable
{
    private const int MaxDimension = 4096;
    private static readonly TimeSpan TransientFailureTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);
    private readonly HttpClient _http;
    private readonly string _dir;
    private readonly int _decodeWidth;
    private readonly int _maxConcurrency;
    private readonly long _diskCapBytes;
    private readonly int _memoryEntries;
    private readonly int _maxBytes;
    private readonly object _gate = new();
    private readonly LinkedList<Request> _pending = new();
    private readonly Dictionary<string, Request> _byUrl = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<(string Url, Bitmap Bitmap)>> _memory = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Url, Bitmap Bitmap)> _memoryOrder = new();
    // Value null = failed for the whole session (404, not an image); otherwise the time the entry expires (timeout, 5xx, shutdown).
    private readonly Dictionary<string, DateTimeOffset?> _failed = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private int _running;
    private bool _disposed;
    private int _requestCount;
    private long _writtenSinceTrim;
    private int _trimming;

    /// <summary>
    /// Review M7: after this many bytes written since the last trim, one background trim runs, so a long session cannot grow
    /// the folder far past its cap (the start-up trim alone only runs once). Default: a tenth of the cap, at least 8 MiB.
    /// </summary>
    internal long AutoTrimEveryBytes { get; set; }

    /// <summary>Number of <see cref="GetAsync"/> calls so far (tests).</summary>
    internal int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary>True once a request for the URL failed and the failure is remembered (tests wait on this instead of guessing).</summary>
    internal bool IsKnownFailure(string url)
    {
        lock (_gate)
        {
            return _failed.TryGetValue(url, out var expiry) && (expiry is null || Time.GetUtcNow() < expiry);
        }
    }

    /// <summary>Clock for negative-cache expiry; tests replace it.</summary>
    internal TimeProvider Time { get; set; } = TimeProvider.System;

    public LogoCache(HttpClient http, string directory, int decodeWidth = 128, int maxConcurrency = 6,
        long diskCapBytes = 500L * 1024 * 1024, int memoryEntries = 600, int maxBytes = 2 * 1024 * 1024)
    {
        _http = http;
        _dir = directory;
        _decodeWidth = decodeWidth;
        _maxConcurrency = maxConcurrency;
        _diskCapBytes = diskCapBytes;
        _memoryEntries = memoryEntries;
        _maxBytes = maxBytes;
        AutoTrimEveryBytes = Math.Max(diskCapBytes / 10, 8L * 1024 * 1024);
        Directory.CreateDirectory(directory);
    }

    /// <summary>Set once by the composition root; used by <c>ChannelLogo</c>.</summary>
    public static LogoCache? Shared { get; set; }

    /// <summary>The bitmap, or null if the logo is missing/broken (show the monogram). Cancels with the row.</summary>
    public async Task<Bitmap?> GetAsync(string url, CancellationToken ct)
    {
        Interlocked.Increment(ref _requestCount);
        Request request;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_memory.TryGetValue(url, out var node))
            {
                _memoryOrder.Remove(node);
                _memoryOrder.AddFirst(node);
                return node.Value.Bitmap;
            }

            if (_failed.TryGetValue(url, out var expiry))
            {
                if (expiry is null || Time.GetUtcNow() < expiry)
                {
                    return null;
                }

                _failed.Remove(url);
            }

            if (_byUrl.TryGetValue(url, out var existing))
            {
                request = existing;
                if (request.Node is not null)
                {
                    _pending.Remove(request.Node); // re-requested: move to the front of the LIFO
                    _pending.AddLast(request.Node);
                }
            }
            else
            {
                request = new Request(url);
                request.Node = _pending.AddLast(request);
                _byUrl[url] = request;
            }

            request.Waiters++;
        }

        using var registration = ct.CanBeCanceled ? ct.Register(() => Release(request)) : default;
        Pump();
        return await request.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Bytes of cached images on disk (Settings shows what "Clear image cache" freed). Call off the UI thread.</summary>
    public long DiskBytes
    {
        get
        {
            try
            {
                return new DirectoryInfo(_dir).EnumerateFiles("*.img").Sum(f => f.Length);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }
    }

    /// <summary>Settings → Library → "Clear image cache": deletes the cached files and forgets decoded bitmaps and failures.</summary>
    public void ClearDisk()
    {
        lock (_gate)
        {
            _memory.Clear();
            _memoryOrder.Clear();
            _failed.Clear();
        }

        foreach (var file in Directory.EnumerateFiles(_dir))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // in use by a running fetch: it is replaced on the next write
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Deletes least-recently-used files until the cache is under its cap. Call off the UI thread.</summary>
    public void TrimDisk()
    {
        var dir = new DirectoryInfo(_dir);
        foreach (var tmp in dir.GetFiles("*.tmp"))
        {
            try
            {
                if (DateTime.UtcNow - tmp.LastWriteTimeUtc > StaleTempAge)
                {
                    tmp.Delete();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var files = dir.GetFiles("*.img").OrderBy(f => f.LastAccessTimeUtc).ToList();
        var total = files.Sum(f => f.Length);
        foreach (var f in files)
        {
            if (total <= _diskCapBytes)
            {
                break;
            }

            total -= f.Length;
            try
            {
                f.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public void Dispose()
    {
        List<Request> orphans;
        lock (_gate)
        {
            _disposed = true;
            orphans = [.. _pending];
            _pending.Clear();
            _byUrl.Clear();
            foreach (var (_, bitmap) in _memoryOrder)
            {
                bitmap.Dispose();
            }

            _memory.Clear();
            _memoryOrder.Clear();
        }

        _shutdown.Cancel();
        foreach (var request in orphans)
        {
            request.Completion.TrySetResult(null);
        }
    }

    private void Release(Request request)
    {
        lock (_gate)
        {
            request.Waiters--;
            if (request.Waiters > 0 || request.Node is null)
            {
                return; // others still want it, or it already started
            }

            _pending.Remove(request.Node);
            request.Node = null;
            _byUrl.Remove(request.Url);
        }

        request.Completion.TrySetCanceled();
    }

    private void Pump()
    {
        lock (_gate)
        {
            while (!_disposed && _running < _maxConcurrency && _pending.Last is { } node)
            {
                _pending.RemoveLast();
                node.Value.Node = null;
                _running++;
                var request = node.Value;
                _ = Task.Run(() => RunAsync(request));
            }
        }
    }

    private async Task RunAsync(Request request)
    {
        Outcome outcome;
        try
        {
            outcome = await LoadAsync(request.Url).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Timeouts, shutdown, network and disk errors: a missing logo now, but worth retrying later. Nothing may
            // escape: the slot count and the caller's completion below must always be released.
            outcome = Outcome.Transient;
        }

        var bitmap = outcome.Bitmap;
        lock (_gate)
        {
            _byUrl.Remove(request.Url);
            _running--;
            if (_disposed)
            {
                bitmap?.Dispose();
                bitmap = null;
            }
            else if (bitmap is null)
            {
                _failed[request.Url] = outcome.IsTransient ? Time.GetUtcNow() + TransientFailureTtl : null;
            }
            else
            {
                _memory[request.Url] = _memoryOrder.AddFirst((request.Url, bitmap));
                while (_memoryOrder.Count > _memoryEntries && _memoryOrder.Last is { } last)
                {
                    _memoryOrder.RemoveLast();
                    _memory.Remove(last.Value.Url);
                    // Not disposed: a realized row may still display it; the GC finalizes it once unreferenced.
                }
            }
        }

        request.Completion.TrySetResult(bitmap);
        Pump();
    }

    private async Task<Outcome> LoadAsync(string url)
    {
        var path = Path.Combine(_dir, Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(url))) + ".img");
        if (File.Exists(path))
        {
            try
            {
                var cached = await File.ReadAllBytesAsync(path, _shutdown.Token).ConfigureAwait(false);
                var bitmap = Decode(cached);
                File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
                return new Outcome(bitmap, false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Truncated, garbage or unreadable cache file: drop it and fetch again.
                TryDelete(path);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // 403/429: a hotlink or rate limit that may lift (or be fixed by the User-Agent): not a verdict for the whole session
            return (int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                ? Outcome.Transient : Outcome.Permanent;
        }

        if (response.Content.Headers.ContentLength > _maxBytes)
        {
            return Outcome.Permanent;
        }

        var buffer = new MemoryStream();
        await using (var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
        {
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await body.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > _maxBytes)
                {
                    return Outcome.Permanent; // abort: dropping the response stops the download
                }

                buffer.Write(chunk, 0, read);
            }
        }

        var bytes = buffer.ToArray();
        Bitmap decoded;
        try
        {
            decoded = Decode(bytes);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Outcome.Permanent;
        }

        await WriteAtomicAsync(path, bytes).ConfigureAwait(false);
        return new Outcome(decoded, false);
    }

    private async Task WriteAtomicAsync(string path, byte[] bytes)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, _shutdown.Token).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            NoteWritten(bytes.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            TryDelete(tmp); // the logo still shows; it is just not cached
        }
    }

    private void NoteWritten(int length)
    {
        if (Interlocked.Add(ref _writtenSinceTrim, length) < AutoTrimEveryBytes || Interlocked.CompareExchange(ref _trimming, 1, 0) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _writtenSinceTrim, 0);
        _ = Task.Run(() =>
        {
            try
            {
                if (!_disposed)
                {
                    TrimDisk();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            finally
            {
                Volatile.Write(ref _trimming, 0);
            }

            // Writes that landed while this trim ran were counted but could not start one: without this check the folder
            // stays over its cap until the next write.
            if (!_disposed)
            {
                NoteWritten(0);
            }
        });
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Validates magic bytes and header size, then decodes at display width. Throws on anything unusable.</summary>
    private Bitmap Decode(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > _maxBytes || !LooksLikeImage(bytes))
        {
            throw new InvalidDataException("not an image");
        }

        if (TryReadDimensions(bytes, out var w, out var h) && (w > MaxDimension || h > MaxDimension || w <= 0 || h <= 0))
        {
            throw new InvalidDataException("image too large");
        }

        using var stream = new MemoryStream(bytes);
        var bitmap = Bitmap.DecodeToWidth(stream, _decodeWidth, BitmapInterpolationMode.HighQuality);
        if (bitmap.PixelSize.Height > MaxDimension)
        {
            bitmap.Dispose(); // extreme aspect ratio whose header we could not read
            throw new InvalidDataException("image too tall");
        }

        return bitmap;
    }

    /// <summary>Pixel size from the file header (PNG, GIF, BMP, JPEG, WebP); false if it cannot be read cheaply.</summary>
    internal static bool TryReadDimensions(byte[] b, out int width, out int height)
    {
        width = height = 0;
        static int Be16(byte[] b, int i) => (b[i] << 8) | b[i + 1];
        static int Le16(byte[] b, int i) => b[i] | (b[i + 1] << 8);
        static int Le24(byte[] b, int i) => b[i] | (b[i + 1] << 8) | (b[i + 2] << 16);

        if (b.Length >= 24 && b[0] == 0x89 && b[1] == 0x50)
        {
            width = (b[16] << 24) | (b[17] << 16) | (b[18] << 8) | b[19];
            height = (b[20] << 24) | (b[21] << 16) | (b[22] << 8) | b[23];
            return true;
        }

        if (b.Length >= 10 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F')
        {
            (width, height) = (Le16(b, 6), Le16(b, 8));
            return true;
        }

        if (b.Length >= 26 && b[0] == (byte)'B' && b[1] == (byte)'M')
        {
            width = BitConverter.ToInt32(b, 18);
            height = Math.Abs(BitConverter.ToInt32(b, 22));
            return true;
        }

        if (b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < b.Length)
            {
                if (b[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                var marker = b[i + 1];
                if (marker is 0xFF)
                {
                    i++;
                    continue;
                }

                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                {
                    (height, width) = (Be16(b, i + 5), Be16(b, i + 7));
                    return true;
                }

                if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
                {
                    i += 2;
                    continue;
                }

                i += 2 + Be16(b, i + 2);
            }

            return false;
        }

        if (b.Length >= 30 && b[0] == (byte)'R' && b[8] == (byte)'W')
        {
            if (b[12] == (byte)'V' && b[15] == (byte)' ')
            {
                (width, height) = (Le16(b, 26) & 0x3FFF, Le16(b, 28) & 0x3FFF);
                return true;
            }

            if (b[12] == (byte)'V' && b[15] == (byte)'L')
            {
                width = 1 + (b[21] | ((b[22] & 0x3F) << 8));
                height = 1 + ((b[22] >> 6) | (b[23] << 2) | ((b[24] & 0x0F) << 10));
                return true;
            }

            if (b[12] == (byte)'V' && b[15] == (byte)'X')
            {
                (width, height) = (1 + Le24(b, 24), 1 + Le24(b, 27));
                return true;
            }
        }

        return false;
    }

    private readonly record struct Outcome(Bitmap? Bitmap, bool IsTransient)
    {
        public static Outcome Transient => new(null, true);

        public static Outcome Permanent => new(null, false);
    }

    /// <summary>PNG, JPEG, GIF, WebP, BMP or ICO magic bytes; anything else (HTML error pages) is rejected.</summary>
    private static bool LooksLikeImage(byte[] b) =>
        (b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
        || (b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8)
        || (b.Length > 6 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F')
        || (b.Length > 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[8] == (byte)'W' && b[9] == (byte)'E')
        || (b.Length > 2 && b[0] == (byte)'B' && b[1] == (byte)'M')
        || (b.Length > 4 && b[0] == 0 && b[1] == 0 && b[2] == 1 && b[3] == 0);

    private sealed class Request(string url)
    {
        public string Url { get; } = url;

        public TaskCompletionSource<Bitmap?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Request>? Node { get; set; }

        public int Waiters { get; set; }
    }
}
