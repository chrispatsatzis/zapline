using System.Globalization;
using System.Text.Json;

namespace Zapline.Core.Sources.Xtream;

/// <summary>
/// Spec §4.3 tolerant reads: numbers as strings (and "8.0"), "" / false / null where arrays or objects belong,
/// unknown fields ignored. Every accessor returns null instead of throwing.
/// </summary>
internal static class XtreamJson
{
    public static string? Str(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v))
        {
            return null;
        }

        var s = v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "1",
            _ => null,
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public static long? Long(JsonElement obj, string name)
    {
        var s = Str(obj, name);
        if (s is null)
        {
            return null;
        }

        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d is >= long.MinValue and <= long.MaxValue
            ? (long)d
            : null;
    }

    public static int? Int(JsonElement obj, string name) => Long(obj, name) is { } l and >= int.MinValue and <= int.MaxValue ? (int)l : null;

    public static IReadOnlyList<string> StrArray(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<string>();
        foreach (var e in v.EnumerateArray())
        {
            var s = e.ValueKind switch
            {
                JsonValueKind.String => e.GetString(),
                JsonValueKind.Number => e.GetRawText(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(s))
            {
                list.Add(s);
            }
        }

        return list;
    }
}
