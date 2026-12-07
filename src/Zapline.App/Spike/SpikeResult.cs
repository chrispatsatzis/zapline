namespace Zapline.App.Spike;

public sealed record SpikeResult(
    string Name,
    string Gl,
    string HwdecRequested,
    string? HwdecCurrent,
    string? VideoCodec,
    string? Resolution,
    double? ContainerFps,
    double? EstimatedVfFps,
    long DroppedFrames,
    long DecoderDroppedFrames,
    long MistimedFrames,
    double CpuPercent,
    int MeasuredSeconds,
    string? MpvVersion,
    int RenderContextsCreated,
    int FileLoadedCount,
    string? Error)
{
    /// <summary>CPU as a percentage of one core (cpuPercent x processorCount).</summary>
    public double CpuPercentOfOneCore { get; init; }

    public int ProcessorCount { get; init; } = Environment.ProcessorCount;

    public double? Duration { get; init; }

    /// <summary>Times the looped clip wrapped around during the measured window (time-pos jumped backwards).</summary>
    public int LoopsDuringMeasure { get; init; }

    public double? TimePosStart { get; init; }

    public double? TimePosEnd { get; init; }

    public double? DisplayFps { get; init; }

    public double RenderedFps { get; init; }

    public double FrameTimeP50Ms { get; init; }

    public double FrameTimeP99Ms { get; init; }

    public double FrameTimeMaxMs { get; init; }

    /// <summary>Frames mpv reported late to the display (vo-delayed-frame-count) during the measured window.</summary>
    public long VoDelayedFrames { get; init; }

    /// <summary>vsync-ratio (display refreshes per video frame) and vsync-jitter, as polled during the window: mean and max.</summary>
    public double? VsyncRatioMean { get; init; }

    public double? VsyncJitterMean { get; init; }

    public double? VsyncJitterMax { get; init; }

    /// <summary>A/V sync (avsync property, ms): mean absolute and max absolute over the window.</summary>
    public double? AvSyncMeanAbsMs { get; init; }

    public double? AvSyncMaxAbsMs { get; init; }

    /// <summary>The compositor's frame-tick rate and spacing while the probe ran (<c>--tick-probe</c>).</summary>
    public double? CompositorTicksPerSecond { get; init; }

    public double? CompositorTickP50Ms { get; init; }

    public double? CompositorTickP99Ms { get; init; }

    public string? VideoSync { get; init; }

    public string? Interpolation { get; init; }

    public string? Tscale { get; init; }
}
