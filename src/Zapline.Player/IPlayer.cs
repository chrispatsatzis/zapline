using Zapline.Player.Errors;

namespace Zapline.Player;

public sealed record PlayRequest(
    string Url,
    StreamKind Kind,
    string Title,
    string? UserAgent = null,
    string? Referrer = null,
    double? StartSeconds = null,
    string? CastUrl = null);

public enum PlayerState
{
    Idle,
    Loading,
    Playing,
    Paused,
    Buffering,
    Reconnecting,
    Error,

    /// <summary>A movie or episode played to its natural end (D1): the last frame stays; Seek or Replay continues.</summary>
    Ended,
}

public enum SeekMode
{
    Relative,
    Absolute,
}

/// <summary>
/// VOD position and duration in seconds (duration null while unknown). <paramref name="Request"/> is the load it belongs to
/// (reference identity), so a tick the worker published just before a new load cannot be applied to the new item.
/// </summary>
public sealed record PlaybackPosition(double Seconds, double? Duration, PlayRequest? Request = null);

/// <param name="Volume">0 to 100, as last set (100 until set).</param>
/// <param name="Muted">As last set.</param>
public sealed record PlayerStatus(PlayerState State, int Attempt = 0, int MaxAttempts = 0, PlaybackErrorKind? Error = null,
    int Volume = 100, bool Muted = false);

/// <summary>
/// The only playback surface the UI talks to. Commands are queued and return immediately; they never wait on mpv.
/// <see cref="StatusChanged"/> fires on a background thread.
/// </summary>
public interface IPlayer : IDisposable
{
    PlayerStatus Status { get; }
    PlayRequest? Current { get; }
    event Action<PlayerStatus>? StatusChanged;
    void Load(PlayRequest request);
    void Stop();
    void TogglePause();
    void Retry();
    /// <summary>Sets the output level (clamped to 0-100). Queued like every command; mpv keeps it across files.</summary>
    void SetVolume(int volume);
    void SetMute(bool muted);
    /// <summary>Sets mpv's <c>video-aspect-override</c>. Queued; also re-applied before every (re)load so it never lingers by accident.</summary>
    void SetAspect(AspectMode mode);
    /// <summary>
    /// Film mode (<see cref="FilmMode"/>): the decimate filter plus copy-back decoding, set before the next load and applied
    /// to the running stream too (mpv re-initialises the decoder; the connection is not reopened). Queued.
    /// </summary>
    void SetFilmMode(bool on);
    /// <summary>
    /// Deinterlacing: true is mpv's "auto" (interlaced frames only), false is "no". Applied to the running stream at once, not at the
    /// next start; film mode overrides it while it is on. Queued.
    /// </summary>
    void SetDeinterlace(bool auto);
    /// <summary>
    /// "Even out film frame timing" (<see cref="EvenTiming"/>): true re-spaces 24p film that the stream stamps on a 30/60 fps grid,
    /// automatically once the stream is known to be such; false never does. Applied to the running stream at once; film mode wins
    /// while it is on. Queued.
    /// </summary>
    void SetEvenFilmTiming(bool auto);
    /// <summary>
    /// The refresh rate of the monitor the video is on, for mpv's <c>display-fps-override</c> (the render API has no display to
    /// ask); null clears it. Queued.
    /// </summary>
    void SetDisplayRefreshRate(double? hz);
    Task<string?> GetPropertyStringAsync(string name);
    /// <summary>
    /// All "stats for nerds" properties in one player-worker hop. Never call per property from a UI timer; this is
    /// the batched read. Returns an empty snapshot after Dispose.
    /// </summary>
    Task<PlaybackStats> GetStatsAsync();

    /// <summary>VOD only (ignored for live and before the file started). Queued; resets the stall clock.</summary>
    void Seek(double seconds, SeekMode mode);

    /// <summary>From the start, e.g. "Play again" after <see cref="PlayerState.Ended"/>. Queued.</summary>
    void Replay();

    /// <summary>Selects an audio track by mpv track id. Queued.</summary>
    void SetAudioTrack(long id);

    /// <summary>Selects a subtitle track by mpv track id; null turns subtitles off. Queued.</summary>
    void SetSubtitleTrack(long? id);

    /// <summary>VOD position, on the player worker, at most once per tick and only when it changed.</summary>
    event Action<PlaybackPosition>? PositionChanged;

    /// <summary>Audio and subtitle tracks of the current file, on the player worker, after it loads and whenever they change. The first argument is the load they belong to.</summary>
    event Action<PlayRequest?, IReadOnlyList<MediaTrack>>? TracksChanged;
}
