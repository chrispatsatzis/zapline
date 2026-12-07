namespace Zapline.Player;

/// <summary>How the picture's display aspect is chosen (mpv <c>video-aspect-override</c>).</summary>
public enum AspectMode
{
    /// <summary>Whatever the stream says.</summary>
    Auto,

    /// <summary>Ignore the stream's aspect flag: square pixels at the coded size.</summary>
    OriginalPixels,
    Wide16x9,
    Standard4x3,

    /// <summary>2.39:1 cinema scope.</summary>
    Ultrawide,
}

public static class AspectModes
{
    /// <summary>The cycle order of the A key (the menu order).</summary>
    public static IReadOnlyList<AspectMode> All { get; } =
        [AspectMode.Auto, AspectMode.OriginalPixels, AspectMode.Wide16x9, AspectMode.Standard4x3, AspectMode.Ultrawide];

    /// <summary>
    /// The value for mpv's <c>video-aspect-override</c>. Measured on libmpv: <c>no</c> leaves the stream's own aspect alone (override off),
    /// <c>0</c> shows square pixels at the coded size (the spec suggested -1, which mpv treats as "keep the stream aspect").
    /// </summary>
    public static string MpvValue(AspectMode mode) => mode switch
    {
        AspectMode.OriginalPixels => "0",
        AspectMode.Wide16x9 => "16:9",
        AspectMode.Standard4x3 => "4:3",
        AspectMode.Ultrawide => "2.39",
        _ => "no",
    };

    public static string Label(AspectMode mode) => mode switch
    {
        AspectMode.OriginalPixels => "Original pixels",
        AspectMode.Wide16x9 => "16:9",
        AspectMode.Standard4x3 => "4:3",
        AspectMode.Ultrawide => "21:9 (2.39:1)",
        _ => "Auto",
    };

    /// <summary>The stable text stored in the profile database (null for Auto, which is never stored).</summary>
    public static string? StoredKey(AspectMode mode) => mode switch
    {
        AspectMode.OriginalPixels => "original",
        AspectMode.Wide16x9 => "16:9",
        AspectMode.Standard4x3 => "4:3",
        AspectMode.Ultrawide => "21:9",
        _ => null,
    };

    public static AspectMode FromStoredKey(string? key) => key switch
    {
        "original" => AspectMode.OriginalPixels,
        "16:9" => AspectMode.Wide16x9,
        "4:3" => AspectMode.Standard4x3,
        "21:9" => AspectMode.Ultrawide,
        _ => AspectMode.Auto,
    };

    public static AspectMode Next(AspectMode mode) => All[(All.ToList().IndexOf(mode) + 1) % All.Count];
}
