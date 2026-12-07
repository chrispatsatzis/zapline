using System.Text.Json;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class XtreamDetailsTests
{
    private static JsonElement Root(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Vod_ReadsTheUsualFields()
    {
        var v = XtreamDetails.ParseVod(Root(XtreamFixture.VodInfo));
        Assert.Equal("A hacker learns the truth.", v.Plot);
        Assert.Equal("Keanu Reeves, Carrie-Anne Moss, Laurence Fishburne", v.Cast);
        Assert.Equal("Lana Wachowski", v.Director);
        Assert.Equal("Action, Sci-Fi", v.Genre);
        Assert.Equal(8160, v.DurationSeconds);
        Assert.Equal("http://img/b1.jpg", v.Backdrop);
        Assert.Equal("1999-03-30", v.ReleaseDate);
        Assert.Equal("mkv", v.ContainerExtension);
    }

    [Fact]
    public void Vod_EmptyInfoIsEmpty()
    {
        var v = XtreamDetails.ParseVod(Root(XtreamFixture.VodInfoEmpty));
        Assert.Null(v.Plot);
        Assert.Null(v.DurationSeconds);
        Assert.Null(v.ContainerExtension);
    }

    [Theory]
    [InlineData("""{"info":{"duration":"01:02:03"}}""", 3723)]
    [InlineData("""{"info":{"duration":"45:10"}}""", 2710)]
    [InlineData("""{"info":{"duration":"junk"}}""", null)]
    [InlineData("""{"info":false}""", null)]
    [InlineData("""[]""", null)]
    [InlineData("""{"info":{"duration":"999999:00:00"}}""", null)]
    [InlineData("""{"info":{"duration":"-1:00"}}""", null)]
    public void Vod_DurationFallbacks(string json, int? expected) =>
        Assert.Equal(expected, XtreamDetails.ParseVod(Root(json)).DurationSeconds);

    [Fact]
    public void Series_ReadsSeasonsFromObjectGroups()
    {
        var s = XtreamDetails.ParseSeries(Root(XtreamFixture.SeriesInfo));
        Assert.Equal(("Plot", "A, B", "D", "Drama", "http://img/sb.jpg", 1700000500L), (s.Plot, s.Cast, s.Director, s.Genre, s.Backdrop, s.LastModified!.Value));
        Assert.Equal(["9001:1x1:Pilot", "9002:1x2:Episode 2", "9003:2x1:Return"], s.Episodes.Select(e => $"{e.Id}:{e.Season}x{e.Episode}:{e.Title}"));
        Assert.Equal(2700, s.Episodes[0].DurationSeconds);
        Assert.Equal(2650, s.Episodes[1].DurationSeconds);
        Assert.Equal("http://img/e1.jpg", s.Episodes[0].Image);
    }

    [Fact]
    public void Series_ReadsArrayOfArrays() =>
        Assert.Equal(["1:1x1", "2:2x1"], XtreamDetails.ParseSeries(Root(XtreamFixture.SeriesInfoArrays)).Episodes.Select(e => $"{e.Id}:{e.Season}x{e.Episode}"));

    [Fact]
    public void Series_UnnumberedEpisodesCountWithinTheirSeason_AndARepeatedIdKeepsItsFirstCopy()
    {
        var s = XtreamDetails.ParseSeries(Root("""
            {"episodes":{
              "1":[{"id":"a","title":"One"},{"id":"b","title":"Two"},{"id":"c","title":"Three"}],
              "2":[{"id":"d","title":"Back"},{"id":"a","title":"Copy of One"},{"id":"e"}]}}
            """));
        Assert.Equal(["a:1x1:One", "b:1x2:Two", "c:1x3:Three", "d:2x1:Back", "e:2x2:Episode 2"],
            s.Episodes.Select(e => $"{e.Id}:{e.Season}x{e.Episode}:{e.Title}"));
    }

    [Fact]
    public async Task Client_CallsTheDetailActions()
    {
        var handler = new FakeHttpHandler(r => XtreamFixture.Action(r) switch
        {
            "get_vod_info" => FakeHttpHandler.Text(XtreamFixture.VodInfo, "application/json"),
            "get_series_info" => FakeHttpHandler.Text(XtreamFixture.SeriesInfo, "application/json"),
            _ => FakeHttpHandler.Status(System.Net.HttpStatusCode.NotFound),
        });
        var client = new XtreamClient(new HttpClient(handler), XtreamFixture.Server, "alice", "s3cret", "UA/1");

        Assert.Equal(8160, (await client.GetVodInfoAsync("501", default)).DurationSeconds);
        Assert.Equal(3, (await client.GetSeriesInfoAsync("77", default)).Episodes.Count);
        Assert.Contains("vod_id=501", handler.Requests[0].RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("series_id=77", handler.Requests[1].RequestUri!.Query, StringComparison.Ordinal);
    }
}
