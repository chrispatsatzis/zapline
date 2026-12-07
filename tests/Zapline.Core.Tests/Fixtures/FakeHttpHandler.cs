using System.Net;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>Routes requests to canned responses in-process (spec §8: recorded JSON through a fake handler).</summary>
internal sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    public static HttpResponseMessage Text(string body, string contentType = "text/plain") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, contentType) };

    public static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    public static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StringContent("") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(route(request));
    }
}
