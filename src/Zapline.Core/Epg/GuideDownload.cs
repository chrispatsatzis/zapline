using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Sync;

namespace Zapline.Core.Epg;

/// <summary>
/// Opens a guide file or URL: the first byte must come within <see cref="EpgTimeouts.FirstByte"/> (servers build
/// xmltv.php before sending anything), then the body may not go silent for longer than <see cref="EpgTimeouts.Idle"/>.
/// Gzip is detected by its magic bytes. Every failure is a <see cref="SourceException"/> with fixed text.
/// </summary>
internal static class GuideDownload
{
    public const string UnreachableText = "Couldn't reach the TV guide server.";
    public const string SlowText = "The TV guide server took too long to answer.";
    public const string BadAddressText = "That isn't a valid guide address.";

    public static async Task<SourceStreams.Opened> OpenAsync(HttpClient http, EpgSource source, string userAgent, EpgTimeouts timeouts,
        TimeProvider time, CancellationToken ct)
    {
        if (source.IsFile)
        {
            return await SourceStreams.OpenFileAsync(source.Location, ct).ConfigureAwait(false);
        }

        HttpResponseMessage response;
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (TimeLimit.After(wait, timeouts.FirstByte, time))
        {
            try
            {
                // Built inside the try: a malformed address throws here (UriFormatException) and must read as a bad address.
                using var request = new HttpRequestMessage(HttpMethod.Get, source.Location);
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new SourceException(SyncErrorKind.Unreachable, UnreachableText, ex);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new SourceException(SyncErrorKind.Timeout, SlowText, ex);
            }
            catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
            {
                throw new SourceException(SyncErrorKind.InvalidFormat, BadAddressText, ex);
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            var status = response.StatusCode;
            response.Dispose();
            throw status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    new SourceException(SyncErrorKind.AuthFailed, $"The TV guide server refused the request (HTTP {code}).", httpStatus: code),
                HttpStatusCode.NotFound =>
                    new SourceException(SyncErrorKind.Unreachable, "The TV guide address wasn't found (HTTP 404).", httpStatus: code),
                _ => new SourceException(SyncErrorKind.Unreachable, $"The TV guide server answered HTTP {code}.", httpStatus: code),
            };
        }

        try
        {
            var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var owned = new SourceStreams.ResponseOwningStream(body, response);
            var idle = new IdleTimeoutStream(owned, timeouts.FirstByte, timeouts.Idle, null, time);
            return await SourceStreams.WrapAsync(idle, response.Content.Headers.ContentLength, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            response.Dispose();
            throw new SourceException(SyncErrorKind.Unreachable, UnreachableText, ex);
        }
        catch (TimeoutException ex)
        {
            response.Dispose();
            throw new SourceException(SyncErrorKind.Timeout, SlowText, ex);
        }
    }
}

/// <summary>
/// Reads through to <paramref name="inner"/> with a fixed token when the caller passes none. <c>XmlReader</c>'s async reads
/// pass no token, so without this a stalled body would ignore cancellation, the profile stop and the overall limit until
/// the idle timer fires.
/// </summary>
internal sealed class TokenStream(Stream inner, CancellationToken token) : SourceStreams.ReadOnlyStream
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        inner.ReadAsync(buffer, ct.CanBeCanceled ? ct : token);

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
