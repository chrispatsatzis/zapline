using System.Diagnostics;

namespace Zapline.App.Stats;

/// <summary>App CPU % (share of all cores, like Task Manager) from process CPU-time deltas, and the working set.</summary>
public sealed class ProcessSampler
{
    private TimeSpan _lastCpu;
    private long _lastTimestamp;

    /// <summary>Forget the baseline: the next sample reports no CPU % (used when polling resumes).</summary>
    public void Reset() => _lastTimestamp = 0;

    public (double? CpuPercent, long WorkingSetBytes) Sample()
    {
        var cpu = Environment.CpuUsage.TotalTime;
        var now = Stopwatch.GetTimestamp();
        double? percent = null;
        if (_lastTimestamp != 0)
        {
            var wall = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalMilliseconds;
            percent = wall > 0 ? (cpu - _lastCpu).TotalMilliseconds / wall / Environment.ProcessorCount * 100 : null;
        }

        _lastCpu = cpu;
        _lastTimestamp = now;
        return (percent, Environment.WorkingSet);
    }
}
