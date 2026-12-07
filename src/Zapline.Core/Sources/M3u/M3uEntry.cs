namespace Zapline.Core.Sources.M3u;

public sealed record M3uEntry(
    string Name,
    string Url,
    string? TvgId,
    string? TvgName,
    string? TvgLogo,
    string? GroupTitle,
    string? TvgChno,
    string? ExtGrp,
    string? UserAgent,
    string? Referrer);

public sealed class M3uParseStats
{
    /// <summary>Lines that couldn't be used (an #EXTINF with no URL, a non-URL line, a malformed #EXTINF).</summary>
    public int Skipped { get; set; }

    /// <summary>True once an #EXTM3U header or a well-formed #EXTINF was seen.</summary>
    public bool LooksLikeM3u { get; set; }

    /// <summary>True when the input ended on an #EXTINF with no URL after it: the body was cut off.</summary>
    public bool EndedWithoutUrl { get; set; }

    /// <summary>The first guide address of the #EXTM3U header's url-tvg / x-tvg-url (raw: may hold an account).</summary>
    public string? TvgUrl { get; set; }
}
