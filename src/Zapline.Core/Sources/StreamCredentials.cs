using System.Globalization;
using System.Text.RegularExpressions;
using Zapline.Core.Models;

namespace Zapline.Core.Sources;

/// <summary>
/// Deviation 8 (user rule, stricter than spec §4.7): credentials never sit in plain SQLite. Provider playlists embed
/// the account in every stream URL (<c>/live/u/p/1.ts</c>, <c>/u/p/1</c>, <c>?username=&amp;password=</c>,
/// <c>u:p@host</c>). Before a URL is stored, the pair becomes <c>{zl:u:N}</c>/<c>{zl:p:N}</c> and the pair itself goes
/// to the profile's DPAPI secrets. <see cref="StreamUrls"/> fills it back in at play time. '{' and '}' never
/// appear unescaped in a URL, so a placeholder can't collide with real URL text.
/// </summary>
public static partial class StreamCredentials
{
    /// <summary>
    /// The URL with any embedded username/password replaced by placeholders. New pairs are appended to
    /// <paramref name="pairs"/>; existing indices never change, so URLs stored by an older sync still resolve.
    /// </summary>
    public static string Tokenize(string url, List<StreamCredential> pairs)
    {
        // Each shape is applied to the result of the previous one, so combined shapes (userinfo + path, path + query...)
        // can't leave the other credential behind.
        var s = TokenizeUserInfo(url, pairs);
        s = TokenizePath(s, pairs);
        s = Defensive(s, pairs); // known pairs first, so a repeated password doesn't mint a partial pair
        s = TokenizeQuery(s, pairs);
        return Defensive(s, pairs);
    }

    /// <summary>The playable URL, or null when it refers to a pair that isn't stored (credentials needed).</summary>
    public static string? Fill(string url, IReadOnlyList<StreamCredential> pairs)
    {
        var missing = false;
        var filled = Placeholder().Replace(url, m =>
        {
            var index = int.Parse(m.Groups["i"].Value, CultureInfo.InvariantCulture);
            if (index >= pairs.Count)
            {
                missing = true;
                return m.Value;
            }

            return m.Groups["what"].Value == "u" ? pairs[index].Username : pairs[index].Password;
        });
        return missing ? null : filled;
    }

    private static string TokenizeUserInfo(string url, List<StreamCredential> pairs)
    {
        var m = UserInfo().Match(url);
        return m.Success && !IsPlaceholder(m.Groups["u"].Value) && !IsPlaceholder(m.Groups["p"].Value)
            ? Swap(url, pairs, m.Groups["u"], m.Groups["p"])
            : url;
    }

    private static string TokenizePath(string url, List<StreamCredential> pairs)
    {
        foreach (var pattern in new[] { Timeshift(), KindPath(), ShortPath() })
        {
            var m = pattern.Match(url);
            if (m.Success)
            {
                return IsPlaceholder(m.Groups["u"].Value) || IsPlaceholder(m.Groups["p"].Value)
                    ? url
                    : Swap(url, pairs, m.Groups["u"], m.Groups["p"]);
            }
        }

        return url;
    }

    private static string TokenizeQuery(string url, List<StreamCredential> pairs)
    {
        var user = QueryUser().Match(url);
        var pass = QueryPass().Match(url);
        var u = user.Success && user.Groups["v"].Value.Length > 0 && !IsPlaceholder(user.Groups["v"].Value) ? user.Groups["v"] : null;
        var p = pass.Success && pass.Groups["v"].Value.Length > 0 && !IsPlaceholder(pass.Groups["v"].Value) ? pass.Groups["v"] : null;
        return u is null && p is null ? url : Swap(url, pairs, u, p);
    }

    /// <summary>
    /// Last line of defence: a whole path segment or query value equal to the username or password of any pair known
    /// in this sync (including <c>token=</c>/<c>auth=</c> values, see <see cref="Redact"/>) becomes a placeholder.
    /// </summary>
    private static string Defensive(string url, List<StreamCredential> pairs)
    {
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme <= 0 || pairs.Count == 0)
        {
            return url;
        }

        var pathStart = url.IndexOfAny(['/', '?', '#'], scheme + 3);
        if (pathStart < 0)
        {
            return url;
        }

        var hash = url.IndexOf('#', pathStart);
        var tail = hash >= 0 ? url[hash..] : "";
        var body = hash >= 0 ? url[pathStart..hash] : url[pathStart..];
        var q = body.IndexOf('?', StringComparison.Ordinal);
        var path = q >= 0 ? body[..q] : body;
        var query = q >= 0 ? body[(q + 1)..] : null;

        var newPath = string.Join('/', path.Split('/').Select(seg => Known(seg, pairs)));
        var newQuery = query is null
            ? null
            : string.Join('&', query.Split('&').Select(kv =>
            {
                var eq = kv.IndexOf('=', StringComparison.Ordinal);
                return eq < 0 ? kv : kv[..(eq + 1)] + Known(kv[(eq + 1)..], pairs);
            }));
        return url[..pathStart] + newPath + (newQuery is null ? "" : "?" + newQuery) + tail;
    }

    private static string Known(string value, List<StreamCredential> pairs)
    {
        if (value.Length == 0 || IsPlaceholder(value))
        {
            return value;
        }

        for (var i = 0; i < pairs.Count; i++)
        {
            if (pairs[i].Password == value)
            {
                return "{zl:p:" + i.ToString(CultureInfo.InvariantCulture) + "}";
            }

            if (pairs[i].Username == value)
            {
                return "{zl:u:" + i.ToString(CultureInfo.InvariantCulture) + "}";
            }
        }

        return value;
    }

    private static bool IsPlaceholder(string value) => value.Contains("{zl:", StringComparison.Ordinal);

    /// <summary>Replaces the given groups (either may be null: that half of the pair is then empty).</summary>
    private static string Swap(string url, List<StreamCredential> pairs, Group? user, Group? pass)
    {
        var pair = new StreamCredential(user?.Value ?? "", pass?.Value ?? "");
        var index = pairs.IndexOf(pair);
        if (index < 0)
        {
            pairs.Add(pair);
            index = pairs.Count - 1;
        }

        var i = index.ToString(CultureInfo.InvariantCulture);
        var edits = new List<(Group Group, string Text)>();
        if (user is not null)
        {
            edits.Add((user, "{zl:u:" + i + "}"));
        }

        if (pass is not null)
        {
            edits.Add((pass, "{zl:p:" + i + "}"));
        }

        foreach (var (group, text) in edits.OrderByDescending(e => e.Group.Index))
        {
            url = url[..group.Index] + text + url[(group.Index + group.Length)..];
        }

        return url;
    }

    // Xtream shapes only (last segment a numeric stream id), so /live/news/hd/playlist.m3u8 is left alone.
    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://[^/?#]+(?:/[^/?#]+)*?/(?:live|movie|series)/(?<u>[^/?#]+)/(?<p>[^/?#]+)/\d+(?:\.[a-z0-9]+)?(?:[?#]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KindPath();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://[^/?#]+(?:/[^/?#]+)*?/timeshift/(?<u>[^/?#]+)/(?<p>[^/?#]+)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Timeshift();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://[^/?#]+/(?<u>[^/?#]+)/(?<p>[^/?#]+)/\d+(?:\.[a-z0-9]+)?(?:[?#]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortPath();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://(?<u>[^:/?#@]+):(?<p>[^/?#@]*)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"[?&]username=(?<v>[^&#]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QueryUser();

    [GeneratedRegex(@"[?&]password=(?<v>[^&#]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QueryPass();

    [GeneratedRegex(@"\{zl:(?<what>[up]):(?<i>\d+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
