using System.Globalization;
using System.Text;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>
/// Generates playlists shaped like the user's real europe.m3u (empty tvg-id, tvg-name, tvg-logo, "XX| Group"
/// group-titles with Unicode, Xtream-shaped /live/u/p/id.ts URLs). 25,576 entries is about 7 MB.
/// </summary>
internal static class M3uFixture
{
    public const int RealChannelCount = 25_576;
    public const int RealGroupCount = 462;

    public static string Generate(int channels, int groups = RealGroupCount, string host = "http://prov.example:8080",
        string user = "user", string pass = "pass", int vodEvery = 0)
    {
        var sb = new StringBuilder(channels * 290);
        sb.Append("#EXTM3U\n");
        for (var i = 0; i < channels; i++)
        {
            var group = string.Create(CultureInfo.InvariantCulture, $"UK| GROUP {i % groups} ᴿᴬᵂ ⁶⁰ᶠᵖˢ");
            var name = string.Create(CultureInfo.InvariantCulture, $"UK: CHANNEL {i} ᴿᴬᵂ");
            var kind = vodEvery > 0 && i % vodEvery == vodEvery - 1 ? "movie" : "live";
            sb.Append("#EXTINF:-1 tvg-id=\"\" tvg-name=\"").Append(name)
              .Append("\" tvg-logo=\"http://logos.example/l/").Append(i).Append(".png\" group-title=\"")
              .Append(group).Append("\",").Append(name).Append('\n')
              .Append(host).Append('/').Append(kind).Append('/').Append(user).Append('/').Append(pass).Append('/')
              .Append(100_000 + i).Append(".ts\n");
        }

        return sb.ToString();
    }

    public static string WriteFile(TempDir dir, string content, string name = "list.m3u")
    {
        var path = dir.File(name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }
}
