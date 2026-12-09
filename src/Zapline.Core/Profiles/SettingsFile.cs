using System.Text.Json.Serialization;
using Zapline.Core.Models;

namespace Zapline.Core.Profiles;

/// <summary>settings.json, <see cref="CurrentVersion"/>. Secret fields hold protector output (base64 DPAPI), never plaintext.</summary>
public sealed class SettingsFile
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public string? ActiveProfileId { get; set; }

    public List<StoredProfile> Profiles { get; set; } = [];

    public WindowPlacement? Window { get; set; }

    /// <summary>Player volume 0-100 (app-level, not per profile). Files from before this field existed read as 100.</summary>
    public int Volume { get; set; } = 100;

    public bool Muted { get; set; }

    /// <summary>Deviation 10: global playback defaults. Absent in files from before M4 (defaults apply).</summary>
    public StoredPlayback? Playback { get; set; }

    /// <summary>M5: the update check. Absent in files from before M5 (defaults apply: check on start).</summary>
    public StoredUpdates? Updates { get; set; }
}

public sealed class StoredUpdates
{
    /// <summary>D8: on unless the user turned it off.</summary>
    public bool CheckOnStart { get; set; } = true;

    public UpdateSettings ToSettings() => new(CheckOnStart);

    public static StoredUpdates From(UpdateSettings s) => new() { CheckOnStart = s.CheckOnStart };
}

public sealed class StoredPlayback
{
    public bool HardwareDecoding { get; set; } = true;

    public int BufferMegabytes { get; set; } = 64;

    public string? DefaultUserAgent { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<LiveFormatDefault>))]
    public LiveFormatDefault DefaultLiveFormat { get; set; }

    /// <summary>Absent in files from before the deinterlace choice: automatic.</summary>
    public bool Deinterlace { get; set; } = true;

    /// <summary>Absent in files from before the film-timing choice: automatic.</summary>
    public bool EvenFilmTiming { get; set; } = true;

    public PlaybackSettings ToSettings() => new(HardwareDecoding, BufferMegabytes, DefaultUserAgent, DefaultLiveFormat, Deinterlace, EvenFilmTiming);

    public static StoredPlayback From(PlaybackSettings s) => new()
    {
        HardwareDecoding = s.HardwareDecoding,
        BufferMegabytes = s.ClampedBuffer,
        DefaultUserAgent = string.IsNullOrWhiteSpace(s.DefaultUserAgent) ? null : s.DefaultUserAgent.Trim(),
        DefaultLiveFormat = s.DefaultLiveFormat,
        Deinterlace = s.Deinterlace,
        EvenFilmTiming = s.EvenFilmTiming,
    };
}

public sealed class StoredProfile
{
    public required string Id { get; set; }

    public required string Name { get; set; }

    /// <summary>
    /// False from <see cref="ProfileStore.Add"/> (setup wizard) until the first sync succeeded and the profile was made
    /// active. An incomplete profile is never listed or auto-activated. Files from before this field existed read as true.
    /// </summary>
    public bool SetupComplete { get; set; } = true;

    [JsonConverter(typeof(JsonStringEnumConverter<SourceKind>))]
    public SourceKind Kind { get; set; }

    public string? M3uFilePath { get; set; }

    public string? XtreamServer { get; set; }

    public string UserAgent { get; set; } = Profile.DefaultUserAgent;

    [JsonConverter(typeof(JsonStringEnumConverter<LiveFormat>))]
    public LiveFormat LiveFormat { get; set; }

    public int RefreshHours { get; set; } = 24;

    public string? ProtectedM3uUrl { get; set; }

    public string? ProtectedXtreamUsername { get; set; }

    public string? ProtectedXtreamPassword { get; set; }

    /// <summary>Spec §4.1: hours added to every guide time (may be negative).</summary>
    public double EpgOffsetHours { get; set; }

    /// <summary>Spec §4.1: guide refresh interval in hours.</summary>
    public int EpgRefreshHours { get; set; } = 12;

    /// <summary>Spec §4.7: the guide address the user added (DPAPI). Never plaintext.</summary>
    public string? ProtectedXmltvUrl { get; set; }

    /// <summary>Deviation 8: JSON list of the account pairs lifted out of stream URLs, protected as one blob.</summary>
    public string? ProtectedStreamCredentials { get; set; }
}

/// <summary>Spec §6.2: remembered window size, position and maximized state.</summary>
public sealed record WindowPlacement(int X, int Y, double Width, double Height, bool Maximized);
