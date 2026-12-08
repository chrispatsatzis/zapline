namespace Zapline.Player;

/// <summary>
/// One diagnostics snapshot, read on the player-worker in a single hop (never on the UI/render thread).
/// Every mpv-sourced field is null when mpv doesn't report it. <see cref="Path"/> is the raw URL: callers must mask
/// it before showing or copying it.
/// </summary>
public sealed record PlaybackStats(
    PlayerStatus Status,
    string? Path,
    string? FileFormat,
    string? VideoCodec,
    string? VideoProfile,
    int? Width,
    int? Height,
    int? DisplayWidth,
    int? DisplayHeight,
    double? ContainerFps,
    double? EstimatedVfFps,
    string? PixelFormat,
    string? ColorMatrix,
    string? Primaries,
    string? Gamma,
    string? AudioCodec,
    int? SampleRate,
    string? AudioChannels,
    double? VideoBitrate,
    double? AudioBitrate,
    string? HwdecCurrent,
    long? DecoderFrameDrops,
    long? VoFrameDrops,
    long? VoDelayedFrames,
    double? AvSync,
    double? DisplayFps,
    double? CacheDurationSeconds,
    double? CacheSpeedBytesPerSecond,
    long? CacheTotalBytes,
    int? CacheBufferingPercent,
    bool? PausedForCache,
    long? MistimedFrames = null,
    double? VsyncJitter = null,
    double? VsyncRatio = null,
    bool? Interlaced = null,
    bool? TopFieldFirst = null,
    bool? DeinterlaceActive = null,
    bool? EvenTimingActive = null)
{
    public static PlaybackStats Empty(PlayerStatus status) => new(status, null, null, null, null, null, null, null, null, null, null,
        null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null);

    /// <summary>
    /// The source is interlaced: the frame at the VO says so, or a deinterlacer is running. The frame flag alone is not enough:
    /// it stays set with the GPU deinterlacer (d3d11vpp) but reads "no" after bwdif.
    /// </summary>
    public bool IsInterlaced => Interlaced == true || DeinterlaceActive == true;

    /// <summary>HDR when the transfer function is PQ or HLG.</summary>
    public bool IsHdr => Gamma is "pq" or "hlg";
}
