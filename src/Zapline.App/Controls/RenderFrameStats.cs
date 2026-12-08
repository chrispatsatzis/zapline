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
    private static readonly double[] SourceRing = new double[Capacity]; // mpv's release intervals, index for index with Ring
    private static long _last;
    private static long _lastReleased;
    private static int _next;
    private static int _count;
    private static long _frames;

    private static TaskCompletionSource? _committed;

    /// <summary>True while video frames are being composed (the last one under 200 ms ago).</summary>
    public static bool Flowing => Volatile.Read(ref _last) is var last && last != 0 && Stopwatch.GetElapsedTime(last).TotalMilliseconds < 200;

    /// <summary>
    /// Completes right after the next video frame's batch has been drawn and handed to DWM (on Avalonia's render thread; continuations
    /// run on the pool, never on it), or when <paramref name="timeout"/> passes. The stats overlay applies its refresh then, so the
    /// layout and drawing it causes land in the gap before the following frame instead of in that frame's own commit
    /// (cadence24 diagnosis 5.3: 4-35 ms of overlay work delayed the video frame it shared a commit with).
    /// </summary>
    public static Task AfterNextFrameAsync(TimeSpan timeout, CancellationToken ct)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _committed, gate);
        return gate.Task.WaitAsync(timeout, ct).ContinueWith(static _ => { }, CancellationToken.None);
    }

    public static void Frame() => Frame(Stopwatch.GetTimestamp());

    public static void Frame(long now) => Frame(now, now);

    /// <summary>
    /// A composed frame. <paramref name="released"/> is when mpv's update callback last fired (QPC ticks): with
    /// video-sync=audio, the frame's pts on the audio clock. The composed interval minus the source interval is what the app adds.
    /// A render that shows no new frame (resize, redraw: the same stamp again) is skipped, so neither ring counts it.
    /// </summary>
    public static void Frame(long released, long now)
    {
        lock (Gate)
        {
            if (released == 0 || (released == _lastReleased && _last != 0))
            {
                return;
            }

            Add(released, now);
        }

        Interlocked.Exchange(ref _committed, null)?.TrySetResult();
    }

    private static void Add(long released, long now)
    {
        if (_last != 0)
        {
            Ring[_next] = (now - _last) * 1000.0 / Stopwatch.Frequency;
            SourceRing[_next] = (released - _lastReleased) * 1000.0 / Stopwatch.Frequency;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }

        _last = now;
        _lastReleased = released;
        _frames++;
    }

    public static void Reset()
    {
        lock (Gate)
        {
            _last = 0;
            _lastReleased = 0;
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
    /// Inter-frame intervals (ms, oldest first) of the frames rendered in the last <paramref name="windowMs"/>, composed and
    /// the matching source ones; empty when the last frame is older than that. Walks back from the newest entry, so it's
    /// correct after the ring wraps.
    /// </summary>
    public static (double[] Composed, double[] Source) Recent(double windowMs)
    {
        lock (Gate)
        {
            return RecentLocked(windowMs);
        }
    }

    private static (double[], double[]) RecentLocked(double windowMs)
    {
        if (_last == 0 || Stopwatch.GetElapsedTime(_last).TotalMilliseconds > windowMs)
        {
            return ([], []);
        }

        var composed = new List<double>();
        var source = new List<double>();
        var sum = 0.0;
        for (var i = 1; i <= _count && sum < windowMs; i++)
        {
            var at = (_next - i + Capacity) % Capacity;
            composed.Add(Ring[at]);
            source.Add(SourceRing[at]);
            sum += Ring[at];
        }

        composed.Reverse();
        source.Reverse();
        return ([.. composed], [.. source]);
    }
}
