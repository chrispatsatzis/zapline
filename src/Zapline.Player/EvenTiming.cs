using System.Globalization;

namespace Zapline.Player;

/// <summary>
/// Evens out 24p film that a stream stamps on a 30/60 fps timestamp grid (frames 33/33/33/67 ms apart): the screen then holds every
/// fourth frame twice as long, 6 hitches a second (cadence24 diagnosis, 2026-12-08). A pts-smoothing <c>lavfi-setpts</c> filter
/// re-spaces the frames at the film rate and never moves one more than 30 ms from its own timestamp, so a real rate change or a
/// discontinuity falls back to the stream's timing within a frame. It works on hardware frames: zero-copy decoding stays.
/// Measured: 6/12 vsyncs became 7/8, sd 0.52 ms, 0 % off, A/V max 12.3 → 1.1 ms.
/// </summary>
public static class EvenTiming
{
    /// <summary>How far a re-spaced frame may sit from its own timestamp.</summary>
    public const double MaxShiftSeconds = 0.030;

    /// <summary>mpv <c>vf</c> value: uniform steps at the film rate, clamped to ±30 ms of pts.</summary>
    public static string Filter(double estimatedFps)
    {
        var step = Math.Abs(estimatedFps - 23.976) < 0.01 ? "1001/24000" : "1/24";
        var shift = MaxShiftSeconds.ToString("0.000", CultureInfo.InvariantCulture);
        var expr = $"if(eq(N,0),PTS,clip(PREV_OUTPTS+({step})/TB,PTS-{shift}/TB,PTS+{shift}/TB))";
        return $"lavfi-setpts=expr=%{expr.Length}%{expr}"; // mpv's %len% quoting: the commas stay inside the value
    }

    /// <summary>
    /// Applies when the container says 30/60 (or 29.97/59.94) fps but the frames play at about 24 (23.976/24): the frames sit on the
    /// wrong grid. Interlaced 30i has an estimated rate of 30 (or 25/50), so it never matches.
    /// </summary>
    public static bool Applies(double? container, double? estimated) =>
        container is { } c && estimated is { } e
        && (Math.Abs(e - 24) < 0.05 || Math.Abs(e - 23.976) < 0.02)
        && (Math.Abs(c - 30) < 0.1 || Math.Abs(c - 29.97) < 0.05 || Math.Abs(c - 60) < 0.1 || Math.Abs(c - 59.94) < 0.05);

    /// <summary>The Frame pacing row's suffix while re-spacing is active.</summary>
    public const string Describe = "re-timed to 24 fps";
}
