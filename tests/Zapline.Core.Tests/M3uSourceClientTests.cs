using System.IO.Compression;
using System.Net;
using System.Text;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.M3u;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class M3uSourceClientTests
{
    private static Profile FileProfile(string path) =>
        new("p1", "Test", SourceKind.M3uFile, path, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);

    private static Profile UrlProfile() =>
        new("p1", "Test", SourceKind.M3uUrl, null, null, "UA/1", LiveFormat.Ts, 24);

    [Fact]
    public async Task File_EmitsCategoriesInOrder_ChannelsWithNumbers_AndSkipsVod()
    {
        using var dir = new TempDir();
        var path = M3uFixture.WriteFile(dir, M3uFixture.Generate(40, groups: 4, vodEvery: 10));
        var sink = new ListSink();

        var stats = await new M3uSourceClient(FileProfile(path), ProfileSecrets.None, new HttpClient())
            .SyncAsync(sink, null, CancellationToken.None);

        Assert.Equal(36, stats.Channels);
        Assert.Equal(4, stats.SkippedVod);
        Assert.Equal(4, stats.Categories);
        Assert.Equal(["UK| GROUP 0 ᴿᴬᵂ ⁶⁰ᶠᵖˢ", "UK| GROUP 1 ᴿᴬᵂ ⁶⁰ᶠᵖˢ"], sink.Categories.Take(2).Select(c => c.Name));
        Assert.Equal(Enumerable.Range(0, 36).Select(i => (long)i), sink.Channels.Select(c => c.Sort));
        Assert.All(sink.Channels, c => Assert.Null(c.Number));
        Assert.Equal(sink.Channels.Count, sink.Channels.Select(c => c.Key).Distinct().Count());
        Assert.StartsWith("http://prov.example:8080/live/{zl:u:0}/{zl:p:0}/", sink.Channels[0].Stream);
        Assert.All(sink.Channels, c => Assert.DoesNotContain("/user/pass/", c.Stream));
        Assert.Equal([new StreamCredential("user", "pass")], stats.StreamCredentials);
    }

    [Fact]
    public async Task MissingGroup_GoesToUncategorized_AndChnoBecomesNumber()
    {
        using var dir = new TempDir();
        var path = M3uFixture.WriteFile(dir, "#EXTM3U\n#EXTINF:-1 tvg-chno=\"7\",Seven\nhttp://h/7.ts\n");
        var sink = new ListSink();

        await new M3uSourceClient(FileProfile(path), ProfileSecrets.None, new HttpClient()).SyncAsync(sink, null, default);

        Assert.Equal("Uncategorized", Assert.Single(sink.Categories).Key);
        Assert.Equal(7, sink.Channels[0].Number);
    }

    [Fact]
    public async Task Url_Gzip_SendsUserAgent()
    {
        var gz = new MemoryStream();
        await using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            await z.WriteAsync(Encoding.UTF8.GetBytes(M3uFixture.Generate(5, groups: 1)));
        }

        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Bytes(gz.ToArray()));
        var sink = new ListSink();

        var stats = await new M3uSourceClient(UrlProfile(), new ProfileSecrets("http://p/get.php?u=1", null, null), new HttpClient(handler))
            .SyncAsync(sink, null, default);

        Assert.Equal(5, stats.Channels);
        Assert.Equal("UA/1", handler.Requests[0].Headers.UserAgent.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, SyncErrorKind.AuthFailed)]
    [InlineData(HttpStatusCode.Unauthorized, SyncErrorKind.AuthFailed)]
    [InlineData(HttpStatusCode.NotFound, SyncErrorKind.Unreachable)]
    public async Task Url_HttpErrors_AreClassified(HttpStatusCode code, SyncErrorKind kind)
    {
        var client = new M3uSourceClient(UrlProfile(), new ProfileSecrets("http://p/x", null, null),
            new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Status(code))));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.SyncAsync(new ListSink(), null, default));
        Assert.Equal(kind, ex.Kind);
    }

    [Fact]
    public async Task Html_IsInvalidFormat()
    {
        var client = new M3uSourceClient(UrlProfile(), new ProfileSecrets("http://p/x", null, null),
            new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Text("<html>nope</html>", "text/html"))));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.SyncAsync(new ListSink(), null, default));
        Assert.Equal(SyncErrorKind.InvalidFormat, ex.Kind);
    }

    [Fact]
    public async Task RealSizedFixture_IsParsedAsItStreams_NeverReadAheadOfTheConsumer()
    {
        // Deterministic (no process-wide heap measurement): count the bytes the parser has pulled from the body at the
        // moment each channel reaches the sink, and compare with how much of the file those channels account for.
        var bytes = Encoding.UTF8.GetBytes(M3uFixture.Generate(M3uFixture.RealChannelCount));
        var body = new CountingStream(bytes);
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
        var sink = new ProbeSink(body, bytes.Length / (double)M3uFixture.RealChannelCount);

        await new M3uSourceClient(UrlProfile(), new ProfileSecrets("http://p/x", null, null), new HttpClient(handler))
            .SyncAsync(sink, null, default);

        Assert.Equal(M3uFixture.RealChannelCount, sink.Channels);
        Assert.True(bytes.Length > 3_000_000, "the fixture is several MB, far above the 1 MB bounds");
        Assert.InRange(sink.BytesAtFirstChannel, 1, 1_000_000); // the first channel is delivered long before the file is read
        Assert.True(sink.MaxReadAhead <= 1_000_000, $"parser read {sink.MaxReadAhead} bytes ahead of the channels delivered");
    }

    /// <summary>A body that counts what was read from it.</summary>
    private sealed class CountingStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = _inner.Read(buffer.Span);
            BytesRead += n;
            return ValueTask.FromResult(n);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ProbeSink(CountingStream body, double averageBytesPerChannel) : ISyncSink
    {
        public int Channels { get; private set; }

        public long BytesAtFirstChannel { get; private set; }

        public double MaxReadAhead { get; private set; }

        public ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct)
        {
            Channels++;
            if (Channels == 1)
            {
                BytesAtFirstChannel = body.BytesRead;
            }

            MaxReadAhead = Math.Max(MaxReadAhead, body.BytesRead - Channels * averageBytesPerChannel);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task EmptyM3uUrl_IsInvalidFormat()
    {
        var client = new M3uSourceClient(UrlProfile(), ProfileSecrets.None, new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Text(""))));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.SyncAsync(new ListSink(), null, default));
        Assert.Equal(SyncErrorKind.InvalidFormat, ex.Kind);
    }

    [Fact]
    public async Task TruncatedGzip_IsInvalidFormat()
    {
        var gz = new MemoryStream();
        await using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            await z.WriteAsync(Encoding.UTF8.GetBytes(M3uFixture.Generate(2000, groups: 3)));
        }

        var cut = gz.ToArray()[..(int)(gz.Length / 2)];
        var client = new M3uSourceClient(UrlProfile(), new ProfileSecrets("http://p/x", null, null),
            new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Bytes(cut))));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.SyncAsync(new ListSink(), null, default));
        Assert.Equal(SyncErrorKind.InvalidFormat, ex.Kind);
    }

    [Fact]
    public async Task MidStreamIoFailure_IsUnreachable()
    {
        var body = new DroppingStream("#EXTM3U\n#EXTINF:-1,A\nhttp://h/a.ts\n");
        var client = new M3uSourceClient(UrlProfile(), new ProfileSecrets("http://p/x", null, null),
            new HttpClient(new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.SyncAsync(new ListSink(), null, default));
        Assert.Equal(SyncErrorKind.Unreachable, ex.Kind);
    }

    [Fact]
    public async Task FailureWhileOpening_DisposesTheResponseStream()
    {
        var body = new DroppingStream("");
        var client = new M3uSourceClient(UrlProfile(), new ProfileSecrets("http://p/x", null, null),
            new HttpClient(new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) })));

        await Assert.ThrowsAsync<SourceException>(() => client.SyncAsync(new ListSink(), null, default));

        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task LogoAndReferrer_AreTokenizedToo()
    {
        using var dir = new TempDir();
        var path = M3uFixture.WriteFile(dir, "#EXTM3U\n#EXTVLCOPT:http-referrer=http://r/?username=alice&password=s3cret\n"
            + "#EXTINF:-1 tvg-logo=\"http://l/logo.png?password=s3cret\",A\nhttp://h/live/alice/s3cret/1.ts\n");
        var sink = new ListSink();

        await new M3uSourceClient(FileProfile(path), ProfileSecrets.None, new HttpClient()).SyncAsync(sink, null, default);

        var c = Assert.Single(sink.Channels);
        Assert.Equal("http://l/logo.png?password={zl:p:0}", c.Logo);
        Assert.Equal("http://r/?username={zl:u:0}&password={zl:p:0}", c.Referrer);
    }

    private sealed class DroppingStream(string text) : Stream
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);
        private int _pos;

        public bool Disposed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _bytes.Length)
            {
                throw new IOException("connection reset");
            }

            var n = Math.Min(count, _bytes.Length - _pos);
            Array.Copy(_bytes, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var tmp = new byte[buffer.Length];
            var n = Read(tmp, 0, tmp.Length);
            tmp.AsSpan(0, n).CopyTo(buffer.Span);
            return ValueTask.FromResult(n);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Movies_AreFiledWhenAsked_WithKindAndTokenizedUrls()
    {
        using var dir = new TempDir();
        var path = M3uFixture.WriteFile(dir, M3uFixture.Generate(40, groups: 4, vodEvery: 10)
            + "#EXTINF:-1 group-title=\"Films\",Heat (1995)\nhttp://prov.example:8080/movie/user/pass/7.mkv\n");
        var sink = new ListSink();

        var stats = await new M3uSourceClient(FileProfile(path), ProfileSecrets.None, new HttpClient(), movies: true)
            .SyncAsync(sink, null, CancellationToken.None);

        Assert.Equal((36, 5, 0), (stats.Channels, stats.Movies, stats.SkippedVod));
        Assert.Equal(4, stats.Categories); // live categories only
        Assert.All(sink.Movies, m => Assert.StartsWith("http://prov.example:8080/movie/{zl:u:0}/{zl:p:0}/", m.Stream));
        var heat = sink.Movies.Single(m => m.Name == "Heat (1995)");
        Assert.Equal(("Films", 1995, "mkv", 4L), (heat.CategoryKey, heat.Year, heat.ContainerExt, heat.Sort));
        Assert.Contains(sink.Categories, c => c is { Key: "Films", Kind: ItemKind.Movie });
        Assert.Equal(sink.Movies.Count, sink.Movies.Select(m => m.Key).Distinct().Count());
    }
}
