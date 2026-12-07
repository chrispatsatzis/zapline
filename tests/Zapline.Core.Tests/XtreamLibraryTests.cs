using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>M3: the live engine reused for VOD and series (spec §4.3). Fake server only.</summary>
public sealed class XtreamLibraryTests
{
    private const string VodCategories = """[{"category_id":"10","category_name":"Action"},{"category_id":"11","category_name":"Drama"}]""";

    private static readonly string[] Vod =
    [
        """{"num":1,"name":"Heat","stream_type":"movie","stream_id":"501","stream_icon":"http://img.example/heat.jpg","rating":"8.3","added":"1700000000","category_id":"10","container_extension":"mkv","releaseDate":"1995-12-15"}""",
        """{"num":2,"name":"Ronin","stream_type":"movie","stream_id":502,"stream_icon":"","rating":7,"category_id":"10","container_extension":"mp4","year":"1998"}""",
        """{"num":3,"name":"Up","stream_id":"503","rating_5based":4.1,"category_id":"11","container_extension":"mp4"}""",
        """{"num":4,"name":"Heat (dup in Drama)","stream_id":"501","category_id":"11","container_extension":"mkv"}""",
        """{"num":5,"name":"No id"}""",
    ];

    private const string SeriesCategories = """[{"category_id":"20","category_name":"Crime"}]""";

    private static readonly string[] SeriesItems =
    [
        """{"num":1,"name":"The Wire","series_id":"900","cover":"http://img.example/wire.jpg","rating":"9.3","last_modified":"1690000000","category_id":"20","release_date":"2002-06-02"}""",
        """{"num":2,"name":"Fargo","series_id":901,"category_id":"20","year":2014}""",
    ];

    private static string Array(IEnumerable<string> items) => "[" + string.Join(",", items) + "]";

    internal static AsyncFakeHandler Handler(bool bulkFails = false, List<string>? log = null, bool seriesFails = false) => new((r, ct) =>
    {
        lock (log ?? [])
        {
            log?.Add(r.RequestUri!.AbsolutePath + " " + XtreamFixture.Action(r) + " " + XtreamFixture.Query(r, "category_id"));
        }

        if (r.RequestUri!.AbsolutePath == "/get.php")
        {
            return XtreamResilientSyncTests.Status(HttpStatusCode.NotFound);
        }

        var category = XtreamFixture.Query(r, "category_id");
        return XtreamFixture.Action(r) switch
        {
            "" => XtreamResilientSyncTests.Json(XtreamFixture.Auth()),
            "get_vod_categories" => XtreamResilientSyncTests.Json(VodCategories),
            "get_vod_streams" when category is null => bulkFails
                ? XtreamResilientSyncTests.Status(HttpStatusCode.InternalServerError)
                : XtreamResilientSyncTests.Json(Array(Vod)),
            "get_vod_streams" => XtreamResilientSyncTests.Json(Array(Vod.Where(v => v.Contains($"\"category_id\":\"{category}\"", StringComparison.Ordinal)))),
            "get_series_categories" or "get_series" when seriesFails => XtreamResilientSyncTests.Status(HttpStatusCode.NotFound),
            "get_series_categories" => XtreamResilientSyncTests.Json(SeriesCategories),
            "get_series" => XtreamResilientSyncTests.Json(Array(SeriesItems)),
            _ => XtreamResilientSyncTests.Status(HttpStatusCode.NotFound),
        };
    });

    [Fact]
    public async Task Movies_ParseEveryField_DeduplicateAndUseMovieCategories()
    {
        var sink = new ListSink();
        var reports = new XtreamResilientSyncTests.Reports();

        var stats = await XtreamResilientSyncTests.Client(Handler()).SyncKindAsync(XtreamKind.Movies, sink, reports, default);

        Assert.Equal((0, 3, 0), (stats.Channels, stats.Movies, stats.Series));
        Assert.All(sink.Categories, c => Assert.Equal(ItemKind.Movie, c.Kind));
        Assert.Equal(["10", "11"], sink.Categories.Select(c => c.Key));
        var heat = Assert.Single(sink.Movies, m => m.Key == "501");
        Assert.Equal(("Heat", "10", "http://img.example/heat.jpg", 1995, 8.3, "mkv", "501", 1700000000L),
            (heat.Name, heat.CategoryKey, heat.Poster, heat.Year, heat.Rating, heat.ContainerExt, heat.Stream, heat.AddedAt));
        var ronin = sink.Movies.Single(m => m.Key == "502");
        Assert.Equal((1998, 7.0, (string?)null), (ronin.Year, ronin.Rating, ronin.Poster));
        Assert.Equal(8.2, sink.Movies.Single(m => m.Key == "503").Rating!.Value, 3);
        Assert.Empty(sink.Channels);
        Assert.Contains(reports.All, p => p.Noun == "movies");
    }

