using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class XtreamSourceClientTests
{
    private static readonly Profile Profile =
        new("p", "Xt", SourceKind.Xtream, null, XtreamFixture.Server, "UA/1", LiveFormat.Ts, 24);

    private static readonly ProfileSecrets Secrets = new(null, "alice", "s3cret");

    private static async Task<(ListSink Sink, SourceStats Stats, FakeHttpHandler Handler)> Run(
        Func<HttpRequestMessage, HttpResponseMessage> bulk)
    {
        var handler = new FakeHttpHandler(r => XtreamFixture.Action(r) switch
        {
            "" => XtreamFixture.Json(XtreamFixture.Auth()),
            "get_live_categories" => XtreamFixture.Json(XtreamFixture.Categories),
            "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id => XtreamFixture.Json(XtreamFixture.StreamsInCategory(id)),
            "get_live_streams" => bulk(r),
            _ => FakeHttpHandler.Status(HttpStatusCode.NotFound),
        });
        var sink = new ListSink();
        var client = new XtreamSourceClient(Profile, Secrets, new HttpClient(handler),
            new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(500)));
        var stats = await client.SyncAsync(sink, null, default);
        return (sink, stats, handler);
    }

    [Fact]
    public async Task Bulk_MapsChannels_CreatesFallbackCategories()
    {
        var (sink, stats, handler) = await Run(_ => XtreamFixture.Json(XtreamFixture.Streams()));

        Assert.Equal(7, stats.Channels);
        Assert.Equal(1, stats.Skipped);
        Assert.Equal(["1", "2", "3", "99", "uncategorized"], sink.Categories.Select(c => c.Key));
        Assert.Equal("Other (99)", sink.Categories[3].Name);
        var sky = sink.Channels.Single(c => c.Key == "201");
        Assert.Equal(("2", "201", (int?)null), (sky.CategoryKey, sky.Stream, sky.Number));
        Assert.Equal("bbcnews.uk", sink.Channels[0].EpgId);
        Assert.DoesNotContain(handler.Requests, r => XtreamFixture.Query(r, "category_id") is not null);
    }

    [Fact]
    public async Task Bulk500_FallsBackPerCategory()
    {
        var (sink, stats, _) = await Run(_ => FakeHttpHandler.Status(HttpStatusCode.InternalServerError));

        Assert.Equal(["101", "102", "201", "202", "303"], sink.Channels.Select(c => c.Key).Order());
        Assert.Equal(5, stats.Channels);
    }

    [Fact]
    public async Task BulkHtml_FallsBackPerCategory()
    {
        var (sink, _, _) = await Run(_ => XtreamFixture.Html());
        Assert.Contains(sink.Channels, c => c.Key == "101");
    }

    [Fact]
    public async Task BulkTruncatedMidway_FallsBack_NoDuplicates()
    {
        var full = XtreamFixture.Streams();
        var cut = full.IndexOf("{\"num\":4", StringComparison.Ordinal) + 10;
        var (sink, _, _) = await Run(_ => XtreamFixture.Truncated(full, cut));

        Assert.Equal(sink.Channels.Count, sink.Channels.Select(c => c.Key).Distinct().Count());
        Assert.Contains(sink.Channels, c => c.Key == "202");
        Assert.Contains(sink.Channels, c => c.Key == "101");
    }

    [Fact]
    public async Task LargeBulk_25k_StreamsWithProgress()
    {
        var handler = new FakeHttpHandler(r => XtreamFixture.Action(r) switch
        {
            "" => XtreamFixture.Json(XtreamFixture.Auth()),
            "get_live_categories" => XtreamFixture.Json(
                "[" + string.Join(",", Enumerable.Range(1, 400).Select(i => $"{{\"category_id\":\"{i}\",\"category_name\":\"C{i}\"}}")) + "]"),
            _ => XtreamFixture.Json(XtreamFixture.ManyStreams(25_576, 400)),
        });
        var reports = new List<SyncProgress>();
        var sink = new NullSink();

        var stats = await new XtreamSourceClient(Profile, Secrets, new HttpClient(handler))
            .SyncAsync(sink, new SyncProgressList(reports), default);

        Assert.Equal(25_576, stats.Channels);
        Assert.True(reports.Count(r => r.Phase == SyncPhase.Downloading) >= 25);
    }

    private sealed class SyncProgressList(List<SyncProgress> list) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value) => list.Add(value);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("false")]
    [InlineData("\"\"")]
    public async Task BulkNonArray_FallsBackPerCategory(string body)
    {
        var (sink, stats, _) = await Run(_ => XtreamFixture.Json(body));

        Assert.Equal(5, stats.Channels);
        Assert.Contains(sink.Channels, c => c.Key == "101");
    }

    [Fact]
    public async Task BulkConnectionReset_FallsBack_AndBadCategoryIsSkipped()
    {
        var handler = new FakeHttpHandler(r => XtreamFixture.Action(r) switch
        {
            "" => XtreamFixture.Json(XtreamFixture.Auth()),
            "get_live_categories" => XtreamFixture.Json(XtreamFixture.Categories),
            "get_live_streams" when XtreamFixture.Query(r, "category_id") == "1" => FakeHttpHandler.Status(HttpStatusCode.InternalServerError),
            "get_live_streams" when XtreamFixture.Query(r, "category_id") == "2" => throw new HttpRequestException("reset"),
            "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id => XtreamFixture.Json(XtreamFixture.StreamsInCategory(id)),
            "get_live_streams" => throw new HttpRequestException("reset"),
            _ => FakeHttpHandler.Status(HttpStatusCode.NotFound),
        });

        var stats = await new XtreamSourceClient(Profile, Secrets, new HttpClient(handler),
            new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(500))).SyncAsync(new ListSink(), null, default);

        Assert.Equal(1, stats.Channels);
    }

    [Fact]
    public async Task CategoryAuthFailure_Propagates()
    {
        var handler = new FakeHttpHandler(r => XtreamFixture.Action(r) switch
        {
            "" => XtreamFixture.Json(XtreamFixture.Auth()),
            "get_live_categories" => XtreamFixture.Json(XtreamFixture.Categories),
            _ when XtreamFixture.Query(r, "category_id") is null => FakeHttpHandler.Status(HttpStatusCode.InternalServerError),
            _ => FakeHttpHandler.Status(HttpStatusCode.Unauthorized),
        });

        var ex = await Assert.ThrowsAsync<SourceException>(() => new XtreamSourceClient(Profile, Secrets, new HttpClient(handler))
            .SyncAsync(new ListSink(), null, default));
        Assert.Equal(SyncErrorKind.AuthFailed, ex.Kind);
    }
}
