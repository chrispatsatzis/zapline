using System.Text.RegularExpressions;

namespace Zapline.Core.Sources;

/// <summary>
/// Credential masking for anything a human or a log can see (spec §4.7, §7.3; user rule: the password is never
/// shown). Xtream path segments, credential-like query values and URL userinfo become ***.
/// </summary>
public static partial class Redact
{
    public const string Mask = "***";
    private static readonly char[] TrailingPunctuation = ['.', ',', ';', ':', ')', ']', '}', '\'', '"', '!'];

    public static string Url(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return "";
        }

        var s = UserInfo().Replace(url, m => m.Groups["scheme"].Value + Mask + "@");
        s = KindPath().Replace(s, m => "/" + m.Groups["kind"].Value + "/" + Mask + "/" + Mask + "/");
        s = ShortPath().Replace(s, m => m.Groups["host"].Value + "/" + Mask + "/" + Mask + "/" + m.Groups["id"].Value);
        s = SecretQuery().Replace(s, m => m.Groups["key"].Value + "=" + Mask);
        return s;
    }

    /// <summary>Masks every URL in <paramref name="text"/>, plus any literal secret given.</summary>
    public static string Text(string? text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var s = AnyUrl().Replace(text, m =>
        {
            // Sentence punctuation after a URL is not part of it, and must not stop the masking.
            var url = m.Value.TrimEnd(TrailingPunctuation);
            return Url(url) + m.Value[url.Length..];
        });
        // Longest first: a secret that is a prefix of another would otherwise leave the rest of the longer one visible.
        foreach (var secret in secrets.Where(x => !string.IsNullOrEmpty(x)).OrderByDescending(x => x!.Length))
        {
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            // Escaped form first: it can contain the raw form's characters (e.g. %40 for @).
            var escaped = Uri.EscapeDataString(secret);
            if (escaped != secret)
            {
                s = s.Replace(escaped, Mask, StringComparison.Ordinal);
            }

            s = s.Replace(secret, Mask, StringComparison.Ordinal);
        }

        return s;
    }

    [GeneratedRegex(@"(?<scheme>[a-z][a-z0-9+.-]*://)[^/@\s]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"/(?<kind>live|movie|series|timeshift)/[^/\s?#]+/[^/\s?#]+/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KindPath();

    // http://host[:port][/panel]/user/pass/123[.ext] — user/pass/id are the last three segments, the id numeric.
    [GeneratedRegex(@"(?<host>[a-z][a-z0-9+.-]*://[^/\s]+(?:/[^/\s?#]+)*?)/(?!\*\*\*/)[^/\s?#]+/[^/\s?#]+/(?<id>\d+(?:\.[a-z0-9]+)?)(?=$|[?#\s])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortPath();

    [GeneratedRegex(@"(?<=[?&;])(?<key>[^=&#\s]*(?:user|pass|token|auth|key|sig)[^=&#\s]*)=[^&#\s]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretQuery();

    [GeneratedRegex(@"[a-z][a-z0-9+.-]*://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnyUrl();
}
