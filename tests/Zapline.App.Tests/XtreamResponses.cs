using System.Net;

namespace Zapline.App.Tests;

/// <summary>Minimal player_api.php server for onboarding/shell tests (the Core tests cover the quirks).</summary>
internal static class XtreamResponses
{
    public const string GoodAuth = """
        {"user_info":{"auth":1,"status":"Active","exp_date":"1893456000","max_connections":"2","active_cons":"1",
         "allowed_output_formats":["m3u8","ts"]},"server_info":{"url":"h","port":"8080"}}
        """;

    public const string BadAuth = """{"user_info":{"auth":0}}""";

    public const string Categories = """[{"category_id":"1","category_name":"News"},{"category_id":"2","category_name":"Sport"}]""";

    public const string Streams = """
        [{"num":1,"name":"News One","stream_id":11,"category_id":"1","stream_icon":""},
         {"num":2,"name":"Sport One","stream_id":21,"category_id":"2","stream_icon":""}]
        """;

    public static HttpClient Client(string? authBody = null) => new(new FakeHttpHandler(r => Respond(r, authBody)));

    public static HttpResponseMessage Respond(HttpRequestMessage r, string? authBody = null)
    {
        var q = r.RequestUri!.Query;
        var body = q.Contains("action=get_live_categories", StringComparison.Ordinal) ? Categories
            : q.Contains("action=get_live_streams", StringComparison.Ordinal) ? Streams
            : authBody ?? GoodAuth;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
