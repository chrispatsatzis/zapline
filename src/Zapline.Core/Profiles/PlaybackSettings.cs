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
/// player is created, so they apply at the next start (D10).
/// </summary>
public sealed record PlaybackSettings(bool HardwareDecoding = true, int BufferMegabytes = 64, string? DefaultUserAgent = null,
    LiveFormatDefault DefaultLiveFormat = LiveFormatDefault.Auto)
{
    public const int MinBufferMegabytes = 16;
    public const int MaxBufferMegabytes = 512;

    public static readonly PlaybackSettings Default = new();

    public int ClampedBuffer => Math.Clamp(BufferMegabytes, MinBufferMegabytes, MaxBufferMegabytes);

    public string UserAgentForNewSources => string.IsNullOrWhiteSpace(DefaultUserAgent) ? Profile.DefaultUserAgent : DefaultUserAgent.Trim();

    public IReadOnlyDictionary<string, string> MpvOverrides() => new Dictionary<string, string>
    {
        ["hwdec"] = HardwareDecoding ? "auto-safe" : "no",
        ["demuxer-max-bytes"] = ClampedBuffer.ToString(CultureInfo.InvariantCulture) + "MiB",
    };
}
