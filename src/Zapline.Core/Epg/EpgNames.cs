using System.Text;
using System.Text.RegularExpressions;
using Zapline.Core.Storage;

namespace Zapline.Core.Epg;

/// <summary>
/// Spec §4.4 name normalization (case and diacritics folded, quality suffixes removed, punctuation and whitespace
/// collapsed) plus deviation 2: more quality tokens, and a second key without a leading country prefix.
/// </summary>
public static partial class EpgNames
{
    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "hd", "fhd", "uhd", "hd+", "fhd+", "uhd+", "x264", "4k", "8k", "sd", "hq", "hevc", "h264", "h265", "x265", "hdr", "raw", "fps",
        "480p", "576p", "720p", "1080p", "1080i", "2160p", "3840p", "4320p",
    };

    public static string Normalize(string? name)
    {
        var folded = TextFold.Fold(name ?? "");
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in folded)
        {
            if (char.IsLetterOrDigit(ch) || ch == '+')
            {
                current.Append(ch);
            }
            else
            {
                Flush(current, words);
            }
        }

        Flush(current, words);
        return string.Join(' ', words);
    }

    /// <summary>The full key, then (when different and not empty) the key without a leading country prefix.</summary>
    public static IEnumerable<string> Keys(string? name)
    {
        var full = Normalize(name);
        if (full.Length > 0)
        {
            yield return full;
        }

        var match = CountryPrefix().Match(name ?? "");
        if (match.Success)
        {
            var stripped = Normalize(name![match.Length..]);
            if (stripped.Length > 0 && stripped != full)
            {
                yield return stripped;
            }
        }
    }

    /// <summary>"1080p50", "2160p60": a resolution with a frame rate.</summary>
    [GeneratedRegex(@"^\d{3,4}p\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex FrameRateResolution();

    private static void Flush(StringBuilder current, List<string> words)
    {
        if (current.Length == 0)
        {
            return;
        }

        var word = current.ToString();
        current.Clear();
        if (word == "fps")
        {
            // "60 FPS": the space leaves the number behind
            if (words.Count > 0 && words[^1].All(char.IsAsciiDigit))
            {
                words.RemoveAt(words.Count - 1);
            }

            return;
        }

        if (word is "264" or "265" && words.Count > 0 && words[^1] is "h" or "x")
        {
            words.RemoveAt(words.Count - 1); // "H.264" splits at the dot
            return;
        }

        var isFps = word.EndsWith("fps", StringComparison.Ordinal) && word[..^3].All(char.IsAsciiDigit);
        if (!isFps && !Noise.Contains(word) && !FrameRateResolution().IsMatch(word))
        {
            words.Add(word);
        }
    }

    /// <summary>
    /// A leading "UK:", "[DE]", "(FR)", "|IT|", "┃UK┃", "UK - ", "UK ➜ " or "UK • " (a 2–4 letter code followed by a colon, a
    /// bar, a symbol or arrow, or a dash with a space after it; or a bracketed 2–4 character code). Deliberately loose: any
    /// such prefix is stripped, not only real country codes, so "VIP: Sport 1" and "HD | News" lose their prefix too. That
    /// is harmless because the stripped key is only a fallback (tried after the exact id and the full-name key), and the
    /// matcher refuses it across two different explicit prefixes.
    /// </summary>
    [GeneratedRegex(@"^\s*(?:\[[^\]\s]{2,4}\]|\([^)\s]{2,4}\)|[|┃│¦][^|┃│¦\s]{2,4}[|┃│¦]|[A-Za-z]{2,4}\s*(?:[:|\p{So}\p{Sm}┃│¦•➜➤»]|[-–—]\s))\s*(?:-\s+)?", RegexOptions.CultureInvariant)]
    private static partial Regex CountryPrefix();

    /// <summary>The normalized leading prefix of a name ("uk" for "UK: BBC One"), or null when there is none.</summary>
    public static string? Prefix(string? name)
    {
        var match = CountryPrefix().Match(name ?? "");
        if (!match.Success)
        {
            return null;
        }

        var prefix = Normalize(name![..match.Length]);
        return prefix.Length > 0 ? prefix : null;
    }
}
