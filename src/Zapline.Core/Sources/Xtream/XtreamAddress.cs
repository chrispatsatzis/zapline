using System.Text.RegularExpressions;

namespace Zapline.Core.Sources.Xtream;

/// <summary>What the user typed or pasted, normalized: server base (scheme://host[:port][/path], no trailing
/// slash) plus any credentials found in it.</summary>
public sealed partial record XtreamAddress(string Server, string? Username, string? Password)
{
    private static readonly string[] ApiFiles = ["get.php", "player_api.php", "xmltv.php", "panel_api.php"];

    public static bool TryParse(string? input, out XtreamAddress? address)
    {
        address = null;
        var text = input?.Trim() ?? "";
        if (text.Length == 0 || text.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        // http://user:pass@host userinfo (a provider URL pasted with its login).
        string? user = null, pass = null;
        if (uri.UserInfo.Length > 0)
        {
            var colon = uri.UserInfo.IndexOf(':');
            user = Unescape(colon < 0 ? uri.UserInfo : uri.UserInfo[..colon]);
            pass = colon < 0 ? null : Unescape(uri.UserInfo[(colon + 1)..]);
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var basePath = segments;

        var apiIndex = Array.FindIndex(segments, s => ApiFiles.Contains(s, StringComparer.OrdinalIgnoreCase));
        if (apiIndex >= 0)
        {
            var query = ParseQuery(uri.Query);
            if (query.TryGetValue("username", out var qu))
            {
                user = qu;
            }

            if (query.TryGetValue("password", out var qp))
            {
                pass = qp;
            }

            basePath = segments[..apiIndex];
        }
        else if (segments.Length >= 4 && segments[^4] is "live" or "movie" or "series" && IsStreamId(segments[^1]))
        {
            (user, pass) = (Unescape(segments[^3]), Unescape(segments[^2]));
            basePath = segments[..^4];
        }
        else if (segments.Length >= 3 && IsStreamId(segments[^1]))
        {
            // Short form, optionally behind a panel sub-path: /panel/user/pass/id.
            (user, pass) = (Unescape(segments[^3]), Unescape(segments[^2]));
            basePath = segments[..^3];
        }

        var port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var path = basePath.Length == 0 ? "" : "/" + string.Join('/', basePath);
        address = new XtreamAddress(uri.Scheme + "://" + uri.Host.ToLowerInvariant() + port + path,
            string.IsNullOrEmpty(user) ? null : user, string.IsNullOrEmpty(pass) ? null : pass);
        return true;
    }

    /// <summary>A provider "M3U URL" that is really Xtream (get.php with credentials): offer the API instead.</summary>
    public static bool IsXtreamPlaylistUrl(string? url) =>
        TryParse(url, out var a) && a!.Username is not null && a.Password is not null
        && url!.Contains("get.php", StringComparison.OrdinalIgnoreCase);

    private static bool IsStreamId(string segment) => StreamId().IsMatch(segment);

    private static string Unescape(string s) => Uri.UnescapeDataString(s);

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0)
            {
                result[Unescape(pair[..eq])] = Unescape(pair[(eq + 1)..].Replace('+', ' '));
            }
        }

        return result;
    }

    [GeneratedRegex(@"^\d+(\.[A-Za-z0-9]+)?$")]
    private static partial Regex StreamId();
}
