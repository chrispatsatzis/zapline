using System.Net;

namespace Zapline.App.Tests;

/// <summary>
/// The one HTTP client App tests give the shell when a test does not route requests itself: nothing leaves the process,
/// every request is answered 404 (logos and posters fall back to monograms) and recorded in <see cref="FakeHttpHandler.Urls"/>.
/// </summary>
internal static class TestHttp
{
    public static HttpClient Client() => Client(out _);

    public static HttpClient Client(out FakeHttpHandler handler)
    {
        handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        return new HttpClient(handler);
    }
}
