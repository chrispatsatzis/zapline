using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.M3u;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>
/// Part A of the M2 extras: the user's provider sends the bulk list slowly and breaks it off, so the sync must keep
/// what arrived, try the account's M3U export, then fetch the missing categories in parallel (modestly), retrying and
/// backing off, with progress that never freezes. Everything here is a fake server: nothing contacts a provider.
/// </summary>
public sealed class XtreamResilientSyncTests
{
    internal static readonly XtreamTimeouts Timeouts =
        new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5));

    internal static readonly XtreamSyncOptions Fast =
        new(4, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200),
            BreakerPause: TimeSpan.FromMilliseconds(20), RetryPassPause: TimeSpan.FromMilliseconds(10),
            StreamWorkersAfter: TimeSpan.FromHours(1)); // these tests are about the bulk list and what follows it: no early workers on a slow machine

    internal static readonly ProfileSecrets Secrets = new(null, "alice", "s3cret");

    internal static Profile ProfileFor(LiveFormat format = LiveFormat.Ts) =>
        new("p", "Xt", SourceKind.Xtream, null, XtreamFixture.Server, "UA/1", format, 24);

    internal static Task<HttpResponseMessage> Json(string body) => Task.FromResult(XtreamFixture.Json(body));

    internal static Task<HttpResponseMessage> Status(HttpStatusCode code) => Task.FromResult(FakeHttpHandler.Status(code));

    internal static Task<HttpResponseMessage> Text(string body) => Task.FromResult(FakeHttpHandler.Text(body));

    internal static AsyncFakeHandler Handler(
        int categories,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> bulk,
        Func<string, CancellationToken, Task<HttpResponseMessage>>? category = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? export = null,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? categoryList = null) =>
        new((r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath == "/get.php")
            {
                return export is null ? Status(HttpStatusCode.NotFound) : export(r, ct);
            }

            return XtreamFixture.Action(r) switch
            {
                "" => Json(XtreamFixture.Auth()),
                "get_live_categories" => categoryList is null ? Json(Catalog.Categories(categories)) : categoryList(r, ct),
                "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id =>
                    category is null ? Json(Catalog.CategoryBody(id, 5)) : category(id, ct),
                "get_live_streams" => bulk(r, ct),
                _ => Status(HttpStatusCode.NotFound),
            };
        });

    internal static XtreamSourceClient Client(HttpMessageHandler h, XtreamSyncOptions? options = null,
        XtreamTimeouts? timeouts = null, LiveFormat format = LiveFormat.Ts, TimeProvider? time = null) =>
        new(ProfileFor(format), Secrets, new HttpClient(h), timeouts ?? Timeouts, options ?? Fast, time);

    internal sealed class Reports : IProgress<SyncProgress>
    {
        private readonly object _gate = new();
        private readonly List<SyncProgress> _list = [];

        public List<SyncProgress> All
        {
            get
            {
                lock (_gate)
                {
                    return [.. _list];
                }
            }
        }

        public void Report(SyncProgress value)
        {
            lock (_gate)
            {
                _list.Add(value);
            }
        }
    }

    private static string TruncateInside(string body, string marker) =>
        body[..(body.IndexOf(marker, StringComparison.Ordinal) + marker.Length + 6)];

    // ----- parallel per-category fallback ---------------------------------------------------------------------

    [Fact]
    public async Task ParallelFallback_RunsFourAtOnce_AndNeverMore()
    {
        // The first four requests only answer once all four are in flight at the same time: fetching one by one would
        // wait for ever (the guard turns that into a failure), and a fifth in flight would break the limit.
        var arrived = 0;
        var four = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Handler(16, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            if (Interlocked.Increment(ref arrived) == 4)
            {
                four.TrySetResult();
            }

            await four.Task.WaitAsync(ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 2));
        });
        var sink = new ListSink();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // a failure guard, not an expectation

        var stats = await Client(h).SyncAsync(sink, null, guard.Token);

        Assert.Equal(32, stats.Channels);
        Assert.Equal(4, h.MaxConcurrent);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ConcurrencyOption_IsHonoured(int limit)
    {
        var h = Handler(10, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            await Task.Delay(40, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 1));
        });

        await Client(h, Fast with { Concurrency = limit }).SyncAsync(new ListSink(), null, default);

        Assert.Equal(limit, h.MaxConcurrent);
    }

    [Fact]
    public async Task ParallelFallback_OrdersByCategoryAndPosition_EvenWhenEarlyCategoriesAreSlowest()
    {
        var h = Handler(8, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            await Task.Delay((9 - int.Parse(id, CultureInfo.InvariantCulture)) * 25, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 3));
        });
        var sink = new ListSink();

        await Client(h).SyncAsync(sink, null, default);

        // Written as each category finishes (the slow early ones last), ordered by the sort key the provider's order gives.
        var expected = Enumerable.Range(1, 8).SelectMany(c => Enumerable.Range(1, 3).Select(i => (c * 1000 + i).ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(expected, sink.Channels.OrderBy(c => c.Sort).Select(c => c.Key));
        Assert.Equal(24, sink.Channels.Select(c => c.Sort).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 8).Select(i => i.ToString(CultureInfo.InvariantCulture)), sink.Categories.Select(c => c.Key));
    }

    [Fact]
    public async Task FailedCategory_IsRetriedOnce_ThenSkipped()
    {
        var firstTryOf3 = 0;
        var h = Handler(6, (_, _) => Status(HttpStatusCode.InternalServerError), (id, _) => id switch
        {
            "3" when Interlocked.Increment(ref firstTryOf3) == 1 => Status(HttpStatusCode.ServiceUnavailable),
            "5" => Status(HttpStatusCode.ServiceUnavailable),
            _ => Json(Catalog.CategoryBody(id, 2)),
        });
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(2, h.CategoryRequests.Count(c => c == "3"));
        Assert.Equal(4, h.CategoryRequests.Count(c => c == "5")); // two attempts, then two more in the last pass
        Assert.Equal(["5"], stats.FailedCategories);
        Assert.Equal(1, h.CategoryRequests.Count(c => c == "1"));
        Assert.Equal(10, stats.Channels); // five categories of two; the dead one is skipped
        Assert.Contains(sink.Channels, c => c.Key == "3001");
        Assert.DoesNotContain(sink.Channels, c => c.CategoryKey == "5");
    }

    [Fact]
    public async Task TwoConsecutiveFailures_HalveConcurrency_NeverBelowOne()
    {
        var calls = 0;
        var h = Handler(8, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            if (Interlocked.Increment(ref calls) <= 4)
            {
                await Task.Delay(40, ct);
                return FakeHttpHandler.Status(HttpStatusCode.TooManyRequests);
            }

            await Task.Delay(10, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 2));
        });
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        var categoryStarts = h.Started.Where(s => s.Url.Query.Contains("category_id=", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, categoryStarts.Take(4).Max(s => s.InFlight)); // the first wave ran at full width
        Assert.All(categoryStarts.Skip(4), s => Assert.InRange(s.InFlight, 1, 2)); // then halved (4 to 2, 2 to 1), and 1 is the floor
        Assert.Contains(categoryStarts.Skip(4), s => s.InFlight == 1);
        Assert.Equal(16, stats.Channels); // every category recovered through its retry
    }

    [Fact]
    public async Task CategoryAuthFailure_StopsEverything_AndPropagates()
    {
        var h = Handler(10, (_, _) => Status(HttpStatusCode.InternalServerError), (_, _) => Status(HttpStatusCode.Unauthorized));

        var ex = await Assert.ThrowsAsync<SourceException>(() => Client(h).SyncAsync(new ListSink(), null, default));

        Assert.Equal(SyncErrorKind.AuthFailed, ex.Kind);
    }

    [Fact]
    public async Task EverythingFailing_IsAnError_NotAnEmptySuccess()
    {
        var h = Handler(4, (_, _) => Status(HttpStatusCode.InternalServerError), (_, _) => Status(HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<SourceException>(() => Client(h).SyncAsync(new ListSink(), null, default));

        Assert.Equal(SyncErrorKind.Unreachable, ex.Kind);
    }

    [Fact]
    public async Task Cancelling_StopsTheParallelPass()
    {
        using var cts = new CancellationTokenSource();
        var h = Handler(40, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            await Task.Delay(100, ct);
            if (id == "3")
            {
                await cts.CancelAsync();
            }

            return XtreamFixture.Json(Catalog.CategoryBody(id, 1));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(h).SyncAsync(new ListSink(), null, cts.Token));

        Assert.True(h.CategoryRequests.Count() < 20);
    }

    // ----- partial bulk results -------------------------------------------------------------------------------

    [Fact]
    public async Task BrokenBulk_KeepsTheChannelsAlreadyReceived_AndFetchesOnlyTheIncompleteCategories()
    {
        var bulk = TruncateInside(Catalog.Grouped(6, 5), "\"stream_id\":3003");
        var h = Handler(6, (_, _) => Json(bulk));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        // Categories 1 and 2 arrived whole. 3 was being streamed when the body broke; 4-6 never arrived.
        Assert.Equal(["3", "4", "5", "6"], h.CategoryRequests.Order());
        Assert.Equal(30, stats.Channels);
        Assert.Equal(30, sink.Channels.Select(c => c.Key).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 6).SelectMany(c => Enumerable.Range(1, 5).Select(i => (c * 1000 + i).ToString(CultureInfo.InvariantCulture))),
            sink.Channels.OrderBy(c => c.Sort).Select(c => c.Key));
    }

    [Fact]
    public async Task BrokenBulk_WhenTheListIsNotGroupedByCategory_AllCategoriesAreFetched()
    {
        var bulk = TruncateInside(Catalog.Interleaved(4, 5), "\"stream_id\":3002");
        var h = Handler(4, (_, _) => Json(bulk), (id, _) => Json(Catalog.CategoryBody(id, 5)));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(["1", "2", "3", "4"], h.CategoryRequests.Order());
        Assert.Equal(20, stats.Channels);
        Assert.Equal(20, sink.Channels.Select(c => c.Key).Distinct().Count());
    }

    [Fact]
    public async Task WholeBulk_NeedsNeitherTheExportNorTheCategories()
    {
        var h = Handler(6, (_, _) => Json(Catalog.Grouped(6, 5)));

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.Equal(30, stats.Channels);
        Assert.Empty(h.CategoryRequests);
        Assert.Equal(0, h.Count(u => u.AbsolutePath == "/get.php"));
    }

    // ----- get.php --------------------------------------------------------------------------------------------

    private static AsyncFakeHandler BrokenBulkWithExport(string? exportBody, int categories = 6, bool html = false) =>
        Handler(categories, (_, _) => Json(TruncateInside(Catalog.Grouped(6, 5), "\"stream_id\":3003")),
            export: (_, _) => html ? Task.FromResult(XtreamFixture.Html()) : Text(exportBody ?? ""));

    [Fact]
    public async Task BrokenBulk_TriesTheM3uExport_AndNeedsNoCategoryCalls()
    {
        var h = BrokenBulkWithExport(Catalog.M3uExport(6, 5));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(30, stats.Channels);
        Assert.Empty(h.CategoryRequests);
        var request = h.Started.Single(s => s.Url.AbsolutePath == "/get.php").Url;
        Assert.Contains("type=m3u_plus", request.Query, StringComparison.Ordinal);
        Assert.Contains("output=ts", request.Query, StringComparison.Ordinal);
        var ch = sink.Channels.Single(c => c.Key == "3002");
        Assert.Equal(("3", "3002", "Channel 3002", "e3002"), (ch.CategoryKey, ch.Stream, ch.Name, ch.EpgId));
        Assert.Equal(30, sink.Channels.Select(c => c.Key).Distinct().Count());
        Assert.Equal(Enumerable.Range(0, 30).Select(i => (long)i), sink.Channels.Select(c => c.Sort));
    }

    [Fact]
    public async Task M3uExport_NeverPutsTheAccountInTheCatalog()
    {
        var h = BrokenBulkWithExport(Catalog.M3uExport(6, 5));
        var sink = new ListSink();

        await Client(h).SyncAsync(sink, null, default);

        var stored = JsonSerializer.Serialize(sink.Channels) + JsonSerializer.Serialize(sink.Categories);
        Assert.DoesNotContain("s3cret", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", stored, StringComparison.Ordinal);
        Assert.DoesNotContain("/live/", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task M3uExport_AsksForTheProfilesFormat()
    {
        var h = BrokenBulkWithExport(Catalog.M3uExport(6, 5, "m3u8"));

        await Client(h, format: LiveFormat.M3u8).SyncAsync(new ListSink(), null, default);

        Assert.Contains("output=m3u8", h.Started.Single(s => s.Url.AbsolutePath == "/get.php").Url.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task M3uExport_MapsCategoriesByName_UsesNameKeysForTheRest_AndSkipsVod()
    {
        const string export = """
            #EXTM3U
            #EXTINF:-1 tvg-id="a" group-title="Cat 2",Alpha
            http://xt.example:8080/alice/s3cret/9001
            #EXTINF:-1 group-title="Weird Group",Beta
            http://xt.example:8080/live/alice/s3cret/9002.ts
            #EXTINF:-1 group-title="Cat 2",A Film
            http://xt.example:8080/movie/alice/s3cret/55.mp4
            #EXTINF:-1,No group
            http://xt.example:8080/live/alice/s3cret/9003.ts
            #EXTINF:-1 group-title="Cat 1",Not a stream path
            http://xt.example:8080/somewhere/else
            """;
        var h = Handler(2, (_, _) => Status(HttpStatusCode.InternalServerError), export: (_, _) => Text(export));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Empty(h.CategoryRequests);
        Assert.Equal(["9001", "9002", "9003"], sink.Channels.Select(c => c.Key));
        Assert.Equal(["2", "g:Weird Group", XtreamSourceClient.UncategorizedKey], sink.Channels.Select(c => c.CategoryKey));
        Assert.Equal(["1", "2", "g:Weird Group", XtreamSourceClient.UncategorizedKey], sink.Categories.Select(c => c.Key));
        Assert.Equal("Weird Group", sink.Categories.Single(c => c.Key == "g:Weird Group").Name);
        Assert.Equal(3, stats.Channels);
    }

    [Fact]
    public async Task M3uExport_IsRejectedWhenItEndsMidEntry()
    {
        var h = BrokenBulkWithExport(Catalog.M3uExport(6, 5, cleanEnd: false));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(["3", "4", "5", "6"], h.CategoryRequests.Order());
        Assert.Equal(30, stats.Channels);
        Assert.DoesNotContain(sink.Channels, c => c.Name == "Cut off here");
    }

    [Fact]
    public async Task M3uExport_IsRejectedWhenItHasFewerChannelsThanTheBrokenBulkAlreadyDelivered()
    {
        var h = BrokenBulkWithExport(Catalog.M3uExport(1, 5));

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.Equal(["3", "4", "5", "6"], h.CategoryRequests.Order());
        Assert.Equal(30, stats.Channels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task M3uExport_IsRejectedWhenItIsNotAPlaylist(bool html)
    {
        var h = BrokenBulkWithExport(html ? null : "{\"user_info\":{}}", html: html);

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.Equal(["3", "4", "5", "6"], h.CategoryRequests.Order());
        Assert.Equal(30, stats.Channels);
    }

    [Fact]
    public async Task M3uExport_IsRejectedWhenTheConnectionBreaksOff()
    {
        var h = Handler(6, (_, _) => Json(TruncateInside(Catalog.Grouped(6, 5), "\"stream_id\":3003")),
            export: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BreakingStream(Encoding.UTF8.GetBytes(Catalog.M3uExport(6, 5))[..4000])),
            }));

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.Equal(["3", "4", "5", "6"], h.CategoryRequests.Order());
        Assert.Equal(30, stats.Channels);
    }

    private sealed class BreakingStream(byte[] data) : Stream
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

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos >= data.Length)
            {
                throw new IOException("connection reset");
            }

            var n = Math.Min(buffer.Length, data.Length - _pos);
            data.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return ValueTask.FromResult(n);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ----- stalls ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task StalledBody_IsAbortedByTheIdleTimeout_AsATimeout()
    {
        var clock = ClockPump.NewClock();
        var h = Handler(1, (_, _) => Task.FromResult(ScriptedStream.Response(Catalog.Grouped(6, 5)[..300], 1000, TimeSpan.Zero, stall: true)));
        var client = new XtreamClient(new HttpClient(h), XtreamFixture.Server, "alice", "s3cret", "UA/1",
            new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(150)), clock);

        var ex = await ClockPump.RunAsync(clock, Assert.ThrowsAsync<SourceException>(() => client.ReadLiveStreamsAsync(null, _ => ValueTask.CompletedTask, default)));

        Assert.Equal(SyncErrorKind.Timeout, ex.Kind); // the idle limit fired because the clock moved past it, not because time passed
    }

    [Fact]
    public async Task SlowButFlowingBody_IsNotAborted()
    {
        var body = Catalog.Grouped(2, 5);
        var h = Handler(1, (_, _) => Task.FromResult(ScriptedStream.Response(body, body.Length / 8 + 1, TimeSpan.FromMilliseconds(100))));
        var client = new XtreamClient(new HttpClient(h), XtreamFixture.Server, "alice", "s3cret", "UA/1",
            new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(400)));
        var n = 0;

        await client.ReadLiveStreamsAsync(null, _ =>
        {
            n++;
            return ValueTask.CompletedTask;
        }, default);

        Assert.Equal(10, n); // the whole body took ~800 ms, twice the idle limit: only silence aborts
    }

    [Fact]
    public async Task NoResponseHeaders_IsAbortedByTheIdleTimeout()
    {
        var h = Handler(1, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return XtreamFixture.Html();
        });
        var client = new XtreamClient(new HttpClient(h), XtreamFixture.Server, "alice", "s3cret", "UA/1",
            new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(150)));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.ReadLiveStreamsAsync(null, _ => ValueTask.CompletedTask, default));

        Assert.Equal(SyncErrorKind.Timeout, ex.Kind);
    }

    [Fact]
    public async Task SlowFirstByte_IsNotAStall_TheIdleLimitOnlyStartsOnceDataFlows()
    {
        var body = Catalog.Grouped(2, 5);
        var clock = ClockPump.NewClock();
        var h = Handler(1, async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400), clock, ct); // the panel builds the answer before sending a byte: four times the idle limit
            return XtreamFixture.Json(body);
        });
        var client = new XtreamClient(new HttpClient(h), XtreamFixture.Server, "alice", "s3cret", "UA/1",
            new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(100)), clock);
        var n = 0;

        await ClockPump.RunAsync(clock, client.ReadLiveStreamsAsync(null, _ =>
        {
            n++;
            return ValueTask.CompletedTask;
        }, default));

        Assert.Equal(10, n);
    }

    [Fact]
    public async Task Sync_WhenTheBulkStalls_MovesOnToTheFallback()
    {
        var h = Handler(6,
            (_, _) => Task.FromResult(ScriptedStream.Response(Catalog.Grouped(6, 5)[..300], 1000, TimeSpan.Zero, stall: true)));
        var sink = new ListSink();

        var clock = ClockPump.NewClock();
        var stats = await ClockPump.RunAsync(clock, Client(h, timeouts: new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(150)), time: clock)
            .SyncAsync(sink, null, default));

        Assert.Equal(30, stats.Channels);
    }

    // ----- servers that can never finish the bulk list ---------------------------------------------------------

    private static Task<HttpResponseMessage> LateBreak(int milliseconds) =>
        Task.FromResult(ScriptedStream.Response(Catalog.Grouped(6, 5)[..400], 1000, TimeSpan.FromMilliseconds(milliseconds)));

    [Fact]
    public async Task BulkThatBreaksAfterALongWait_IsReportedUnsupported()
    {
        var h = Handler(6, (_, _) => LateBreak(150));

        var stats = await Client(h, Fast with { BulkUnsupportedAfter = TimeSpan.FromMilliseconds(100) }).SyncAsync(new ListSink(), null, default);

        Assert.True(stats.BulkUnsupported);
        Assert.Equal(30, stats.Channels);
    }

    [Fact]
    public async Task BulkThatBreaksQuickly_SaysNothingAboutTheServer()
    {
        var h = Handler(6, (_, _) => LateBreak(0));

        var stats = await Client(h, Fast with { BulkUnsupportedAfter = TimeSpan.FromSeconds(30) }).SyncAsync(new ListSink(), null, default);

        Assert.Null(stats.BulkUnsupported);
    }

    [Fact]
    public async Task BulkThatWorks_ClearsTheUnsupportedFlag()
    {
        var h = Handler(6, (_, _) => Json(Catalog.Grouped(6, 5)));

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.False(stats.BulkUnsupported);
    }

    [Fact]
    public async Task SkipBulk_GoesStraightToTheCategories_WithoutBulkOrExport()
    {
        var h = Handler(6, (_, _) => Json(Catalog.Grouped(6, 5)));

        var stats = await Client(h, Fast with { SkipBulk = true }).SyncAsync(new ListSink(), null, default);

        Assert.Equal(30, stats.Channels);
        Assert.Equal(6, h.CategoryRequests.Count());
        Assert.Equal(0, h.Count(u => u.AbsolutePath == "/get.php"));
        Assert.Equal(0, h.Count(u => u.Query.Contains("get_live_streams", StringComparison.Ordinal) && !u.Query.Contains("category_id", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task M3uExportAnswering403_FallsThroughToTheCategories()
    {
        var h = Handler(6, (_, _) => Json(TruncateInside(Catalog.Grouped(6, 5), "\"stream_id\":3003")),
            export: (_, _) => Status(HttpStatusCode.Forbidden));

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.Equal(30, stats.Channels);
        Assert.Equal(["3", "4", "5", "6"], h.CategoryRequests.Order());
    }

    // ----- categories -----------------------------------------------------------------------------------------

    [Fact]
    public async Task CategoryList_BrokenOnce_IsRetried()
    {
        var calls = 0;
        var h = Handler(6, (_, _) => Json(Catalog.Grouped(6, 2)), categoryList: (_, _) =>
            Interlocked.Increment(ref calls) == 1
                ? Json(TruncateInside(Catalog.Categories(6), "\"category_id\":\"3\""))
                : Json(Catalog.Categories(6)));
        var sink = new ListSink();

        await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(2, calls);
        Assert.Equal(Enumerable.Range(1, 6).Select(i => "Cat " + i), sink.Categories.Select(c => c.Name));
    }

    [Fact]
    public async Task CategoryList_BrokenTwice_KeepsWhatArrived_AndStillSyncsTheChannels()
    {
        var h = Handler(6, (_, _) => Json(Catalog.Grouped(6, 2)),
            categoryList: (_, _) => Json(TruncateInside(Catalog.Categories(6), "\"category_id\":\"3\"")));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(12, stats.Channels);
        Assert.Equal(["Cat 1", "Cat 2"], sink.Categories.Take(2).Select(c => c.Name));
        Assert.Contains(sink.Categories, c => c.Name == "Other (6)");
    }

    [Fact]
    public async Task CategoryClient_ReadLiveCategories_KeepsThePartialListWhenTheBodyBreaks()
    {
        var h = Handler(6, (_, _) => Status(HttpStatusCode.NotFound),
            categoryList: (_, _) => Json(TruncateInside(Catalog.Categories(6), "\"category_id\":\"4\"")));
        var client = new XtreamClient(new HttpClient(h), XtreamFixture.Server, "alice", "s3cret", "UA/1", Timeouts);
        var list = new List<XtreamCategory>();

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.ReadLiveCategoriesAsync(list, null, default));

        Assert.Equal(SyncErrorKind.Unreachable, ex.Kind);
        Assert.Equal(["1", "2", "3"], list.Select(c => c.Id));
    }

    // ----- progress -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Progress_ReportsBytesWhileTheBulkTrickles_AndSaysTheServerIsSlow()
    {
        var body = Catalog.Grouped(10, 100);
        var chunk = body.Length / 20 + 1;
        var h = Handler(10, (_, _) => Task.FromResult(ScriptedStream.Response(body, chunk, TimeSpan.FromMilliseconds(40))));
        var reports = new Reports();

        await Client(h).SyncAsync(new ListSink(), reports, default);

        var downloading = reports.All.Where(r => r.Phase == SyncPhase.Downloading && r.BytesRead > 0).ToList();
        Assert.True(downloading.Count >= 5, $"only {downloading.Count} byte reports");
        Assert.Equal(downloading.Select(r => r.BytesRead).Order(), downloading.Select(r => r.BytesRead)); // never goes backwards
        Assert.True(downloading.Select(r => r.BytesRead).Distinct().Count() >= 5);
        Assert.Contains(downloading, r => r.Step is { } s && s.StartsWith("Receiving", StringComparison.Ordinal));
        Assert.Contains(downloading, r => r.Step is { } s && s.StartsWith("Server is slow", StringComparison.Ordinal));
        Assert.Equal(1000, reports.All.Max(r => r.Items));
    }

    [Fact]
    public async Task Progress_ReportsAtLeastEvery250Items_EvenWhenTheClockIsStill()
    {
        var h = Handler(10, (_, _) => Json(Catalog.Grouped(10, 100)));
        var reports = new Reports();

        await Client(h, Fast with { ProgressInterval = TimeSpan.FromHours(1) }).SyncAsync(new ListSink(), reports, default);

        var items = reports.All.Where(r => r.Phase == SyncPhase.Downloading).Select(r => r.Items).Distinct().Order().ToList();
        Assert.True(items.Count(i => i is >= 250 and < 1000) >= 2, string.Join(",", items));
        Assert.Equal(1000, items.Max());
    }

    [Fact]
    public async Task Progress_ParallelPass_ReportsCategoryNofM()
    {
        var h = Handler(6, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            await Task.Delay(20, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 3));
        });
        var reports = new Reports();

        await Client(h).SyncAsync(new ListSink(), reports, default);

        var steps = reports.All.Where(r => r.StepCount > 0).ToList();
        Assert.NotEmpty(steps);
        Assert.All(steps, r => Assert.Equal(6, r.StepCount));
        Assert.Equal(6, steps.Max(r => r.StepIndex));
        Assert.All(steps, r => Assert.StartsWith("Getting channels", r.Step, StringComparison.Ordinal));
        Assert.Equal(steps.Select(r => r.StepIndex).Order(), steps.Select(r => r.StepIndex));
    }

    [Fact]
    public void ProgressText_FormatsStepAndCounts()
    {
        var inv = CultureInfo.InvariantCulture;

        Assert.Null(SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 5, 0, null), inv));
        Assert.Equal("Getting channels · 37 of 412 categories · 9,800 channels",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 9800, 0, null, "Getting channels", 37, 412), inv));
        Assert.Equal("Server is slow, still receiving the list… · 1.4 MB",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 0, 1_468_006, null, "Server is slow, still receiving the list…"), inv));
        Assert.Equal("Receiving the channel list… · 64 KB · 1,200 channels",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 1200, 65_536, null, "Receiving the channel list…"), inv));
        Assert.Equal("Getting the category list…",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Connecting, 0, 0, null, "Getting the category list…"), inv));
    }

    // ----- parser ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("#EXTM3U\n#EXTINF:-1,A\nhttp://h/1\n", false)]
    [InlineData("#EXTM3U\n#EXTINF:-1,A\nhttp://h/1\n#EXTINF:-1,B\n", true)]
    [InlineData("#EXTM3U\n#EXTINF:-1,A\nhttp://h/1\n#EXTINF:-1,B\n#EXTVLCOPT:http-user-agent=x\n", true)]
    public async Task Parser_FlagsAnEntryThatEndsWithoutItsUrl(string text, bool expected)
    {
        var stats = new M3uParseStats();
        await foreach (var _ in M3uParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), stats, default))
        {
        }

        Assert.Equal(expected, stats.EndedWithoutUrl);
    }
}
