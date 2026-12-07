namespace Zapline.Player;

/// <summary>
/// Film mode: 24p content carried in 30p (every 5th frame an exact repeat) is played as 24 fps by dropping the repeat,
/// with ffmpeg's <c>decimate</c> filter (cycle 5, deliberately not generalised). Video filters need software frames,
/// so a film-mode channel decodes with copy-back; every other channel keeps the zero-copy path.
/// </summary>
public static class FilmMode
{
    /// <summary>mpv <c>vf</c> value: drops the most-similar frame of every 5 and retimes the rest to 24 fps.</summary>
    public const string Filter = "lavfi=[decimate=cycle=5]";

    /// <summary>
    /// The <c>hwdec</c> value while film mode is on, given the configured one: the copy-back twin of the "safe" auto mode.
    /// A configuration that disables hardware decoding (headless tests) stays disabled.
    /// </summary>
    public static string Hwdec(string configured) => configured is "no" or "" ? "no" : "auto-copy-safe";

    /// <summary>The Stats row text, e.g. "on · decimate 5→4 · hwdec d3d11va-copy".</summary>
    public static string Describe(string? hwdecCurrent) =>
        "on · decimate 5→4 · hwdec " + (string.IsNullOrEmpty(hwdecCurrent) || hwdecCurrent == "no" ? "software" : hwdecCurrent);
}
