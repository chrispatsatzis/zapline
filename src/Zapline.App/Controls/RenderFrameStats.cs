using System.Diagnostics;

namespace Zapline.App.Controls;

/// <summary>
/// Composed-frame cadence recorder: <see cref="Frame"/> is called when the batch carrying a video frame has been drawn
/// and handed to DWM (Avalonia's render thread), so it measures what reaches the screen, not the UI-thread commit
/// (choppy-playback diagnosis, 2026-12-07). One writer (the render thread), readers on the UI thread: guarded by a lock.
/// Preallocated ring buffer, nothing allocates per frame.
/// </summary>
public static class RenderFrameStats
{
    private const int Capacity = 16384;
    private static readonly object Gate = new();
    private static readonly double[] Ring = new double[Capacity];
    private static long _last;
    private static int _next;
    private static int _count;
    private static long _frames;

    public static void Frame() => Frame(Stopwatch.GetTimestamp());

    public static void Frame(long now)
    {
        lock (Gate)
        {
            Add(now);
        }
    }

    private static void Add(long now)
    {
        if (_last != 0)
        {
            Ring[_next] = (now - _last) * 1000.0 / Stopwatch.Frequency;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }

        _last = now;
        _frames++;
    }

    public static void Reset()
    {
        lock (Gate)
        {
            _last = 0;
            _next = 0;
            _count = 0;
            _frames = 0;
        }
    }

    /// <summary>Frames rendered since <see cref="Reset"/> and a copy of the inter-frame intervals in ms.</summary>
    public static (long Frames, double[] IntervalsMs) Snapshot()
    {
        lock (Gate)
        {
            var copy = new double[_count];
            Array.Copy(Ring, copy, _count);
            return (_frames, copy);
        }
    }

    /// <summary>
    /// Inter-frame intervals (ms, oldest first) of the frames rendered in the last <paramref name="windowMs"/>;
    /// empty when the last frame is older than that. Walks back from the newest entry, so it's correct after the
    /// ring wraps.
    /// </summary>
    public static double[] Recent(double windowMs)
    {
        lock (Gate)
        {
            return RecentLocked(windowMs);
        }
    }

    private static double[] RecentLocked(double windowMs)
    {
        if (_last == 0 || Stopwatch.GetElapsedTime(_last).TotalMilliseconds > windowMs)
        {
            return [];
        }

        var tail = new List<double>();
        var sum = 0.0;
        for (var i = 1; i <= _count && sum < windowMs; i++)
        {
            var interval = Ring[(_next - i + Capacity) % Capacity];
            tail.Add(interval);
            sum += interval;
        }

        tail.Reverse();
        return [.. tail];
    }
}