    [Fact]
    public async Task Movies_BulkFails_PerCategoryPool_NeverTheExport()
    {
        var log = new List<string>();
        var sink = new ListSink();

        var stats = await XtreamResilientSyncTests.Client(Handler(bulkFails: true, log: log)).SyncKindAsync(XtreamKind.Movies, sink, null, default);

        Assert.Equal(3, stats.Movies);
        Assert.Equal(["501", "502", "503"], sink.Movies.Select(m => m.Key).Distinct().Order()); // the per-category pool may report an item once per category
        Assert.DoesNotContain(log, l => l.StartsWith("/get.php", StringComparison.Ordinal));
        Assert.Contains(log, l => l.EndsWith("get_vod_streams 11", StringComparison.Ordinal));
        Assert.Equal("10", sink.Movies.Where(m => m.Key == "501").MinBy(m => m.Sort)!.CategoryKey); // the lowest sort wins (the writer keeps it), whichever category finished first
    }

    [Fact]
    public async Task Series_ParseEveryField()
    {
        var sink = new ListSink();

        var stats = await XtreamResilientSyncTests.Client(Handler()).SyncKindAsync(XtreamKind.Series, sink, null, default);

        Assert.Equal(2, stats.Series);
        Assert.Equal(ItemKind.Series, Assert.Single(sink.Categories).Kind);
        var wire = sink.Series.Single(s => s.Key == "900");
        Assert.Equal(("The Wire", "http://img.example/wire.jpg", 2002, 9.3, 1690000000L),
            (wire.Name, wire.Poster, wire.Year, wire.Rating, wire.LastModified));
        Assert.Equal(2014, sink.Series.Single(s => s.Key == "901").Year);
    }

    [Fact]
    public void Kinds_DescribeTheirActions()
    {
        Assert.Equal(("get_live_categories", "get_live_streams", "Getting channels"), (XtreamKind.Live.CategoriesAction, XtreamKind.Live.ItemsAction, XtreamKind.Live.Step));
        Assert.Equal(("get_vod_categories", "get_vod_streams", "stream_id"), (XtreamKind.Movies.CategoriesAction, XtreamKind.Movies.ItemsAction, XtreamKind.Movies.IdField));
        Assert.Equal(("get_series_categories", "get_series", "series_id"), (XtreamKind.Series.CategoriesAction, XtreamKind.Series.ItemsAction, XtreamKind.Series.IdField));
        Assert.Same(XtreamKind.Movies, XtreamKind.For(ItemKind.Movie));
        Assert.True(XtreamKind.Live.ExportFallback);
        Assert.False(XtreamKind.Movies.ExportFallback);
    }

    [Fact]
    public void FirstByteAllowance_ScalesWithTheCount_ButLibraryKindsStopAtTwentyMinutes()
    {
        var floor = TimeSpan.FromSeconds(60);
        var huge = TimeSpan.FromSeconds(0.5 * 400_000); // 400k movies in one category, scaled at 0.5 s each

        Assert.Equal(TimeSpan.FromMinutes(20), XtreamSourceClient.FirstByteAllowance(XtreamKind.Movies, floor, huge));
        Assert.Equal(TimeSpan.FromMinutes(20), XtreamSourceClient.FirstByteAllowance(XtreamKind.Series, floor, huge));
        Assert.Equal(huge, XtreamSourceClient.FirstByteAllowance(XtreamKind.Live, floor, huge)); // live keeps its behaviour
        Assert.Equal(TimeSpan.FromMinutes(3), XtreamSourceClient.FirstByteAllowance(XtreamKind.Movies, floor, TimeSpan.FromMinutes(3)));
        Assert.Equal(floor, XtreamSourceClient.FirstByteAllowance(XtreamKind.Movies, floor, TimeSpan.FromSeconds(5)));
    }
}
