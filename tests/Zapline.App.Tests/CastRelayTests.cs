using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Zapline.App.Services.Casting;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class CastRelayTests
{
    [Theory]
    [InlineData(0.3, false, 100, true, 0.3, true)]
    [InlineData(0.8, true, 25, false, 0.25, true)]
    [InlineData(0.7, false, 0, false, 0, false)]
    [InlineData(0.4, false, 70, false, 0.4, false)]
    public void HandoffHonorsBothMuteSettingsAndTheLowerVolume(double level, bool tvMuted, int volume, bool muted,
        double expectedLevel, bool expectedMuted)
    {
        Assert.Equal((expectedLevel, expectedMuted), CastConnection.InitialAudio(level, tvMuted, volume, muted));
    }

    [Fact]
    public async Task RewritesProviderUrlsAndRestrictsTheRelayToTheSelectedAddress()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var origin = builder.Build();
        var sentHeaders = new TaskCompletionSource<(string Agent, string Referer)>();
        origin.MapGet("/account/secret/master.m3u8", (HttpContext context) =>
        {
            sentHeaders.TrySetResult((context.Request.Headers.UserAgent.ToString(), context.Request.Headers.Referer.ToString()));
            return Results.Text("""
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="English",URI="rendition"
                #EXT-X-MAP:URI="private.mp4"
                #EXTINF:4,
                private.mp4
                """, "application/vnd.apple.mpegurl");
        });
        origin.MapGet("/account/secret/rendition", () =>
            Results.Text("#EXTM3U\n#EXTINF:4,\n/account/secret/private.mp4", "text/plain"));
        origin.MapGet("/account/secret/private.mp4", () => Results.File(new byte[] { 1, 2, 3 }, "video/mp4", enableRangeProcessing: true));
        await origin.StartAsync(cancellation);

        var upstream = new Uri(new Uri(origin.Urls.Single()), "/account/secret/master.m3u8");
        var request = new PlayRequest(upstream.AbsoluteUri, StreamKind.Live, "Demo", "Cast-test/1", "https://provider.test/");
        await using var relay = await CastRelay.OpenAsync(IPAddress.Loopback, IPAddress.Loopback, request, cancellation);
        using var http = new HttpClient();
        var document = await http.GetStringAsync(relay.Url, cancellation);
        Assert.DoesNotContain("secret", document);
        Assert.DoesNotContain("private.mp4", document);
        Assert.Equal(("Cast-test/1", "https://provider.test/"), await sentHeaders.Task.WaitAsync(cancellation));
        var segment = document.Split('\n').Single(line => line.StartsWith('/'));
        var playlist = Regex.Match(document, "URI=\"([^\"]+\\.m3u8)\"").Groups[1].Value;
        Assert.NotEmpty(playlist);
        var nested = await http.GetStringAsync(new Uri(relay.Url, playlist), cancellation);
        Assert.DoesNotContain("secret", nested);
        Assert.Contains(segment, nested);
        Assert.Contains($"URI=\"{segment}\"", document);
        Assert.Matches(new Regex("^/[0-9A-F]{48}/[0-9A-F]{24}$"), segment);
        using var range = new HttpRequestMessage(HttpMethod.Get, new Uri(relay.Url, segment));
        range.Headers.Range = new RangeHeaderValue(1, 2);
        using var bytes = await http.SendAsync(range, cancellation);
        Assert.Equal(HttpStatusCode.PartialContent, bytes.StatusCode);
        Assert.Equal(new byte[] { 2, 3 }, await bytes.Content.ReadAsByteArrayAsync(cancellation));

        await using var restricted = await CastRelay.OpenAsync(IPAddress.Loopback, IPAddress.Parse("127.0.0.2"), request, cancellation);
        using var denied = await http.GetAsync(restricted.Url, cancellation);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }
}
