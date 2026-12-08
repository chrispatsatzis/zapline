using System.Diagnostics;

namespace Zapline.App.Controls;

/// <summary>
/// Wall time of each <c>mpv_render_context_render</c> call (UI thread), for the stats overlay's "Render call" row: a call of N ms
/// costs about N/20 dropped frames at 50 fps, and a shader compile shows up here (diagnosis 2026-12-08). The recorder is one
/// Stopwatch read pair and a ring write per frame; nothing allocates.
/// </summary>
public static class RenderCallStats
{
    private const int Capacity = 1024; // 5 s of 180 Hz is 900 calls
    private static readonly object Gate = new();
    private static readonly long[] Stamps = new long[Capacity];
    private static readonly double[] Millis = new double[Capacity];
    private static int _next;
    private static int _count;

    public static void Record(long startTimestamp) => Record(Stopwatch.GetTimestamp(), Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    public static void Record(long nowTimestamp, double milliseconds)
    {
        lock (Gate)
        {
            Stamps[_next] = nowTimestamp;
            Millis[_next] = milliseconds;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }
    }

    public static void Reset()
    {
        lock (Gate)
        {
            _next = 0;
            _count = 0;
        }
    }

    /// <summary>The longest call in the last <paramref name="windowSeconds"/>, or null when nothing was rendered in that time.</summary>
    public static double? MaxMs(double windowSeconds = 5) => MaxMs(Stopwatch.GetTimestamp(), windowSeconds);

    public static double? MaxMs(long nowTimestamp, double windowSeconds)
    {
        var window = (long)(windowSeconds * Stopwatch.Frequency);
        lock (Gate)
        {
            double? max = null;
            for (var i = 1; i <= _count; i++)
            {
                var slot = (_next - i + Capacity) % Capacity;
                if (nowTimestamp - Stamps[slot] > window)
                {
                    break;
                }

                if (max is null || Millis[slot] > max)
                {
                    max = Millis[slot];
                }
            }

            return max;
        }
    }
}
