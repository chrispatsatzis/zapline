using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Zapline.Core.Sources.M3u;

/// <summary>Spec §4.2 stable item keys.</summary>
public static partial class ItemKeys
{
    public static string LiveKey(string? tvgId, string name, string url) =>
        !string.IsNullOrWhiteSpace(tvgId)
            ? tvgId.Trim() + "|" + name
            : "u:" + Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(NormalizeUrl(url))));

    /// <summary>A movie's key: its normalized URL (the account and volatile parameters removed), so re-syncs keep it.</summary>
    public static string MovieKey(string url) =>
        "u:" + Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(NormalizeUrl(url))));

    private static readonly FrozenSet<string> VideoContainers = FrozenSet.ToFrozenSet(
        ["mp4", "mkv", "avi", "mov", "m4v", "ts", "m2ts", "webm", "flv", "wmv", "mpg", "mpeg", "3gp", "ogv"], StringComparer.Ordinal);

    /// <summary>The video container named by the URL path's extension ("mkv"), or null (no extension, or not a video one such as "php").</summary>
    public static string? ContainerOf(string url)
    {
        var q = url.IndexOfAny(['?', '#']);
        var path = q >= 0 ? url[..q] : url;
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        if (dot <= slash || dot == path.Length - 1)
        {
            return null;
        }

        var ext = path[(dot + 1)..].ToLowerInvariant();
        return VideoContainers.Contains(ext) ? ext : null;
    }

    /// <summary>A release year written as "(1995)" or "[1995]" in a title.</summary>
    public static int? YearOf(string name)
    {
        var m = YearInName().Match(name);
        return m.Success ? int.Parse(m.Groups["y"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    [GeneratedRegex(@"[\(\[](?<y>(?:19|20)\d{2})[\)\]]", RegexOptions.CultureInvariant)]
    private static partial Regex YearInName();

    /// <summary>
    /// Strips userinfo and fragment, and the query unless it distinguishes streams (secret and expiring params dropped, the rest sorted); lower-cases scheme and host; reduces Xtream-shaped
    /// <c>/[live|movie|series/]{user}/{pass}/{id}[.ext]</c> paths to <c>/{kind}/{id}</c>.
    /// </summary>
    public static string NormalizeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url.Split('?', '#')[0];
        }

        var path = uri.AbsolutePath;
        var m = XtreamPath().Match(path);
        if (m.Success)
        {
            var kind = m.Groups["kind"].Success ? m.Groups["kind"].Value : "live";
            path = "/" + kind + "/" + m.Groups["id"].Value;
        }
        else
        {
            path += StableQuery(uri.Query); // /play.php?id=5 and ?id=6 are different channels
        }

        var port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return uri.Scheme.ToLowerInvariant() + "://" + uri.Host.ToLowerInvariant() + port + path;
    }

    private static readonly HashSet<string> VolatileParams =
        new(["token", "username", "password", "auth", "expires", "sig", "e", "st"], StringComparer.OrdinalIgnoreCase);

    private static string StableQuery(string query)
    {
        var kept = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(kv => !VolatileParams.Contains(kv.Split('=', 2)[0]))
            .OrderBy(kv => kv, StringComparer.Ordinal)
            .ToList();
        return kept.Count == 0 ? "" : "?" + string.Join('&', kept);
    }

    public static bool IsVod(string url)
    {
        var q = url.IndexOfAny(['?', '#']);
        var path = q >= 0 ? url[..q] : url;
        return path.Contains("/movie/", StringComparison.OrdinalIgnoreCase)
               || path.Contains("/series/", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^/(?:(?<kind>live|movie|series)/)?[^/]+/[^/]+/(?<id>\d+)(?:\.[A-Za-z0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex XtreamPath();
}

/// <summary>Spec §4.2 duplicates: append the group, then an occurrence index.</summary>
public sealed class KeyDeduper
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public string Unique(string key, string group)
    {
        if (_seen.Add(key))
        {
            return key;
        }

        var withGroup = key + "|" + group;
        if (_seen.Add(withGroup))
        {
            return withGroup;
        }

        for (var n = 2; ; n++)
        {
            var candidate = withGroup + "#" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_seen.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
