using System.Globalization;

namespace Zapline.Core.Epg;

/// <summary>
/// Spec §4.4 timestamps: <c>YYYYMMDDhhmmss</c> or a leading substring of at least <c>YYYYMMDDhhmm</c>, then an optional
/// <c>±HHMM</c> (also <c>±HH:MM</c>, <c>±HH</c>), <c>Z</c> or a short zone name. No zone means UTC. Fractional seconds
/// ("…00.123") are accepted and dropped. Named zones are fixed offsets: "CET" is always +01:00, "BST" always +01:00, with
/// no daylight-saving rules; real guides use numeric offsets, and a name is only a best effort.
/// </summary>
public static class XmltvTime
{
    private static readonly Dictionary<string, int> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Z"] = 0, ["UT"] = 0, ["UTC"] = 0, ["GMT"] = 0, ["WET"] = 0,
        ["BST"] = 60, ["WEST"] = 60, ["CET"] = 60, ["MET"] = 60,
        ["CEST"] = 120, ["MEST"] = 120, ["EET"] = 120, ["SAST"] = 120,
        ["EEST"] = 180, ["MSK"] = 180, ["TRT"] = 180,
        ["EST"] = -300, ["EDT"] = -240, ["CST"] = -360, ["CDT"] = -300,
        ["MST"] = -420, ["MDT"] = -360, ["PST"] = -480, ["PDT"] = -420,
        ["JST"] = 540, ["AEST"] = 600, ["AEDT"] = 660,
    };

    private static readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> ZoneLookup =
        Zones.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>Unix seconds (UTC), or false when the text is not a usable XMLTV time.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out long unixSeconds)
    {
        unixSeconds = 0;
        text = text.Trim();
        var digits = 0;
        while (digits < text.Length && digits < 14 && char.IsAsciiDigit(text[digits]))
        {
            digits++;
        }

        if (digits is < 12 or 13)
        {
            return false;
        }

        var year = Int(text[..4]);
        var month = Int(text[4..6]);
        var day = Int(text[6..8]);
        var hour = Int(text[8..10]);
        var minute = Int(text[10..12]);
        var second = digits == 14 ? Int(text[12..14]) : 0;
        if (year is < 1970 or > 9998 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        var rest = text[digits..];
        if (digits == 14 && rest.Length > 1 && rest[0] == '.' && char.IsAsciiDigit(rest[1]))
        {
            var fraction = 1;
            while (fraction < rest.Length && char.IsAsciiDigit(rest[fraction]))
            {
                fraction++;
            }

            rest = rest[fraction..]; // fractional seconds ("20261206120000.123 +0000") are dropped
        }

        var offsetMinutes = 0;
        var zone = rest.Trim();
        if (!zone.IsEmpty && !TryZone(zone, out offsetMinutes))
        {
            return false;
        }

        var utc = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
        unixSeconds = utc.ToUnixTimeSeconds() - offsetMinutes * 60L;
        return true;
    }

    private static bool TryZone(ReadOnlySpan<char> zone, out int minutes)
    {
        minutes = 0;
        if (zone[0] is not ('+' or '-'))
        {
            return ZoneLookup.TryGetValue(zone, out minutes);
        }

        var sign = zone[0] == '-' ? -1 : 1;
        Span<char> buffer = stackalloc char[4];
        var n = 0;
        foreach (var c in zone[1..])
        {
            if (char.IsAsciiDigit(c) && n < 4)
            {
                buffer[n++] = c;
            }
            else if (c != ':')
            {
                return false;
            }
        }

        if (n is not (2 or 4))
        {
            return false;
        }

        var hours = Int(buffer[..2]);
        var mins = n == 4 ? Int(buffer[2..4]) : 0;
        if (hours > 14 || mins > 59)
        {
            return false;
        }

        minutes = sign * (hours * 60 + mins);
        return true;
    }

    private static int Int(ReadOnlySpan<char> s) => int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture);
}
