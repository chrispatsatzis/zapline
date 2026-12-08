using System.Globalization;
using Zapline.Core.Models;

namespace Zapline.Core.Profiles;

/// <summary>Settings → Playback default for the live format of new sources: let the account decide, or force one.</summary>
public enum LiveFormatDefault
{
    Auto,
    Ts,
    M3u8,
}

/// <summary>
/// Spec §6.10 global playback defaults (deviation 10). Hardware decoding and the buffer size are mpv options set when the
/// player is created, so they apply at the next start (D10). <see cref="Deinterlace"/> is the exception: it is an mpv property
/// and applies at once (mpv's "auto": interlaced frames only, on the GPU when decoding is zero-copy). <see cref="EvenFilmTiming"/>
/// (re-spacing 24p film carried on a 30/60 fps timestamp grid) applies at once as well, through the player worker.
/// </summary>
public sealed record PlaybackSettings(bool HardwareDecoding = true, int BufferMegabytes = 64, string? DefaultUserAgent = null,
    LiveFormatDefault DefaultLiveFormat = LiveFormatDefault.Auto, bool Deinterlace = true, bool EvenFilmTiming = true)
{
    public const int MinBufferMegabytes = 16;
    public const int MaxBufferMegabytes = 512;

    public static readonly PlaybackSettings Default = new();

    public int ClampedBuffer => Math.Clamp(BufferMegabytes, MinBufferMegabytes, MaxBufferMegabytes);

    public string UserAgentForNewSources => string.IsNullOrWhiteSpace(DefaultUserAgent) ? Profile.DefaultUserAgent : DefaultUserAgent.Trim();

    /// <summary>The mpv <c>deinterlace</c> value for <see cref="Deinterlace"/>.</summary>
    public string DeinterlaceValue => Deinterlace ? "auto" : "no";

    /// <param name="shaderCacheDir">Where mpv keeps compiled shaders (<see cref="AppPaths.ShaderCache"/>); null leaves the cache in memory.</param>
    public IReadOnlyDictionary<string, string> MpvOverrides(string? shaderCacheDir = null)
    {
        var options = new Dictionary<string, string>
        {
            ["hwdec"] = HardwareDecoding ? "auto-safe" : "no",
            ["demuxer-max-bytes"] = ClampedBuffer.ToString(CultureInfo.InvariantCulture) + "MiB",
            ["deinterlace"] = DeinterlaceValue,
        };
        if (!string.IsNullOrEmpty(shaderCacheDir))
        {
            options["gpu-shader-cache-dir"] = shaderCacheDir;
        }

        return options;
    }
}
