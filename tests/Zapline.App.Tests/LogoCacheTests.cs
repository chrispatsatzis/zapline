using System.IO.Compression;
using System.Net;
using Avalonia.Headless.XUnit;
using Zapline.App.Services;

namespace Zapline.App.Tests;

public sealed class LogoCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zapline-logo-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [AvaloniaFact]
    public async Task MemoryThenDisk_AvoidHttp()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Image());
        using (var cache = new LogoCache(new HttpClient(handler), _dir))
        {
            Assert.NotNull(await cache.GetAsync("http://l/a.png", default));
            Assert.NotNull(await cache.GetAsync("http://l/a.png", default));
        }

        using var fresh = new LogoCache(new HttpClient(handler), _dir);
        Assert.NotNull(await fresh.GetAsync("http://l/a.png", default));
        Assert.Single(handler.Urls);
    }

    [AvaloniaFact]
    public async Task Failure_IsNegativeCached()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var cache = new LogoCache(new HttpClient(handler), _dir);

        Assert.Null(await cache.GetAsync("http://l/missing.png", default));
        Assert.Null(await cache.GetAsync("http://l/missing.png", default));
        Assert.Single(handler.Urls);
    }

    [AvaloniaFact]
    public async Task NotAnImage_IsNegativeCached()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html/>") });
        using var cache = new LogoCache(new HttpClient(handler), _dir);

        Assert.Null(await cache.GetAsync("http://l/html.png", default));
        Assert.False(Directory.EnumerateFiles(_dir).Any());
    }

    [AvaloniaFact]
    public async Task Lifo_NewestPendingServedFirst()
    {
        var gate = new TaskCompletionSource();
        var handler = new FakeHttpHandler(async (r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath == "/first.png")
            {
                await gate.Task;
            }

            return FakeHttpHandler.Image();
        });
        using var cache = new LogoCache(new HttpClient(handler), _dir, maxConcurrency: 1);

        var first = cache.GetAsync("http://l/first.png", default);
        await WaitUntil(() => handler.Urls.Count == 1);
        var a = cache.GetAsync("http://l/a.png", default);
        var b = cache.GetAsync("http://l/b.png", default);
        var c = cache.GetAsync("http://l/c.png", default);
        gate.SetResult();
        await Task.WhenAll(first, a, b, c);

        Assert.Equal(["http://l/first.png", "http://l/c.png", "http://l/b.png", "http://l/a.png"], handler.Urls);
    }

    [AvaloniaFact]
    public async Task CancelledBeforeStart_IsNeverFetched()
    {
        var gate = new TaskCompletionSource();
        var handler = new FakeHttpHandler(async (r, ct) =>
        {
            await gate.Task;
            return FakeHttpHandler.Image();
        });
        using var cache = new LogoCache(new HttpClient(handler), _dir, maxConcurrency: 1);
        var first = cache.GetAsync("http://l/first.png", default);
        await WaitUntil(() => handler.Urls.Count == 1);
        using var cts = new CancellationTokenSource();

        var doomed = cache.GetAsync("http://l/doomed.png", cts.Token);
        cts.Cancel();
        gate.SetResult();
        await first;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => doomed);
        await Task.Delay(100);
        Assert.DoesNotContain("http://l/doomed.png", handler.Urls);
    }

    [AvaloniaFact]
    public async Task TrimDisk_EvictsLeastRecentlyUsed()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Image());
        using var cache = new LogoCache(new HttpClient(handler), _dir, diskCapBytes: FakeHttpHandler.Png.Length * 2);
        foreach (var name in new[] { "a", "b", "c" })
        {
            await cache.GetAsync($"http://l/{name}.png", default);
        }

        var files = Directory.GetFiles(_dir).OrderBy(File.GetLastAccessTimeUtc).ToArray();
        File.SetLastAccessTimeUtc(files[0], DateTime.UtcNow.AddDays(-2));
        File.SetLastAccessTimeUtc(files[1], DateTime.UtcNow.AddDays(-1));

        cache.TrimDisk();

        var left = Directory.GetFiles(_dir);
        Assert.Equal(2, left.Length);
        Assert.DoesNotContain(files[0], left);
    }

    [AvaloniaFact]
    public async Task TheDiskCap_IsEnforcedWhileRunning_NotOnlyAtStartUp()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Image());
        using var cache = new LogoCache(new HttpClient(handler), _dir, diskCapBytes: FakeHttpHandler.Png.Length * 2) { AutoTrimEveryBytes = 1 };
        foreach (var name in new[] { "a", "b", "c", "d", "e" })
        {
            await cache.GetAsync($"http://l/{name}.png", default);
        }

        await TestCatalog.Until(() => Directory.GetFiles(_dir, "*.img").Length < 5);
    }

    [AvaloniaFact]
    public async Task GarbageCachedFile_IsDeletedAndRefetched()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Image());
        using (var cache = new LogoCache(new HttpClient(handler), _dir))
        {
            Assert.NotNull(await cache.GetAsync("http://l/a.png", default));
        }

        var file = Directory.GetFiles(_dir, "*.img").Single();
        await File.WriteAllBytesAsync(file, FakeHttpHandler.Png[..20]); // truncated PNG

        using var fresh = new LogoCache(new HttpClient(handler), _dir);
        Assert.NotNull(await fresh.GetAsync("http://l/a.png", default));
        Assert.Equal(2, handler.Urls.Count);
        Assert.Equal(FakeHttpHandler.Png.Length, new FileInfo(Directory.GetFiles(_dir, "*.img").Single()).Length);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [AvaloniaFact]
    public async Task ChunkedOversizeBody_WithoutContentLength_IsRejected()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessPngStream()),
        });
        using var cache = new LogoCache(new HttpClient(handler), _dir);

        Assert.Null(await cache.GetAsync("http://l/huge.png", default));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [AvaloniaFact]
    public async Task HugeDimensions_AreRejected()
    {
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TallPng(1, 5000)) });
        using var cache = new LogoCache(new HttpClient(handler), _dir);

        Assert.Null(await cache.GetAsync("http://l/tall.png", default));
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [AvaloniaFact]
    public async Task ServerError_IsNegativeCachedOnlyForFiveMinutes_NotFoundForSession()
    {
        var clock = new ManualClock();
        var handler = new FakeHttpHandler(r => new HttpResponseMessage(r.RequestUri!.AbsolutePath == "/gone.png" ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable));
        using var cache = new LogoCache(new HttpClient(handler), _dir) { Time = clock };

        Assert.Null(await cache.GetAsync("http://l/flaky.png", default));
        Assert.Null(await cache.GetAsync("http://l/gone.png", default));
        Assert.Null(await cache.GetAsync("http://l/flaky.png", default));
        Assert.Equal(2, handler.Urls.Count);

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(await cache.GetAsync("http://l/flaky.png", default));
        Assert.Null(await cache.GetAsync("http://l/gone.png", default));
        Assert.Equal(3, handler.Urls.Count);
    }

    [AvaloniaTheory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Forbidden_AndRateLimited_AreTransient_NotNegativeCachedForTheSession(HttpStatusCode status)
    {
        var clock = new ManualClock();
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(status));
        using var cache = new LogoCache(new HttpClient(handler), _dir) { Time = clock };

        Assert.Null(await cache.GetAsync("http://l/a.png", default));
        Assert.Null(await cache.GetAsync("http://l/a.png", default));
        Assert.Single(handler.Urls); // within five minutes: not asked again

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(await cache.GetAsync("http://l/a.png", default));
        Assert.Equal(2, handler.Urls.Count); // after that it is retried
    }

    [AvaloniaFact]
    public async Task AfterDispose_GetAsyncReturnsNullWithoutFetching()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Image());
        var cache = new LogoCache(new HttpClient(handler), _dir);
        cache.Dispose();

        Assert.Null(await cache.GetAsync("http://l/a.png", default));
        Assert.Empty(handler.Urls);
    }

    [AvaloniaFact]
    public void TrimDisk_RemovesStaleTempFilesButKeepsFreshOnes()
    {
        using var cache = new LogoCache(new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Image())), _dir);
        var stale = Path.Combine(_dir, "x.img.aaaa.tmp");
        var fresh = Path.Combine(_dir, "y.img.bbbb.tmp");
        File.WriteAllText(stale, "x");
        File.WriteAllText(fresh, "y");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        cache.TrimDisk();

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>A valid PNG signature and header followed by bytes forever, with no known length.</summary>
    private sealed class EndlessPngStream : Stream
    {
        private long _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                buffer[offset + i] = _pos < FakeHttpHandler.Png.Length ? FakeHttpHandler.Png[_pos] : (byte)0;
                _pos++;
            }

            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Be(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

    private static byte[] TallPng(int width, int height)
    {
        static uint Crc(byte[] data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
                }
            }

            return ~crc;
        }

        static void Chunk(Stream o, string type, byte[] data)
        {
            var typed = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            o.Write(Be((uint)data.Length));
            o.Write(typed);
            o.Write(Be(Crc(typed)));
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new List<byte>();
        ihdr.AddRange(Be((uint)width));
        ihdr.AddRange(Be((uint)height));
        ihdr.AddRange([8, 0, 0, 0, 0]); // 8-bit grayscale
        Chunk(ms, "IHDR", [.. ihdr]);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, true))
        {
            z.Write(new byte[(width + 1) * height]);
        }

        Chunk(ms, "IDAT", raw.ToArray());
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }
}
