using System.Globalization;
using System.Net;
using System.Text.Json;
using Zapline.Core.Models;
using Zapline.Core.Sources.M3u;

namespace Zapline.Core.Sources.Xtream;

/// <summary>
/// Login request timeout; the (generous) overall timeout of one catalog call; <paramref name="Idle"/>, how long a
/// catalog body may go silent once bytes have started to flow (45 s); and <paramref name="FirstByte"/>, how long the
/// server may take to start answering (6 min: real panels generate a big category server-side before sending a byte).
/// </summary>
public sealed record XtreamTimeouts(TimeSpan Login, TimeSpan Catalog, TimeSpan? Idle = null, TimeSpan? FirstByte = null)
{
    public static readonly XtreamTimeouts Default = new(TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(10));

    public TimeSpan IdleOrDefault => Idle ?? TimeSpan.FromSeconds(45);

    public TimeSpan FirstByteOrDefault => FirstByte ?? TimeSpan.FromMinutes(6);
}

public sealed record XtreamAccount(
    string Status,
    DateTimeOffset? ExpiresAt,
    int? MaxConnections,
    int? ActiveConnections,
    bool IsTrial,
    IReadOnlyList<string> AllowedFormats)
{
    /// <summary>m3u8 when the account allows it, else ts (user decision; editable per profile).</summary>
    public LiveFormat PreferredFormat =>
        AllowedFormats.Contains("m3u8", StringComparer.OrdinalIgnoreCase) ? LiveFormat.M3u8 : LiveFormat.Ts;
}

public sealed record XtreamCategory(string Id, string Name);

/// <summary>One element of a live, VOD or series list. <paramref name="Id"/> is stream_id (live, movies) or series_id.</summary>
public sealed record XtreamItem(
    string Id,
    int? Number,
    string Name,
    string? Logo,
    string? EpgId,
    string? CategoryId,
    IReadOnlyList<string> CategoryIds,
    string? ContainerExtension = null,
    double? Rating = null,
    int? Year = null,
    long? Added = null,
    long? LastModified = null);

