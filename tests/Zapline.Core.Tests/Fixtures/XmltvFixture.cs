using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>Builds XMLTV documents in memory (no provider is ever contacted).</summary>
internal static class XmltvFixture
{
    public const string Header = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE tv SYSTEM \"xmltv.dtd\">\n<tv generator-info-name=\"fixture\">\n";
    public const string Footer = "</tv>\n";

    public static string Channel(string id, params string[] names) =>
        $"<channel id=\"{Esc(id)}\">" + string.Concat(names.Select(n => $"<display-name lang=\"en\">{Esc(n)}</display-name>"))
        + "<icon src=\"http://logos.example/x.png\"/></channel>\n";

    public static string Programme(string channel, string start, string? stop, string? title, string? desc = null) =>
        $"<programme start=\"{start}\"" + (stop is null ? "" : $" stop=\"{stop}\"") + $" channel=\"{Esc(channel)}\">"
        + (title is null ? "" : $"<title lang=\"en\">{Esc(title)}</title>")
        + (desc is null ? "" : $"<desc lang=\"en\">{Esc(desc)}</desc>")
        + "<credits><director>Someone</director></credits><category>News</category></programme>\n";

    /// <summary>"yyyyMMddHHmmss +0000" for a UTC instant.</summary>
    public static string Stamp(DateTimeOffset t, string zone = "+0000") =>
        t.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " " + zone;

    /// <summary><paramref name="channels"/> channels "ch{i}" named "Channel {i}", each with hourly programmes from <paramref name="from"/> for <paramref name="hours"/> hours.</summary>
    public static string Generate(int channels, DateTimeOffset from, int hours)
    {
        var sb = new StringBuilder(Header);
        for (var c = 0; c < channels; c++)
        {
            sb.Append(Channel($"ch{c}", $"Channel {c}"));
        }

        for (var c = 0; c < channels; c++)
        {
            for (var h = 0; h < hours; h++)
            {
                var start = from.AddHours(h);
                sb.Append(Programme($"ch{c}", Stamp(start), Stamp(start.AddHours(1)), $"Show {c}-{h}", $"About show {c}-{h}"));
            }
        }

        return sb.Append(Footer).ToString();
    }

    public static Stream Utf8(string xml) => new MemoryStream(new UTF8Encoding(false).GetBytes(xml));

    public static byte[] Gzip(string xml)
    {
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = new UTF8Encoding(false).GetBytes(xml);
            z.Write(bytes, 0, bytes.Length);
        }

        return ms.ToArray();
    }

    private static string Esc(string s) => s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal);
}
