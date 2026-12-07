using System.Net;

namespace Zapline.App.Tests;

internal sealed class FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> route) : HttpMessageHandler
{
    public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> route)
        : this((r, _) => Task.FromResult(route(r)))
    {
    }

    public List<string> Urls { get; } = [];

    /// <summary>A 1x1 PNG.</summary>
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    public static HttpResponseMessage Image() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) };

    public static HttpResponseMessage Status(HttpStatusCode code) => new(code);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Urls)
        {
            Urls.Add(request.RequestUri!.ToString());
        }

        return route(request, ct);
    }
}
