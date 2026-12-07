using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class XtreamClientTests
{
    private static XtreamClient Client(Func<HttpRequestMessage, HttpResponseMessage> route, XtreamTimeouts? t = null) =>
        new(new HttpClient(new FakeHttpHandler(route)), XtreamFixture.Server, "alice", "s3cret", "UA/1", t,
            TimeProvider.System);

    [Fact]
    public async Task Login_ReturnsAccount_PrefersM3u8()
    {
        var account = await Client(_ => XtreamFixture.Json(XtreamFixture.Auth())).AuthenticateAsync(default);

        Assert.Equal("Active", account.Status);
        Assert.Equal(2, account.MaxConnections);
        Assert.Equal(1, account.ActiveConnections);
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), account.ExpiresAt);
        Assert.Equal(LiveFormat.M3u8, account.PreferredFormat);
    }

    [Fact]
    public async Task Login_TsOnly_PrefersTs_NullExpiryIsUnlimited()
    {
        var account = await Client(_ => XtreamFixture.Json(XtreamFixture.Auth(exp: null, formats: "[\"ts\"]")))
            .AuthenticateAsync(default);

        Assert.Equal(LiveFormat.Ts, account.PreferredFormat);
        Assert.Null(account.ExpiresAt);
    }

    [Fact]
    public async Task Login_SendsCredentialsAndUserAgent()
    {
        HttpRequestMessage? seen = null;
        await Client(r =>
        {
            seen = r;
            return XtreamFixture.Json(XtreamFixture.Auth());
        }).AuthenticateAsync(default);

        Assert.Equal("/player_api.php", seen!.RequestUri!.AbsolutePath);
        Assert.Equal("alice", XtreamFixture.Query(seen, "username"));
        Assert.Equal("s3cret", XtreamFixture.Query(seen, "password"));
        Assert.Equal("UA/1", seen.Headers.UserAgent.ToString());
    }

    [Theory]
    [InlineData("0", "Active", "1893456000", SyncErrorKind.AuthFailed, "Wrong username or password.")]
    [InlineData("1", "Banned", "1893456000", SyncErrorKind.AccountExpired, "Account status: Banned.")]
    [InlineData("1", "Active", "1735689600", SyncErrorKind.AccountExpired, "Subscription expired on 1 Jan 2025.")]
    public async Task Login_Failures_AreClassified(string auth, string status, string exp, SyncErrorKind kind, string message)
    {
        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            Client(_ => XtreamFixture.Json(XtreamFixture.Auth(auth, status, exp))).AuthenticateAsync(default));

        Assert.Equal(kind, ex.Kind);
        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public async Task Login_UserInfoMissing_IsAuthFailed()
    {
        // Many panels answer bad credentials with {"user_info":{"auth":0}} or just [] .
        var ex = await Assert.ThrowsAsync<SourceException>(() => Client(_ => XtreamFixture.Json("[]")).AuthenticateAsync(default));
        Assert.Equal(SyncErrorKind.AuthFailed, ex.Kind);
    }

    [Fact]
    public async Task Login_Html_IsUnreachable()
    {
        var ex = await Assert.ThrowsAsync<SourceException>(() => Client(_ => XtreamFixture.Html()).AuthenticateAsync(default));
        Assert.Equal((SyncErrorKind.Unreachable, "Server not reachable."), (ex.Kind, ex.Message));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, SyncErrorKind.Unreachable)]
    [InlineData(HttpStatusCode.BadGateway, SyncErrorKind.Unreachable)]
    [InlineData(HttpStatusCode.Forbidden, SyncErrorKind.AuthFailed)]
    public async Task Login_HttpErrors(HttpStatusCode code, SyncErrorKind kind)
    {
        var ex = await Assert.ThrowsAsync<SourceException>(() => Client(_ => FakeHttpHandler.Status(code)).AuthenticateAsync(default));
        Assert.Equal(kind, ex.Kind);
    }

    [Fact]
    public async Task Login_ConnectionFailure_IsUnreachable()
    {
        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            Client(_ => throw new HttpRequestException("No such host is known.")).AuthenticateAsync(default));
        Assert.Equal((SyncErrorKind.Unreachable, "Server not reachable."), (ex.Kind, ex.Message));
    }

    [Fact]
    public async Task Login_SlowServer_IsTimeout()
    {
        var client = new XtreamClient(new HttpClient(new SlowHandler()), XtreamFixture.Server, "a", "b", "UA",
            new XtreamTimeouts(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)), TimeProvider.System);

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.AuthenticateAsync(default));
        Assert.Equal(SyncErrorKind.Timeout, ex.Kind);
    }

    [Fact]
    public async Task Categories_TolerateMixedTypes_AndSkipGarbage()
    {
        var cats = await Client(_ => XtreamFixture.Json(XtreamFixture.Categories)).GetLiveCategoriesAsync(default);

        Assert.Equal([("1", "UK | NEWS"), ("2", "UK | SPORT"), ("3", "Category 3")], cats.Select(c => (c.Id, c.Name)));
    }

    [Fact]
    public async Task Streams_ToleratesQuirks_SkipsAndCounts()
    {
        var items = new List<XtreamItem>();
        var skipped = await Client(_ => XtreamFixture.Json(XtreamFixture.Streams()))
            .ReadLiveStreamsAsync(null, s =>
            {
                items.Add(s);
                return ValueTask.CompletedTask;
            }, default);

        Assert.Equal(1, skipped); // the item with stream_id null
        Assert.Equal(["101", "102", "201", "202", "301", "302", "303"], items.Select(i => i.Id));
        Assert.Equal(2, items[1].Number);
        Assert.Null(items[2].Number);
        Assert.Null(items[2].CategoryId);
        Assert.Equal(["2", "3"], items[2].CategoryIds);
        Assert.Equal("Stream 202", items[3].Name);
        Assert.Null(items[1].Logo);
        Assert.Null(items[1].EpgId);
        Assert.Equal(8, items[6].Number);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("false")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task Streams_NonArrayBody_IsEmpty(string body)
    {
        var count = 0;
        await Client(_ => XtreamFixture.Json(body)).ReadLiveStreamsAsync(null, _ =>
        {
            count++;
            return ValueTask.CompletedTask;
        }, default);
        Assert.Equal(0, count);
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return XtreamFixture.Json(XtreamFixture.Auth());
        }
    }

    private sealed class BrokenBody(Exception error) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new ThrowingStream(error));
    }

    private sealed class ThrowingStream(Exception error) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw error;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw error;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static TheoryData<Exception> BodyErrors => new()
    {
        new IOException("connection reset"),
        new HttpRequestException("The response ended prematurely."),
        new HttpIOException(HttpRequestError.ResponseEnded, "premature end"),
    };

    [Theory]
    [MemberData(nameof(BodyErrors))]
    public async Task BodyReadFailure_IsSourceException_Unreachable(Exception error)
    {
        HttpResponseMessage Broken(HttpRequestMessage _) => new(HttpStatusCode.OK) { Content = new BrokenBody(error) };

        var streams = await Assert.ThrowsAsync<SourceException>(() =>
            Client(Broken).ReadLiveStreamsAsync(null, _ => ValueTask.CompletedTask, default));
        var login = await Assert.ThrowsAsync<SourceException>(() => Client(Broken).AuthenticateAsync(default));
        var cats = await Assert.ThrowsAsync<SourceException>(() => Client(Broken).GetLiveCategoriesAsync(default));

        Assert.All([streams, login, cats], e => Assert.Equal(SyncErrorKind.Unreachable, e.Kind));
    }

    [Fact]
    public async Task Streams_BrokenJson_IsSourceException()
    {
        var body = XtreamFixture.Streams();
        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            Client(_ => XtreamFixture.Truncated(body, body.Length / 2)).ReadLiveStreamsAsync(null, _ => ValueTask.CompletedTask, default));
        Assert.Equal(SyncErrorKind.Unreachable, ex.Kind);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("253402300800")]
    [InlineData("4102444800000")]
    public async Task Login_OutOfRangeExpiry_MeansNoExpiry(string exp)
    {
        var account = await Client(_ => XtreamFixture.Json(XtreamFixture.Auth(exp: exp))).AuthenticateAsync(default);
        Assert.Null(account.ExpiresAt);
    }
}
