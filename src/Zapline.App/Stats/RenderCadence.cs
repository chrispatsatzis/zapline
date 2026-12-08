using Zapline.App.Controls;

namespace Zapline.App.Stats;

/// <param name="SourceP50Ms">The stream's own frame-to-frame time (mpv's release cadence), median; null when not measured.</param>
/// <param name="SourceP99Ms">The same, 99th percentile.</param>
/// <param name="AddedP99Ms">99th percentile of |composed interval - source interval|: what the app adds.</param>
public sealed record RenderSample(double Fps, double P50Ms, double P99Ms, double MaxMs,
    double? SourceP50Ms = null, double? SourceP99Ms = null, double? AddedP99Ms = null);

/// <summary>The app's own render cadence over the last ~2 s, of composed video frames, from RenderFrameStats (recorded on the render thread).</summary>
public static class RenderCadence
{
    /// <summary>Null when nothing rendered in the window (idle, paused, or the video view is hidden).</summary>
    public static RenderSample? Sample(double windowMs = 2000)
    {
        var (composed, source) = RenderFrameStats.Recent(windowMs);
        return composed.Length == 0 ? null : FromPairs(composed, source);
    }

    /// <summary>Composed intervals with the matching source (mpv release) intervals, index for index.</summary>
    public static RenderSample FromPairs(IReadOnlyList<double> composedMs, IReadOnlyList<double> sourceMs)
    {
        var basic = FromIntervals([.. composedMs]);
        var src = sourceMs.Order().ToArray();
        var added = composedMs.Zip(sourceMs, (c, s) => Math.Abs(c - s)).Order().ToArray();
        double P(double[] a, double q) => a[Math.Clamp((int)Math.Ceiling(q * a.Length) - 1, 0, a.Length - 1)];
        return basic with { SourceP50Ms = P(src, 0.50), SourceP99Ms = P(src, 0.99), AddedP99Ms = P(added, 0.99) };
    }

    public static RenderSample FromIntervals(IReadOnlyCollection<double> intervalsMs)
    {
        var sorted = intervalsMs.Order().ToArray();
        double P(double q) => sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];
        var total = sorted.Sum();
        return new RenderSample(total > 0 ? sorted.Length * 1000.0 / total : 0, P(0.50), P(0.99), sorted[^1]);
    }
}
