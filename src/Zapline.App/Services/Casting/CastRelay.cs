using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Zapline.Player;

namespace Zapline.App.Services.Casting;

/// <summary>Serves opaque, temporary media URLs to the selected TV only. Never accepts upstream URLs from requests.</summary>
internal sealed partial class CastRelay : IAsyncDisposable
{
    private const string Hls = "application/vnd.apple.mpegurl";
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private const int MaxResources = 8192;
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = false,
        UseCookies = false,
    }) { Timeout = TimeSpan.FromSeconds(20) };

    private readonly WebApplication _server;
    private readonly IPAddress _receiver;
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly ConcurrentDictionary<string, Uri> _resources = new();
    private readonly Dictionary<Uri, (string Path, LinkedListNode<Uri> Node)> _paths = new();
    private readonly LinkedList<Uri> _recentResources = new();
    private readonly PlayRequest _request;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Uri _source;

    private CastRelay(WebApplication server, IPAddress receiver, PlayRequest request, Uri source, string contentType)
    {
        _server = server;
        _receiver = receiver;
        _request = request;
        _source = source;
        ContentType = contentType;
        _resources["stream"] = _source;
    }

    public Uri Url => new(new Uri(_server.Urls.Single()), $"/{_token}/stream");
    public string ContentType { get; }

    public static bool Supports(PlayRequest request) =>
        Uri.TryCreate(request.CastUrl ?? request.Url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && (request.Kind == StreamKind.Live || ContentTypeForPath(uri) is not null);

    public static async Task<CastRelay> OpenAsync(IPAddress local, IPAddress receiver, PlayRequest request, CancellationToken cancellation)
    {
        if (!Supports(request))
            throw new NotSupportedException("This format cannot be cast directly.");
        var source = new Uri(request.CastUrl ?? request.Url);
        var contentType = ContentTypeForPath(source) ?? Hls;
        // This embedded server has no appsettings files or configuration reload watchers.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(CastRelay).Assembly.GetName().Name!,
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 32;
            options.Listen(local, 0);
        });
        var server = builder.Build();
        var relay = new CastRelay(server, receiver, request, source, contentType);
        server.Run(relay.ServeAsync);
        try
        {
            await server.StartAsync(cancellation);
            return relay;
        }
        catch
        {
            await relay.DisposeAsync();
            throw;
        }
    }

    private async Task ServeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value;
        var prefix = $"/{_token}/";
        if (_lifetime.IsCancellationRequested || !Equals(context.Connection.RemoteIpAddress, _receiver)
            || path is null || !path.StartsWith(prefix, StringComparison.Ordinal)
            || !_resources.TryGetValue(path[prefix.Length..], out var destination))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var response = context.Response;
        response.Headers.AccessControlAllowOrigin = "*";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
        response.Headers.AccessControlAllowHeaders = "Range";
        response.Headers.AccessControlAllowMethods = "GET, HEAD, OPTIONS";
        response.Headers.AccessControlExposeHeaders = "Content-Range, Accept-Ranges";
        response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        var head = HttpMethods.IsHead(context.Request.Method);
        if (!head && !HttpMethods.IsGet(context.Request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _lifetime.Token);
        var cancellation = lifetime.Token;
        try
        {
            System.Net.Http.Headers.RangeHeaderValue.TryParse(context.Request.Headers.Range, out var range);
            using var upstream = await FetchAsync(destination, head, range, cancellation);
            if (!upstream.IsSuccessStatusCode)
            {
                response.StatusCode = upstream.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    ? StatusCodes.Status416RangeNotSatisfiable : StatusCodes.Status502BadGateway;
                response.Headers.ContentRange = upstream.Content.Headers.ContentRange?.ToString();
                return;
            }

            var effectiveUri = upstream.RequestMessage?.RequestUri ?? destination;
            var upstreamType = upstream.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            var isHls = (destination == _source && ContentType == Hls)
                || ContentTypeForPath(destination) == Hls || ContentTypeForPath(effectiveUri) == Hls
                || upstreamType is Hls or "application/x-mpegurl" or "audio/mpegurl" or "audio/x-mpegurl"
                || path.EndsWith(".m3u8", StringComparison.Ordinal);
            response.StatusCode = (int)upstream.StatusCode;
            response.ContentType = isHls ? Hls : upstream.Content.Headers.ContentType?.ToString()
                ?? ContentTypeForPath(effectiveUri) ?? "application/octet-stream";
            if (isHls)
            {
                if (!head)
                    await WriteManifestAsync(response, upstream.Content, effectiveUri, cancellation);
                return;
            }

            response.ContentLength = upstream.Content.Headers.ContentLength;
            response.Headers.ContentRange = upstream.Content.Headers.ContentRange?.ToString();
            if (upstream.Headers.AcceptRanges.Contains("bytes"))
                response.Headers.AcceptRanges = "bytes";
            if (!head)
                await upstream.Content.CopyToAsync(response.Body, cancellation);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            if (response.HasStarted)
                context.Abort();
            else
                response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    private async Task<HttpResponseMessage> FetchAsync(Uri destination, bool head,
        System.Net.Http.Headers.RangeHeaderValue? range, CancellationToken cancellation)
    {
        for (var redirects = 0; redirects < 8; redirects++)
        {
            using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, destination);
            if (!string.IsNullOrEmpty(_request.UserAgent))
                request.Headers.TryAddWithoutValidation("User-Agent", _request.UserAgent);
            if (SameOrigin(destination, _source) && !string.IsNullOrEmpty(_request.Referrer))
                request.Headers.TryAddWithoutValidation("Referer", _request.Referrer);
            request.Headers.Range = range;
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return response;
            var next = response.Headers.Location;
            response.Dispose();
            if (next is null || !Uri.TryCreate(destination, next, out var resolved)
                || resolved.Scheme is not ("http" or "https"))
                throw new HttpRequestException("Unsupported stream redirect.");
            destination = resolved;
        }
        throw new HttpRequestException("Too many stream redirects.");
    }

    private async Task WriteManifestAsync(HttpResponse response, HttpContent content, Uri origin, CancellationToken cancellation)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellation);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellation)) > 0)
        {
            if (buffer.Length + read > MaxManifestBytes)
                throw new InvalidDataException("Playlist exceeds the size limit.");
            buffer.Write(chunk, 0, read);
        }

        var playlist = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
        if (!playlist.StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid HLS playlist.");
        using var lines = new StringReader(playlist);
        var rewritten = new StringBuilder(playlist.Length);
        var nextIsPlaylist = false;
        while (lines.ReadLine() is { } line)
        {
            var value = line.Trim();
            if (value.StartsWith('#'))
            {
                if (value.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                    nextIsPlaylist = true;
                var playlistAttribute = value.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)
                    || value.StartsWith("#EXT-X-I-FRAME-STREAM-INF:", StringComparison.Ordinal)
                    || value.StartsWith("#EXT-X-RENDITION-REPORT:", StringComparison.Ordinal);
                // URI attributes also occur in alternate renditions, maps, low-latency parts and encryption keys.
                line = UriAttribute().Replace(line, match => match.Groups[1].Value + '"' + Map(origin, match.Groups[2].Value, playlistAttribute) + '"');
            }
            else if (value.Length > 0)
            {
                line = Map(origin, value, nextIsPlaylist);
                nextIsPlaylist = false;
            }
            rewritten.Append(line).Append('\n');
        }
        await response.WriteAsync(rewritten.ToString(), cancellation);
    }

    private string Map(Uri origin, string value, bool playlist)
    {
        if (!Uri.TryCreate(origin, value, out var address) || address.Scheme is not ("http" or "https"))
            throw new InvalidDataException("Unsupported playlist resource.");
        if (address == _source)
            return $"/{_token}/stream";

        lock (_paths)
        {
            if (_paths.TryGetValue(address, out var existing))
            {
                _recentResources.Remove(existing.Node);
                _recentResources.AddLast(existing.Node);
                return $"/{_token}/{existing.Path}";
            }

            if (_recentResources.Count >= MaxResources && _recentResources.First is { } oldest)
            {
                _resources.TryRemove(_paths[oldest.Value].Path, out _);
                _paths.Remove(oldest.Value);
                _recentResources.RemoveFirst();
            }
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            if (playlist)
                id += ".m3u8";
            _resources[id] = address;
            _paths[address] = (id, _recentResources.AddLast(address));
            return $"/{_token}/{id}";
        }
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme == b.Scheme && a.IdnHost == b.IdnHost && a.Port == b.Port;

    private static string? ContentTypeForPath(Uri uri) => Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
    {
        ".m3u8" or ".m3u" => Hls,
        ".mp4" or ".m4v" => "video/mp4",
        ".webm" => "video/webm",
        ".ts" => "video/mp2t",
        _ => null,
    };

    [GeneratedRegex(@"((?:^|[:,])(?:[A-Z-]+-)?URI=)""([^""]*)""", RegexOptions.CultureInvariant)]
    private static partial Regex UriAttribute();

    public void Revoke() => _lifetime.Cancel();

    public async ValueTask DisposeAsync()
    {
        Revoke();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _server.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException) { }
        await _server.DisposeAsync();
        _lifetime.Dispose();
    }
}
