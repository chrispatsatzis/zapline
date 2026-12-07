using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Zapline.App.Controls;
using Zapline.App.ViewModels;
using Zapline.Player;

namespace Zapline.App.Spike;

/// <summary>
/// Drives one measured playback run for the render spike (spec §5.2), writes JSON and exits.
/// Runs on UI-thread continuations, which are the render thread: every mpv property read goes through
/// <see cref="PlayerService.GetPropertyStringAsync"/> (the player's worker), never MpvClient directly.
/// </summary>
public sealed class SpikeRunner(
    SpikeOptions options,
    PlayerService player,
    PlayerViewModel viewModel,
    MpvVideoView video,
    IClassicDesktopStyleApplicationLifetime desktop)
{
    private static readonly TimeSpan WarmUp = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private int _fileLoaded;
    private int _done;

    public void Start()
    {
        player.Mpv.FileLoaded += () => Interlocked.Increment(ref _fileLoaded);
        viewModel.IsFullscreen = options.Fullscreen;
        video.RenderContextReady += OnRenderContextReady;
        video.RenderContextFailed += ex =>
            Dispatcher.UIThread.Post(async () => await FinishAsync(Minimal("Render context creation failed: " + ex)));
        _ = WatchdogAsync();
    }

    /// <summary>Whatever goes wrong, a JSON with Error is written and the app exits.</summary>
    private async Task WatchdogAsync()
    {
        await Task.Delay(WarmUp + TimeSpan.FromSeconds(options.Seconds + 60));
        await FinishAsync(Minimal("Watchdog timeout: the run did not finish in time"));
    }

    private async void OnRenderContextReady()
    {
        video.RenderContextReady -= OnRenderContextReady;
        SpikeResult result;
        try
        {
            result = await RunAsync();
        }
        catch (Exception ex)
        {
            try
            {
                result = await SnapshotAsync(0, 0) with { Error = ex.ToString() };
            }
            catch (Exception inner)
            {
                result = Minimal(ex + Environment.NewLine + "Snapshot also failed: " + inner);
            }
        }

        await FinishAsync(result);
    }

    private async Task FinishAsync(SpikeResult result)
    {
        if (Interlocked.Exchange(ref _done, 1) != 0)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(options.OutPath, JsonSerializer.Serialize(result, Json));
        }
        catch (Exception ex)
        {
            Trace.TraceError($"Could not write spike result: {ex}");
        }
        finally
        {
            desktop.Shutdown();
        }
    }

    private async Task<SpikeResult> RunAsync()
    {
        player.Load(new PlayRequest(options.Url, StreamKind.Vod, "spike"));

        // Don't start the warm-up until the file is actually playing.
        var startDeadline = Stopwatch.StartNew();
        while (await DoubleAsync("time-pos") is not > 0)
        {
            if (startDeadline.Elapsed > StartTimeout)
            {
                return Minimal("Playback never started: time-pos stayed at or below 0 for 20 s");
            }

            await Task.Delay(200);
        }

        await Task.Delay(WarmUp);

        if (options.ToggleTest)
        {
            for (var i = 0; i < 20; i++)
            {
                viewModel.IsFullscreen = !viewModel.IsFullscreen;
                await Task.Delay(500);
            }

            return await SnapshotAsync(0, 0);
        }

        var process = Process.GetCurrentProcess();
        var ticks = options.TickProbe ? StartTickProbe() : null;
        var posStart = await DoubleAsync("time-pos");
        var dropStart = await LongAsync("frame-drop-count");
        var decoderDropStart = await LongAsync("decoder-frame-drop-count");
        var mistimedStart = await LongAsync("mistimed-frame-count");
        var delayedStart = await LongAsync("vo-delayed-frame-count");
        var cpuStart = process.TotalProcessorTime;
        RenderFrameStats.Reset();
        var clock = Stopwatch.StartNew();
        // The measurement script samples the GPU counters from this moment, so both windows line up.
        await File.WriteAllTextAsync(options.OutPath + ".start", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        // loop-file=inf restarts the file every ~30 s and mpv resets its drop counters on each restart, so a plain
        // end-minus-start delta goes negative. Poll and accumulate increments instead (a decrease means a reset, so
        // the new value is the count since the reset). Drops in the last poll interval before a reset are lost.
        long drops = 0, decoderDrops = 0, mistimed = 0, delayed = 0;
        long lastDrop = dropStart, lastDecoder = decoderDropStart, lastMistimed = mistimedStart, lastDelayed = delayedStart;
        var ratios = new List<double>();
        var jitters = new List<double>();
        var avsyncs = new List<double>();
        var lastPos = posStart ?? 0;
        var loops = 0;
        var measureFor = TimeSpan.FromSeconds(options.Seconds);
        while (true)
        {
            var remaining = measureFor - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            await Task.Delay(remaining < PollInterval ? remaining : PollInterval);
            var dropNow = await LongAsync("frame-drop-count");
            var decoderNow = await LongAsync("decoder-frame-drop-count");
            var mistimedNow = await LongAsync("mistimed-frame-count");
            var posNow = await DoubleAsync("time-pos");
            var delayedNow = await LongAsync("vo-delayed-frame-count");
            delayed += delayedNow >= lastDelayed ? delayedNow - lastDelayed : delayedNow;
            lastDelayed = delayedNow;
            if (await DoubleAsync("vsync-ratio") is { } ratio) ratios.Add(ratio);
            if (await DoubleAsync("vsync-jitter") is { } jitter) jitters.Add(jitter);
            if (await DoubleAsync("avsync") is { } avsync) avsyncs.Add(avsync * 1000);
            drops += dropNow >= lastDrop ? dropNow - lastDrop : dropNow;
            decoderDrops += decoderNow >= lastDecoder ? decoderNow - lastDecoder : decoderNow;
            mistimed += mistimedNow >= lastMistimed ? mistimedNow - lastMistimed : mistimedNow;
            (lastDrop, lastDecoder, lastMistimed) = (dropNow, decoderNow, mistimedNow);
            if (posNow is { } pos)
            {
                if (pos < lastPos - 1)
                {
                    loops++;
                }

                lastPos = pos;
            }
        }

        // The window is closed by the last poll (<= one poll interval of CPU/render skew, negligible over 60 s).
        process.Refresh();
        var cpuEnd = process.TotalProcessorTime;
        var elapsed = clock.Elapsed;
        var (frames, intervals) = RenderFrameStats.Snapshot();
        double[] tickIntervals = ticks?.Stop() ?? [];
        Array.Sort(tickIntervals);

        var cpuPercent = (cpuEnd - cpuStart).TotalSeconds / elapsed.TotalSeconds / Environment.ProcessorCount * 100;
        var posEnd = await DoubleAsync("time-pos");
        var duration = await DoubleAsync("duration");
        var displayFps = await DoubleAsync("display-fps");

        Array.Sort(intervals);
        var snapshot = await SnapshotAsync(Math.Round(cpuPercent, 1), options.Seconds);

        var errors = new List<string>();
        if (snapshot.HwdecCurrent is null) errors.Add("hwdec-current is null");
        if (snapshot.VideoCodec is null) errors.Add("video-codec is null");
        if (snapshot.EstimatedVfFps is null) errors.Add("estimated-vf-fps is null");
        if (posStart is null || posEnd is null || (posEnd == posStart && loops == 0)) errors.Add("time-pos did not advance during the measurement");

        return snapshot with
        {
            DroppedFrames = drops,
            DecoderDroppedFrames = decoderDrops,
            MistimedFrames = mistimed,
            CpuPercentOfOneCore = Math.Round(cpuPercent * Environment.ProcessorCount, 1),
            Duration = duration,
            LoopsDuringMeasure = loops,
            TimePosStart = posStart,
            TimePosEnd = posEnd,
            DisplayFps = displayFps,
            VoDelayedFrames = delayed,
            CompositorTicksPerSecond = tickIntervals.Length > 0 ? Math.Round(tickIntervals.Length / (tickIntervals.Sum() / 1000), 1) : null,
            CompositorTickP50Ms = tickIntervals.Length > 0 ? Math.Round(Percentile(tickIntervals, 0.50), 2) : null,
            CompositorTickP99Ms = tickIntervals.Length > 0 ? Math.Round(Percentile(tickIntervals, 0.99), 2) : null,
            VsyncRatioMean = ratios.Count > 0 ? Math.Round(ratios.Average(), 3) : null,
            VsyncJitterMean = jitters.Count > 0 ? Math.Round(jitters.Average(), 5) : null,
            VsyncJitterMax = jitters.Count > 0 ? Math.Round(jitters.Max(), 5) : null,
            AvSyncMeanAbsMs = avsyncs.Count > 0 ? Math.Round(avsyncs.Average(Math.Abs), 2) : null,
            AvSyncMaxAbsMs = avsyncs.Count > 0 ? Math.Round(avsyncs.Max(Math.Abs), 2) : null,
            VideoSync = await player.GetPropertyStringAsync("video-sync"),
            Interpolation = await player.GetPropertyStringAsync("interpolation"),
            Tscale = await player.GetPropertyStringAsync("tscale"),
            RenderedFps = Math.Round(frames / elapsed.TotalSeconds, 2),
            FrameTimeP50Ms = Math.Round(Percentile(intervals, 0.50), 2),
            FrameTimeP99Ms = Math.Round(Percentile(intervals, 0.99), 2),
            FrameTimeMaxMs = intervals.Length > 0 ? Math.Round(intervals[^1], 2) : 0,
            Error = errors.Count > 0 ? string.Join("; ", errors) : null,
        };
    }

    /// <summary>
    /// Counts the compositor's own frame ticks (TopLevel.RequestAnimationFrame, which Avalonia drives from its render
    /// timer) so the spike can tell whether the UI renders at the display's refresh rate. Keeps the compositor ticking.
    /// </summary>
    private TickProbe StartTickProbe() => new(Avalonia.Controls.TopLevel.GetTopLevel(video));

    private sealed class TickProbe
    {
        private readonly List<double> _intervals = [];
        private readonly Avalonia.Controls.TopLevel? _top;
        private long _last;
        private bool _stopped;

        public TickProbe(Avalonia.Controls.TopLevel? top)
        {
            _top = top;
            _top?.RequestAnimationFrame(OnTick);
        }

        private void OnTick(TimeSpan _)
        {
            if (_stopped)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            if (_last != 0)
            {
                _intervals.Add((now - _last) * 1000.0 / Stopwatch.Frequency);
            }

            _last = now;
            _top?.RequestAnimationFrame(OnTick);
        }

        public double[] Stop()
        {
            _stopped = true;
            return [.. _intervals];
        }
    }

    private static double Percentile(double[] sorted, double fraction) =>
        sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(fraction * sorted.Length))];

    private SpikeResult Minimal(string? error) => new(
        Name: Path.GetFileNameWithoutExtension(options.Url),
        Gl: options.Gl,
        HwdecRequested: options.Hwdec,
        HwdecCurrent: null,
        VideoCodec: null,
        Resolution: null,
        ContainerFps: null,
        EstimatedVfFps: null,
        DroppedFrames: 0,
        DecoderDroppedFrames: 0,
        MistimedFrames: 0,
        CpuPercent: 0,
        MeasuredSeconds: 0,
        MpvVersion: null,
        RenderContextsCreated: MpvVideoView.RenderContextsCreated,
        FileLoadedCount: Volatile.Read(ref _fileLoaded),
        Error: error);

    private async Task<SpikeResult> SnapshotAsync(double cpuPercent, int seconds) => Minimal(null) with
    {
        HwdecCurrent = await player.GetPropertyStringAsync("hwdec-current"),
        VideoCodec = await player.GetPropertyStringAsync("video-codec"),
        Resolution = $"{await player.GetPropertyStringAsync("width")}x{await player.GetPropertyStringAsync("height")}",
        ContainerFps = await DoubleAsync("container-fps"),
        EstimatedVfFps = await DoubleAsync("estimated-vf-fps"),
        CpuPercent = cpuPercent,
        MeasuredSeconds = seconds,
        MpvVersion = await player.GetPropertyStringAsync("mpv-version"),
        Error = null,
    };

    private async Task<long> LongAsync(string property) =>
        long.TryParse(await player.GetPropertyStringAsync(property), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private async Task<double?> DoubleAsync(string property) =>
        double.TryParse(await player.GetPropertyStringAsync(property), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
}