/// <summary>
/// player_api.php client (spec §4.3, live, VOD and series lists). Never logs or returns the password; every message is fixed text.
/// Catalog arrays are streamed element by element (DeserializeAsyncEnumerable), so a 25k-channel response is never
/// held as one document.
/// </summary>
public sealed class XtreamClient(
    HttpClient http, string server, string username, string password, string userAgent,
    XtreamTimeouts? timeouts = null, TimeProvider? time = null)
{
    public const string NotReachable = "Server not reachable.";

    // 9999-12-31T23:59:59Z: the largest value DateTimeOffset.FromUnixTimeSeconds accepts. Panels send junk such as
    // 4102444800000 or 0 for "never expires"; anything outside (0, max] means no expiry.
    private const long MaxUnixSeconds = 253402300799;
    private readonly XtreamTimeouts _timeouts = timeouts ?? XtreamTimeouts.Default;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<XtreamAccount> AuthenticateAsync(CancellationToken ct)
    {
        using var doc = await GetDocumentAsync(null, null, _timeouts.Login, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("user_info", out var info)
            || info.ValueKind != JsonValueKind.Object || XtreamJson.Long(info, "auth") != 1)
        {
            throw new SourceException(SyncErrorKind.AuthFailed, "Wrong username or password.");
        }

        var status = XtreamJson.Str(info, "status") ?? "Active";
        if (!status.Equals("Active", StringComparison.OrdinalIgnoreCase))
        {
            throw new SourceException(SyncErrorKind.AccountExpired, $"Account status: {status}.");
        }

        DateTimeOffset? expires = XtreamJson.Long(info, "exp_date") is { } exp and > 0 and <= MaxUnixSeconds ? DateTimeOffset.FromUnixTimeSeconds(exp) : null;
        if (expires is { } e && e <= _time.GetUtcNow())
        {
            throw new SourceException(SyncErrorKind.AccountExpired,
                "Subscription expired on " + e.ToString("d MMM yyyy", CultureInfo.InvariantCulture) + ".");
        }

        return new XtreamAccount(status, expires, XtreamJson.Int(info, "max_connections"), XtreamJson.Int(info, "active_cons"),
            XtreamJson.Long(info, "is_trial") == 1, XtreamJson.StrArray(info, "allowed_output_formats"));
    }

    public async Task<IReadOnlyList<XtreamCategory>> GetLiveCategoriesAsync(CancellationToken ct)
    {
        var list = new List<XtreamCategory>();
        await ReadLiveCategoriesAsync(list, null, ct).ConfigureAwait(false);
        return list;
    }

    /// <summary>
    /// Streams get_live_categories into <paramref name="into"/>. On a failure (the body breaks off, a stall) the
    /// categories already parsed stay in the list and a <see cref="SourceException"/> is thrown.
    /// </summary>
    public Task ReadLiveCategoriesAsync(ICollection<XtreamCategory> into, Action<long>? onBytes, CancellationToken ct) =>
        ReadLiveCategoriesAsync(c =>
        {
            into.Add(c);
            return ValueTask.CompletedTask;
        }, onBytes, ct);

    public Task ReadLiveCategoriesAsync(Func<XtreamCategory, ValueTask> onItem, Action<long>? onBytes, CancellationToken ct) =>
        ReadCategoriesAsync(XtreamKind.Live, onItem, onBytes, ct);

    /// <summary>
    /// Streams the kind's category list, handing each category to <paramref name="onItem"/> as soon as it is parsed (a slow
    /// server trickles the list over a minute or more). A failure (the body breaks off, a stall) throws a
    /// <see cref="SourceException"/> after the categories already parsed have been delivered.
    /// </summary>
    public async Task ReadCategoriesAsync(XtreamKind kind, Func<XtreamCategory, ValueTask> onItem, Action<long>? onBytes, CancellationToken ct)
    {
        await ReadBodyAsync(kind.CategoriesAction, null, onBytes, ct, async (stream, first, token) =>
        {
            if (first is not ('[' or '{'))
            {
                if (kind.Kind != ItemKind.Live)
                {
                    return; // login worked: a provider without VOD or series answers null, "" or a page instead of a list: zero categories
                }

                throw new SourceException(SyncErrorKind.Unreachable, NotReachable);
            }

            if (first == '{')
            {
                return; // an object where the list belongs: no categories
            }

            await foreach (var e in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: token)
                               .ConfigureAwait(false))
            {
                if (XtreamJson.Str(e, "category_id") is { } id)
                {
                    await onItem(new XtreamCategory(id, XtreamJson.Str(e, "category_name") ?? "Category " + id)).ConfigureAwait(false);
                }
            }
        }, kind.ListText).ConfigureAwait(false);
    }

    public Task<int> ReadLiveStreamsAsync(string? categoryId, Func<XtreamItem, ValueTask> onItem, CancellationToken ct,
        Action<long>? onBytes = null, TimeSpan? firstByte = null) =>
        ReadItemsAsync(XtreamKind.Live, categoryId, onItem, ct, onBytes, firstByte);

    /// <summary>
    /// Streams a live, VOD or series list (all, or one category) into <paramref name="onItem"/>. Returns the number of
    /// malformed items skipped. A non-array body yields nothing. Every failure is a <see cref="SourceException"/>.
    /// </summary>
    public async Task<int> ReadItemsAsync(XtreamKind kind, string? categoryId, Func<XtreamItem, ValueTask> onItem, CancellationToken ct,
        Action<long>? onBytes = null, TimeSpan? firstByte = null)
    {
        var skipped = 0;
        await ReadBodyAsync(ApiUrl(kind.ItemsAction, categoryId), onBytes, ct, async (stream, first, token) =>
        {
            if (first == '<')
            {
                throw new SourceException(SyncErrorKind.Unreachable, NotReachable);
            }

            if (first != '[')
            {
                return;
            }

            await foreach (var e in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: token)
                               .ConfigureAwait(false))
            {
                if (ParseItem(kind, e) is { } item)
                {
                    await onItem(item).ConfigureAwait(false);
                }
                else
                {
                    skipped++;
                }
            }
        }, firstByte, kind.ListText).ConfigureAwait(false);
        return skipped;
    }

    internal static XtreamItem? ParseItem(XtreamKind kind, JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || XtreamJson.Str(e, kind.IdField) is not { } id)
        {
            return null;
        }

        var name = XtreamJson.Str(e, "name") ?? "Stream " + id;
        var ids = XtreamJson.StrArray(e, "category_ids");
        var category = XtreamJson.Str(e, "category_id");
        if (kind.Kind == ItemKind.Live)
        {
            return new XtreamItem(id, XtreamJson.Int(e, "num"), name, XtreamJson.Str(e, "stream_icon"), XtreamJson.Str(e, "epg_channel_id"),
                category, ids);
        }

        var logo = XtreamJson.Str(e, kind.Kind == ItemKind.Series ? "cover" : "stream_icon");
        var item = new XtreamItem(id, XtreamJson.Int(e, "num"), name, string.IsNullOrWhiteSpace(logo) ? null : logo, null, category, ids,
            Rating: Rating(e), Year: Year(e));
        return kind.Kind == ItemKind.Series
            ? item with { LastModified = XtreamJson.Long(e, "last_modified") is > 0 and var m ? m : null }
            : item with
            {
                ContainerExtension = XtreamJson.Str(e, "container_extension"),
                Added = XtreamJson.Long(e, "added") is > 0 and var a ? a : null,
            };
    }

    private static double? Rating(JsonElement e)
    {
        if (double.TryParse(XtreamJson.Str(e, "rating"), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r > 0)
        {
            return Math.Round(r, 2);
        }

        return double.TryParse(XtreamJson.Str(e, "rating_5based"), NumberStyles.Float, CultureInfo.InvariantCulture, out var five) && five > 0
            ? Math.Round(five * 2, 2)
            : null;
    }

    private static int? Year(JsonElement e)
    {
        if (XtreamJson.Int(e, "year") is >= 1900 and <= 2100 and var y)
        {
            return y;
        }

        foreach (var field in new[] { "releaseDate", "release_date", "releasedate" })
        {
            var text = XtreamJson.Str(e, field);
            if (text is { Length: >= 4 } && int.TryParse(text.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
                && year is >= 1900 and <= 2100)
            {
                return year;
            }
        }

        return null;
    }

    /// <summary>
    /// The account's M3U export (<c>get.php</c>, <c>type=m3u_plus</c>), parsed as it streams. Throws
    /// <see cref="SourceException"/> on any failure, including a body that breaks off. A body that merely ends early
    /// without an error is the caller's to judge (<see cref="M3uParseStats.EndedWithoutUrl"/>, the entry count).
    /// </summary>
    public async Task<M3uParseStats> ReadM3uExportAsync(LiveFormat format, Func<M3uEntry, ValueTask> onEntry, Action<long>? onBytes,
        CancellationToken ct)
    {
        var stats = new M3uParseStats();
        var url = $"{server}/get.php?username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}"
                  + "&type=m3u_plus&output=" + (format == LiveFormat.M3u8 ? "m3u8" : "ts");
        await ReadBodyAsync(url, onBytes, ct, async (stream, first, token) =>
        {
            if (first != '#')
            {
                throw new SourceException(SyncErrorKind.InvalidFormat, "The playlist export is not a playlist.");
            }

            await foreach (var entry in M3uParser.ParseAsync(stream, stats, token).ConfigureAwait(false))
            {
                await onEntry(entry).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        return stats;
    }

    private Task ReadBodyAsync(string action, string? categoryId, Action<long>? onBytes, CancellationToken ct,
        Func<Stream, int, CancellationToken, Task> read, string listText = "channel list") =>
        ReadBodyAsync(ApiUrl(action, categoryId), onBytes, ct, read, listText: listText);

    /// <summary>
    /// One catalog request: the overall timeout, a first-byte limit, then an idle limit between bytes. Every failure is
    /// a <see cref="SourceException"/>. A <paramref name="firstByteOverride"/> (a big category on a slow panel) replaces the
    /// first-byte limit and extends the overall one by the same amount.
    /// </summary>
    private async Task ReadBodyAsync(string url, Action<long>? onBytes, CancellationToken ct,
        Func<Stream, int, CancellationToken, Task> read, TimeSpan? firstByteOverride = null, string listText = "channel list")
    {
        var firstByte = firstByteOverride ?? _timeouts.FirstByteOrDefault;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var overall = TimeLimit.After(timeout, firstByteOverride is null ? _timeouts.Catalog : _timeouts.Catalog + firstByte, _time);
        try
        {
            using var response = await SendUrlAsync(url, firstByte, timeout.Token).ConfigureAwait(false);
            await using var raw = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var idle = new IdleTimeoutStream(raw, firstByte, _timeouts.IdleOrDefault, onBytes, _time);
            var (stream, first) = await SourceStreams.SniffAsync(idle, timeout.Token).ConfigureAwait(false);
            await using var _ = stream.ConfigureAwait(false);
            await read(stream, first, timeout.Token).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, NotReachable, ex);
        }
        catch (IOException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, NotReachable, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, NotReachable, ex);
        }
        catch (TimeoutException ex)
        {
            throw new SourceException(SyncErrorKind.Timeout, "The server stopped sending data.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SourceException(SyncErrorKind.Timeout, $"The server took too long to send the {listText}.", ex);
        }
    }

    private async Task<JsonDocument> GetDocumentAtAsync(string url, TimeSpan limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var overall = TimeLimit.After(timeout, limit, _time);
        try
        {
            using var response = await SendUrlAsync(url, null, timeout.Token).ConfigureAwait(false);
            await using var raw = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var (stream, first) = await SourceStreams.SniffAsync(raw, timeout.Token).ConfigureAwait(false);
            await using var _ = stream.ConfigureAwait(false);
            if (first is not ('{' or '['))
            {
                throw new SourceException(SyncErrorKind.Unreachable, NotReachable);
            }

            return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, NotReachable, ex);
        }
        catch (IOException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, NotReachable, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, NotReachable, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SourceException(SyncErrorKind.Timeout, "The server took too long to answer.", ex);
        }
    }

    private Task<JsonDocument> GetDocumentAsync(string? action, string? categoryId, TimeSpan limit, CancellationToken ct) =>
        GetDocumentAtAsync(ApiUrl(action, categoryId), limit, ct);

    /// <summary>Spec §4.3 lazy movie details. The URL carries the account: it is built here and never stored or logged.</summary>
    public async Task<XtreamVodInfo> GetVodInfoAsync(string vodId, CancellationToken ct)
    {
        using var doc = await GetDocumentAtAsync(ApiUrl("get_vod_info", null) + "&vod_id=" + Uri.EscapeDataString(vodId), _timeouts.Login, ct)
            .ConfigureAwait(false);
        return XtreamDetails.ParseVod(doc.RootElement);
    }

    public async Task<XtreamSeriesInfo> GetSeriesInfoAsync(string seriesId, CancellationToken ct)
    {
        using var doc = await GetDocumentAtAsync(ApiUrl("get_series_info", null) + "&series_id=" + Uri.EscapeDataString(seriesId), _timeouts.Login, ct)
            .ConfigureAwait(false);
        return XtreamDetails.ParseSeries(doc.RootElement);
    }

    private string ApiUrl(string? action, string? categoryId) =>
        $"{server}/player_api.php?username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}"
        + (action is null ? "" : "&action=" + action)
        + (categoryId is null ? "" : "&category_id=" + Uri.EscapeDataString(categoryId));

    private Task<HttpResponseMessage> SendAsync(string? action, string? categoryId, CancellationToken ct) =>
        SendUrlAsync(ApiUrl(action, categoryId), null, ct);

    private async Task<HttpResponseMessage> SendUrlAsync(string url, TimeSpan? firstByte, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var armed = firstByte is { } limit ? TimeLimit.After(wait, limit, _time) : default;

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, wait.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new SourceException(SyncErrorKind.Unreachable, NotReachable, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && wait.IsCancellationRequested)
        {
            throw new SourceException(SyncErrorKind.Timeout, "The server took too long to answer.", ex);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var code = response.StatusCode;
        response.Dispose();
        // 403 is treated as a login problem, but a geo or user-agent block can also answer 403.
        throw code is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? new SourceException(SyncErrorKind.AuthFailed, "Wrong username or password.", httpStatus: (int)code)
            : new SourceException(SyncErrorKind.Unreachable, NotReachable, httpStatus: (int)code);
    }
}
