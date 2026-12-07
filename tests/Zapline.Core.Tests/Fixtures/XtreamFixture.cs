using System.Globalization;
using System.Net;
using System.Text;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>
/// Recorded-shape player_api.php responses with the quirks real panels send: numbers as strings, nulls, "" or
/// false instead of arrays, category_ids arrays with a null category_id, empty direct_source, unknown fields.
/// </summary>
internal static class XtreamFixture
{
    public const string Server = "http://xt.example:8080";

    public static string Auth(string auth = "1", string status = "Active", string? exp = "1893456000",
        string formats = "[\"m3u8\",\"ts\",\"rtmp\"]") => $$$"""
        {"user_info":{"username":"alice","password":"s3cret","message":"","auth":{{{auth}}},"status":"{{{status}}}",
          "exp_date":{{{(exp is null ? "null" : "\"" + exp + "\"")}}},"is_trial":"0","active_cons":"1","created_at":"1700000000",
          "max_connections":"2","allowed_output_formats":{{{formats}}}},
         "server_info":{"url":"xt.example","port":"8080","https_port":"","server_protocol":"http","timezone":"Europe/London",
          "timestamp_now":1764835200,"time_now":"2026-12-04 08:00:00"}}
        """;

    public const string Categories = """
        [{"category_id":"1","category_name":"UK | NEWS","parent_id":0},
         {"category_id":2,"category_name":"UK | SPORT","parent_id":"0"},
         {"category_id":"3","category_name":null,"parent_id":0},
         "garbage"]
        """;

    /// <summary>All streams; per-category responses are filtered from the same list.</summary>
    public static readonly string[] StreamItems =
    [
        """{"num":1,"name":"BBC News","stream_type":"live","stream_id":101,"stream_icon":"http://logo/bbc.png","epg_channel_id":"bbcnews.uk","added":"1700000000","category_id":"1","category_ids":[1],"custom_sid":null,"tv_archive":0,"direct_source":"","tv_archive_duration":0}""",
        """{"num":"2","name":"Sky News","stream_type":"live","stream_id":"102","stream_icon":"","epg_channel_id":null,"category_id":"1","category_ids":"","direct_source":""}""",
        """{"num":null,"name":"Sky Sports 1","stream_type":"live","stream_id":"201","stream_icon":null,"epg_channel_id":"","category_id":null,"category_ids":[2,3],"direct_source":""}""",
        """{"num":4,"name":null,"stream_type":"live","stream_id":202,"category_id":"2","category_ids":false,"new_field":{"x":1}}""",
        """{"num":5,"name":"No id","stream_type":"live","stream_id":null,"category_id":"2"}""",
        """{"num":6,"name":"Orphan","stream_type":"live","stream_id":"301","category_id":"99"}""",
        """{"num":7,"name":"No category","stream_type":"live","stream_id":"302"}""",
        """{"num":"8.0","name":"Float num","stream_type":"live","stream_id":"303","category_id":"3"}""",
    ];

    public static string Streams(Func<string, bool>? where = null) =>
        "[" + string.Join(",", StreamItems.Where(s => where?.Invoke(s) ?? true)) + "]";

    public static string StreamsInCategory(string id) =>
        Streams(s => s.Contains($"\"category_id\":\"{id}\"", StringComparison.Ordinal)
                     || s.Contains($"\"category_id\":{id},", StringComparison.Ordinal)
                     || (id == "2" && s.Contains("\"category_ids\":[2", StringComparison.Ordinal)));

    public static string Action(HttpRequestMessage r)
    {
        var q = r.RequestUri!.Query;
        var i = q.IndexOf("action=", StringComparison.Ordinal);
        if (i < 0)
        {
            return "";
        }

        var rest = q[(i + 7)..];
        var amp = rest.IndexOf('&');
        return amp < 0 ? rest : rest[..amp];
    }

    public static string? Query(HttpRequestMessage r, string key)
    {
        foreach (var part in r.RequestUri!.Query.TrimStart('?').Split('&'))
        {
            if (part.StartsWith(key + "=", StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(part[(key.Length + 1)..]);
            }
        }

        return null;
    }

    public static HttpResponseMessage Json(string body) => FakeHttpHandler.Text(body, "application/json");

    public static HttpResponseMessage Html() =>
        FakeHttpHandler.Text("<!DOCTYPE html><html><body>Cloudflare: 522</body></html>", "text/html");

    public static HttpResponseMessage Truncated(string body, int keepChars) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body[..keepChars])) };

    public static string ManyStreams(int count, int categories) =>
        "[" + string.Join(",", Enumerable.Range(0, count).Select(i => string.Create(CultureInfo.InvariantCulture,
            $$"""{"num":{{i + 1}},"name":"Channel {{i}}","stream_type":"live","stream_id":{{10_000 + i}},"stream_icon":"http://logo/{{i}}.png","epg_channel_id":null,"category_id":"{{i % categories + 1}}","direct_source":""}"""))) + "]";

    public const string VodInfo = """
        {"info":{"kinopoisk_url":"","tmdb_id":"603","name":"The Matrix","o_name":"The Matrix","cover_big":"http://img/m.jpg",
          "movie_image":"http://img/m.jpg","releasedate":"1999-03-30","episode_run_time":"","youtube_trailer":"","director":"Lana Wachowski",
          "actors":"Keanu Reeves, Carrie-Anne Moss","cast":"Keanu Reeves, Carrie-Anne Moss, Laurence Fishburne","description":"Desc",
          "plot":"A hacker learns the truth.","age":"","country":"US","genre":"Action, Sci-Fi","backdrop_path":["http://img/b1.jpg","http://img/b2.jpg"],
          "duration_secs":"8160","duration":"02:16:00","video":[],"audio":[],"bitrate":0,"rating":"8.7"},
         "movie_data":{"stream_id":"501","name":"The Matrix","added":"1700000000","category_id":"10","container_extension":"mkv","custom_sid":"","direct_source":""}}
        """;

    public const string VodInfoEmpty = """{"info":[],"movie_data":{"stream_id":"502","container_extension":""}}""";

    public const string SeriesInfo = """
        {"seasons":[{"season_number":1,"name":"Season 1"}],
         "info":{"name":"Show","cover":"http://img/s.jpg","plot":"Plot","cast":"A, B","director":"D","genre":"Drama","releaseDate":"2019-01-01",
          "last_modified":"1700000500","rating":"8","backdrop_path":"http://img/sb.jpg","episode_run_time":"45","category_id":"20"},
         "episodes":{"1":[{"id":"9001","episode_num":"1","title":"Pilot","container_extension":"mp4","info":{"duration_secs":2700,"plot":"First","movie_image":"http://img/e1.jpg"},"season":1},
                          {"id":"9002","episode_num":2,"title":"","container_extension":"mp4","info":{"duration":"00:44:10"},"season":"1"}],
                     "2":[{"id":"9003","episode_num":"1","title":"Return","container_extension":"mkv","info":[]},
                          {"id":null,"episode_num":"2","title":"Broken"}]}}
        """;

    public const string SeriesInfoArrays = """
        {"info":{"name":"Show"},"episodes":[[{"id":"1","episode_num":"1","title":"A","season":1}],[{"id":"2","episode_num":"1","title":"B","season":2}]]}
        """;
}
