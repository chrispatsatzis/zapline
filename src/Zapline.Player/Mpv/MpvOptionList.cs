using System.Text;

namespace Zapline.Player.Mpv;

/// <summary>Builds mpv key=value lists. Values use mpv's %bytes% length-prefix quoting, so commas and quotes are safe.</summary>
public static class MpvOptionList
{
    public static string Escape(string value) => $"%{Encoding.UTF8.GetByteCount(value)}%{value}";

    public static string Build(IEnumerable<KeyValuePair<string, string>> options) =>
        string.Join(",", options.Select(option => $"{option.Key}={Escape(option.Value)}"));
}
