using Zapline.App.Controls;

namespace Zapline.App.Stats;

public sealed record RenderSample(double Fps, double P50Ms, double P99Ms, double MaxMs);

/// <summary>The app's own render cadence over the last ~2 s, of composed video frames, from RenderFrameStats (recorded on the render thread).</summary>
public static class RenderCadence
{
    /// <summary>Null when nothing rendered in the window (idle, paused, or the video view is hidden).</summary>
    public static RenderSample? Sample(double windowMs = 2000)
    {
        var intervals = RenderFrameStats.Recent(windowMs);
        return intervals.Length == 0 ? null : FromIntervals(intervals);
    }

    public static RenderSample FromIntervals(IReadOnlyCollection<double> intervalsMs)
    {
        var sorted = intervalsMs.Order().ToArray();
        double P(double q) => sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];
        var total = sorted.Sum();
        return new RenderSample(total > 0 ? sorted.Length * 1000.0 / total : 0, P(0.50), P(0.99), sorted[^1]);
    }
}
