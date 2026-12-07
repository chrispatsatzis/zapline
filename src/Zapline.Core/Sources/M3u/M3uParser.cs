using System.Runtime.CompilerServices;
using System.Text;

namespace Zapline.Core.Sources.M3u;

/// <summary>
/// Line-based streaming M3U reader (spec §4.2). Never buffers the file; tolerant of bad lines (skipped + counted).
/// </summary>
public static partial class M3uParser
{
    public static async IAsyncEnumerable<M3uEntry> ParseAsync(
        Stream stream, M3uParseStats stats, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16);
        Pending? pending = null;
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            var span = line.AsSpan().Trim();
            if (span.IsEmpty)
            {
                continue;
            }

            if (span[0] == '#')
            {
                if (span.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
                {
                    stats.LooksLikeM3u = true;
                    stats.TvgUrl ??= HeaderTvgUrl(line);
                }
                else if (span.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    if (pending?.HasExtinf == true)
                    {
                        stats.Skipped++; // previous #EXTINF never got a URL
                    }

                    var parsed = ParseExtinf(span[8..]);
                    if (parsed is null)
                    {
                        stats.Skipped++;
                        pending = null;
                    }
                    else
                    {
                        stats.LooksLikeM3u = true;
                        // Lines that came before this #EXTINF (#EXTGRP, #EXTVLCOPT) belong to the same entry.
                        var before = pending?.HasExtinf == false ? pending : null;
                        pending = parsed with
                        {
                            ExtGrp = before?.ExtGrp,
                            UserAgent = before?.UserAgent,
                            Referrer = before?.Referrer,
                        };
                    }
                }
                else if (span.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
                {
                    pending = (pending ?? Pending.Empty) with { ExtGrp = span[8..].Trim().ToString() };
                }
                else if (span.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
                {
                    var opt = span[11..].Trim();
                    if (opt.StartsWith("http-user-agent=", StringComparison.OrdinalIgnoreCase))
                    {
                        pending = (pending ?? Pending.Empty) with { UserAgent = opt[16..].ToString() };
                    }
                    else if (opt.StartsWith("http-referrer=", StringComparison.OrdinalIgnoreCase))
                    {
                        pending = (pending ?? Pending.Empty) with { Referrer = opt[14..].ToString() };
                    }
                }

                continue;
            }

            if (!LooksLikeUrl(span))
            {
                stats.Skipped++;
                pending = null;
                continue;
            }

            var url = span.ToString();
            var p = pending ?? Pending.Empty;
            var name = !string.IsNullOrWhiteSpace(p.Name) ? p.Name!
                : !string.IsNullOrWhiteSpace(p.TvgName) ? p.TvgName!
                : LastSegment(url);
            yield return new M3uEntry(name, url, Blank(p.TvgId), Blank(p.TvgName), Blank(p.TvgLogo), Blank(p.GroupTitle),
                Blank(p.TvgChno), Blank(p.ExtGrp), Blank(p.UserAgent), Blank(p.Referrer));
            pending = null;
        }

        if (pending?.HasExtinf == true)
        {
            stats.Skipped++;
            stats.EndedWithoutUrl = true;
        }
    }

    private sealed record Pending(
        bool HasExtinf, string? Name, string? TvgId, string? TvgName, string? TvgLogo, string? GroupTitle,
        string? TvgChno, string? ExtGrp, string? UserAgent, string? Referrer)
    {
        public static readonly Pending Empty = new(false, null, null, null, null, null, null, null, null, null);
    }

    /// <summary>
    /// <c>-1 key="v" key2=v2,Display, Name</c>. The display name is everything after the FIRST comma outside quotes
    /// (the attributes end there), so names may contain commas and stray quotes. Null if there is none (malformed).
    /// </summary>
    private static Pending? ParseExtinf(ReadOnlySpan<char> body)
    {
        var firstComma = -1;
        var inQuotes = false;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (c == ',' && !inQuotes)
            {
                firstComma = i;
                break;
            }
        }

        if (firstComma < 0)
        {
            return null;
        }

        var name = body[(firstComma + 1)..].Trim().ToString();
        var attrs = body[..firstComma];
        string? tvgId = null, tvgName = null, tvgLogo = null, group = null, chno = null;
        var pos = 0;

        // Skip the duration token.
        while (pos < attrs.Length && !char.IsWhiteSpace(attrs[pos]))
        {
            pos++;
        }

        while (pos < attrs.Length)
        {
            while (pos < attrs.Length && char.IsWhiteSpace(attrs[pos]))
            {
                pos++;
            }

            var keyStart = pos;
            while (pos < attrs.Length && attrs[pos] != '=' && !char.IsWhiteSpace(attrs[pos]))
            {
                pos++;
            }

            var key = attrs[keyStart..pos];
            if (pos >= attrs.Length || attrs[pos] != '=')
            {
                continue; // a bare token, ignore
            }

            pos++; // '='
            string value;
            if (pos < attrs.Length && attrs[pos] == '"')
            {
                var end = attrs[(pos + 1)..].IndexOf('"');
                if (end < 0)
                {
                    value = attrs[(pos + 1)..].ToString();
                    pos = attrs.Length;
                }
                else
                {
                    value = attrs.Slice(pos + 1, end).ToString();
                    pos += end + 2;
                }
            }
            else
            {
                var start = pos;
                while (pos < attrs.Length && !char.IsWhiteSpace(attrs[pos]))
                {
                    pos++;
                }

                value = attrs[start..pos].ToString();
            }

            if (key.Equals("tvg-id", StringComparison.OrdinalIgnoreCase))
            {
                tvgId = value;
            }
            else if (key.Equals("tvg-name", StringComparison.OrdinalIgnoreCase))
            {
                tvgName = value;
            }
            else if (key.Equals("tvg-logo", StringComparison.OrdinalIgnoreCase))
            {
                tvgLogo = value;
            }
            else if (key.Equals("group-title", StringComparison.OrdinalIgnoreCase))
            {
                group = value;
            }
            else if (key.Equals("tvg-chno", StringComparison.OrdinalIgnoreCase))
            {
                chno = value;
            }
        }

        return new Pending(true, name, tvgId, tvgName, tvgLogo, group, chno, null, null, null);
    }

    private static bool LooksLikeUrl(ReadOnlySpan<char> s)
    {
        var sep = s.IndexOf("://", StringComparison.Ordinal);
        if (sep <= 0)
        {
            return false;
        }

        foreach (var c in s[..sep])
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
            {
                return false;
            }
        }

        return s.Length > sep + 3;
    }

    private static string LastSegment(string url)
    {
        var path = url.Split('?', '#')[0].TrimEnd('/');
        var slash = path.LastIndexOf('/');
        return slash >= 0 && slash < path.Length - 1 ? path[(slash + 1)..] : url;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    internal static string? HeaderTvgUrl(string line)
    {
        var m = TvgUrl().Match(line);
        if (!m.Success)
        {
            return null;
        }

        var value = m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["u"].Value;
        var first = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrEmpty(first) ? null : first;
    }

    [System.Text.RegularExpressions.GeneratedRegex("(?i)\\b(?:url-tvg|x-tvg-url)\\s*=\\s*(?:\"(?<q>[^\"]*)\"|(?<u>\\S+))")]
    private static partial System.Text.RegularExpressions.Regex TvgUrl();
}
