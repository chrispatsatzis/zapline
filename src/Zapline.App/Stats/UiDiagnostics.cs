using System.Diagnostics;
using Avalonia.Threading;

namespace Zapline.App.Stats;

/// <summary>The three stall diagnostics of the stats overlay. Null counts mean "not measured yet".</summary>
public sealed record StallSample(double? RenderCallMaxMs, int UiStalls, double UiStallLongestMs, double GcPauseMs, int Gen2Collections);

/// <summary>
/// UI-thread stalls over 50 ms in the last minute, from a heartbeat: a timer thread posts a Render-priority item to the UI
/// thread every 20 ms and measures how late it ran. No mpv call is involved. It runs only while the stats overlay is polling.
/// </summary>
public sealed class UiStallMonitor : IDisposable
{
    public const double ThresholdMs = 50;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly object _gate = new();
    private readonly Queue<(long At, double Ms)> _stalls = new();
    private Timer? _timer;
    private int _outstanding;
    private Dispatcher? _ui; // captured on the UI thread: a timer thread must never read the static Dispatcher.UIThread

    /// <summary>Call on the UI thread.</summary>
    public void Start()
    {
        var ui = Dispatcher.UIThread;
        lock (_gate)
        {
            _ui = ui;
            _timer ??= new Timer(_ => Beat(), null, 20, 20);
        }
    }

    public void Stop()
    {
        Timer? timer;
        lock (_gate)
        {
            timer = _timer;
            _timer = null;
            _stalls.Clear();
        }

        timer?.Dispose();
    }

    private void Beat()
    {
        if (Interlocked.Exchange(ref _outstanding, 1) != 0)
        {
            return; // the previous beat has not reached the UI thread yet: it is already measuring this stall
        }

        var ui = _ui;
        if (ui is null)
        {
            Volatile.Write(ref _outstanding, 0);
            return;
        }

        var posted = Stopwatch.GetTimestamp();
        ui.Post(() =>
        {
            Volatile.Write(ref _outstanding, 0);
            Record(Stopwatch.GetTimestamp(), Stopwatch.GetElapsedTime(posted).TotalMilliseconds);
        }, DispatcherPriority.Render);
    }

    public void Record(long nowTimestamp, double lateMs)
    {
        if (lateMs <= ThresholdMs)
        {
            return;
        }

        lock (_gate)
        {
            _stalls.Enqueue((nowTimestamp, lateMs));
        }
    }

    /// <summary>Count and longest of the stalls in the last minute.</summary>
    public (int Count, double LongestMs) Summary() => Summary(Stopwatch.GetTimestamp());

    public (int Count, double LongestMs) Summary(long nowTimestamp)
    {
        lock (_gate)
        {
            while (_stalls.Count > 0 && Stopwatch.GetElapsedTime(_stalls.Peek().At, nowTimestamp) > Window)
            {
                _stalls.Dequeue();
            }

            return (_stalls.Count, _stalls.Count == 0 ? 0 : _stalls.Max(s => s.Ms));
        }
    }

    public void Dispose() => Stop();
}

/// <summary>GC pause time and gen2 collections over the last minute, from <see cref="GC.GetTotalPauseDuration"/>: one sample per stats poll.</summary>
public sealed class GcPauseSampler
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly Queue<(long At, TimeSpan Pause, int Gen2)> _samples = new();

    public void Reset() => _samples.Clear();

    public (double PauseMs, int Gen2) Sample() => Sample(Stopwatch.GetTimestamp(), GC.GetTotalPauseDuration(), GC.CollectionCount(2));

    public (double PauseMs, int Gen2) Sample(long now, TimeSpan totalPause, int gen2)
    {
        _samples.Enqueue((now, totalPause, gen2));
        while (_samples.Count > 1 && Stopwatch.GetElapsedTime(_samples.Peek().At, now) > Window)
        {
            _samples.Dequeue();
        }

        var oldest = _samples.Peek();
        return ((totalPause - oldest.Pause).TotalMilliseconds, gen2 - oldest.Gen2);
    }
}
