namespace Zapline.Core.Models;

public enum SourceKind
{
    M3uUrl,
    M3uFile,
    Xtream,
}

/// <summary>Xtream live container (spec §4.1). M3U entries always carry their own URL.</summary>
public enum LiveFormat
{
    Ts,
    M3u8,
}
