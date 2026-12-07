using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Zapline.Player;

public enum TrackKind
{
    Audio,
    Subtitle,
}

public sealed record MediaTrack(long Id, TrackKind Kind, string? Language, string? Title, string? Codec, int? Channels, bool IsSelected,
    bool IsDefault, bool IsExternal)
{
    /// <summary>"English · Surround · AC3 5.1", "German · AAC stereo", "Signs · ASS", "Track 4".</summary>
    public string Label
    {
        get
        {
            var parts = new List<string>(3);
            var language = TrackList.LanguageName(Language);
            if (language is not null)
            {
                parts.Add(language);
            }

            if (!string.IsNullOrWhiteSpace(Title) && !string.Equals(Title, language, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(Title.Trim());
            }

            var tech = string.Join(' ', new[] { Codec?.ToUpperInvariant(), ChannelText(Channels) }.Where(s => !string.IsNullOrEmpty(s)));
            if (parts.Count == 0)
            {
                return tech.Length > 0 ? $"Track {Id} · {tech}" : $"Track {Id}";
            }

            if (tech.Length > 0)
            {
                parts.Add(tech);
            }

            return string.Join(" · ", parts);
        }
    }

    private static string? ChannelText(int? channels) => channels switch
    {
        1 => "mono",
        2 => "stereo",
        6 => "5.1",
        8 => "7.1",
        > 0 => channels.Value.ToString(CultureInfo.InvariantCulture) + " ch",
        _ => null,
    };
}

/// <summary>Parses mpv's <c>track-list</c> (read as a JSON string on the player worker, never on the UI thread).</summary>
public static class TrackList
{
    private static readonly ConcurrentDictionary<string, string?> Names = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<MediaTrack> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<MediaTrack>();
            foreach (var t in doc.RootElement.EnumerateArray())
            {
                var kind = Str(t, "type") switch
                {
                    "audio" => TrackKind.Audio,
                    "sub" => TrackKind.Subtitle,
                    _ => (TrackKind?)null,
                };
                if (kind is null || !t.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                list.Add(new MediaTrack(id.GetInt64(), kind.Value, Str(t, "lang"), Str(t, "title"), Str(t, "codec"),
                    t.TryGetProperty("demux-channel-count", out var ch) && ch.ValueKind == JsonValueKind.Number ? ch.GetInt32() : null,
                    Flag(t, "selected"), Flag(t, "default"), Flag(t, "external")));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>"eng"/"en" → "English"; an unknown code is returned as is; null stays null.</summary>
    public static string? LanguageName(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        return Names.GetOrAdd(code.Trim(), c =>
        {
            try
            {
                var culture = c.Length == 3
                    ? CultureInfo.GetCultures(CultureTypes.NeutralCultures).FirstOrDefault(x =>
                        string.Equals(x.ThreeLetterISOLanguageName, c, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Bibliographic(x.ThreeLetterISOLanguageName), c, StringComparison.OrdinalIgnoreCase))
                    : CultureInfo.GetCultureInfo(c);
                return culture is null || culture.Equals(CultureInfo.InvariantCulture) || culture.EnglishName.StartsWith("Unknown", StringComparison.Ordinal)
                    ? c
                    : culture.Parent.Equals(CultureInfo.InvariantCulture) ? culture.EnglishName : culture.Parent.EnglishName;
            }
            catch (CultureNotFoundException)
            {
                return c;
            }
        });
    }

    /// <summary>ISO 639-2/B codes that differ from the /T codes .NET knows (ger/deu, fre/fra, …).</summary>
    private static string Bibliographic(string terminology) => terminology switch
    {
        "deu" => "ger",
        "fra" => "fre",
        "nld" => "dut",
        "ell" => "gre",
        "zho" => "chi",
        "ces" => "cze",
        "ron" => "rum",
        "slk" => "slo",
        "sqi" => "alb",
        "hye" => "arm",
        "fas" => "per",
        "mkd" => "mac",
        "isl" => "ice",
        _ => terminology,
    };

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
