using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Controls;
using Zapline.App.Stats;
using Avalonia.Threading;
using Zapline.Player;

namespace Zapline.App.ViewModels;

/// <summary>
/// "Stats for nerds". Polls <see cref="IPlayer.GetStatsAsync"/> (one worker hop) every <c>interval</c>, only while
/// visible. Visibility lives for the session (not persisted). Sparklines cover 60 s (120 samples at 500 ms).
/// </summary>
public sealed partial class StatsViewModel : ObservableObject
{
    public const int SparklineSamples = 120;
    private readonly IPlayer _player;
    private readonly Func<string?> _channel;
    private readonly TimeSpan _interval;
    private readonly Func<AspectMode> _aspect;
    private readonly Func<bool> _film;
    private readonly Func<bool> _isVod; // U2: a movie or episode is a "Title", not a "Channel"
    private readonly ProcessSampler _process = new();
    private readonly UiStallMonitor _stalls = new();
    private readonly GcPauseSampler _gc = new();
    private CancellationTokenSource? _cts;
    private Task? _inflight;
    private long? _lastDecoderDrops;
    private long? _lastVoDrops;

    public StatsViewModel(IPlayer player, Func<string?> channel, TimeSpan? interval = null, Func<AspectMode>? aspect = null, Func<bool>? film = null, Func<bool>? isVod = null)
    {
        _isVod = isVod ?? (() => false);
        _aspect = aspect ?? (() => AspectMode.Auto);
        _film = film ?? (() => false);
        _player = player;
        _channel = channel;
        _interval = interval ?? TimeSpan.FromMilliseconds(500);
    }

    /// <summary>
    /// Literal account secrets (username, password, ...) of the active profile, masked out of the URL row and the
    /// copied text. Set by the Live view model per catalog load. Never logged.
    /// </summary>
    public Func<IReadOnlyList<string>> Secrets { get; set; } = static () => [];

    private const int EstimateWindow = 20; // 10 s at the 500 ms poll
    private readonly Queue<double> _speedWindow = new();

    public ObservableCollection<StatRowItem> Rows { get; } = [];

    public RingBuffer BufferHealth { get; } = new(SparklineSamples);

    public RingBuffer Speed { get; } = new(SparklineSamples);

    public RingBuffer Drops { get; } = new(SparklineSamples);

    /// <summary>Bumped after each poll so sparklines redraw.</summary>
    [ObservableProperty]
    public partial int Revision { get; set; }

    [ObservableProperty]
    public partial bool IsVisible { get; set; }

    /// <summary>
    /// False while the overlay's host is not shown (the video frame is hidden on non-Live pages and onboarding).
    /// Polling needs both this and <see cref="IsVisible"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool IsHostShown { get; set; } = true;

    [ObservableProperty]
    public partial string BufferHealthText { get; set; } = StatsFormatter.NotAvailable;

    [ObservableProperty]
    public partial string SpeedText { get; set; } = StatsFormatter.NotAvailable;

    [ObservableProperty]
    public partial string DropsText { get; set; } = StatsFormatter.NotAvailable;

    public int Polls { get; private set; }

    /// <summary>The text "Copy stats" puts on the clipboard (credentials masked).</summary>
    public string CopyText => StatsFormatter.CopyText(Rows.Select(r => new StatRow(r.Section, r.Label, r.Value)).ToList(), DateTimeOffset.Now, Secrets());

    [RelayCommand]
    public void Toggle() => IsVisible = !IsVisible;

    [RelayCommand]
    private void Close() => IsVisible = false;

    partial void OnIsVisibleChanged(bool value) => UpdatePolling();

    partial void OnIsHostShownChanged(bool value) => UpdatePolling();

    private void UpdatePolling()
    {
        var wasPolling = _cts is not null;
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        cts?.Dispose();
        if (!IsVisible || !IsHostShown)
        {
            _stalls.Stop();
            return;
        }

        if (!wasPolling)
        {
            // Fresh session: don't diff against counters or samples from before the pause.
            _lastDecoderDrops = null;
            _lastVoDrops = null;
            _process.Reset();
            _gc.Reset();
            _stalls.Start();
            BufferHealth.Clear();
            Speed.Clear();
            _speedWindow.Clear();
            Drops.Clear();
        }

        var next = _cts = new CancellationTokenSource();
        _ = PollAsync(next.Token);
    }

    private async Task PollAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // At most one GetStatsAsync outstanding, even across a stop/start.
                if (_inflight is { IsCompleted: false } pending)
                {
                    await pending.WaitAsync(ct);
                }

                var call = _player.GetStatsAsync();
                _inflight = call;
                var stats = await call;
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (RenderFrameStats.Flowing)
                {
                    // Not in the same commit as a video frame: wait for one to be composed, then update in the gap before the next.
                    await RenderFrameStats.AfterNextFrameAsync(TimeSpan.FromMilliseconds(100), ct);
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    await Dispatcher.UIThread.InvokeAsync(() => Apply(stats), DispatcherPriority.Background, ct);
                }
                else
                {
                    Apply(stats);
                }

                await Task.Delay(_interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // One bad poll must not end the loop. The message may echo a URL, so mask it.
                System.Diagnostics.Debug.WriteLine("Stats poll failed: " + Zapline.Core.Sources.Redact.Text(ex.Message, Secrets().ToArray()));
                try
                {
                    await Task.Delay(_interval, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void Apply(PlaybackStats stats)
    {
        Polls++;
        var (cpu, workingSet) = _process.Sample();
        _speedWindow.Enqueue(stats.CacheSpeedBytesPerSecond ?? 0);
        while (_speedWindow.Count > EstimateWindow)
        {
            _speedWindow.Dequeue();
        }

        var estimate = stats.VideoBitrate is > 0 ? null : StatsFormatter.EstimateVideoBitrate([.. _speedWindow], stats.AudioBitrate);
        var (stallCount, stallLongest) = _stalls.Summary();
        var (gcPause, gen2) = _gc.Sample();
        var diagnostics = new StallSample(RenderCallStats.MaxMs(), stallCount, stallLongest, gcPause, gen2);
        var rows = StatsFormatter.Rows(stats, _channel(), RenderCadence.Sample(), cpu, workingSet, Secrets(), estimate, _aspect(), _film(), _isVod() ? "Title" : "Channel", diagnostics);
        if (Rows.Count == rows.Count)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                Rows[i].Update(rows[i]);
            }
        }
        else
        {
            Rows.Clear();
            foreach (var r in rows)
            {
                Rows.Add(new StatRowItem(r));
            }
        }

        var decoder = Delta(stats.DecoderFrameDrops, ref _lastDecoderDrops);
        var vo = Delta(stats.VoFrameDrops, ref _lastVoDrops);
        var drops = (stats.VoFrameDrops ?? 0) + (stats.DecoderFrameDrops ?? 0);
        BufferHealth.Add(stats.CacheDurationSeconds ?? 0);
        Speed.Add((stats.CacheSpeedBytesPerSecond ?? 0) * 8 / 1_000_000);
        Drops.Add(decoder + vo);
        BufferHealthText = stats.CacheDurationSeconds is { } c ? c.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s" : StatsFormatter.NotAvailable;
        SpeedText = StatsFormatter.ConnectionSpeed(stats);
        DropsText = drops.ToString(System.Globalization.CultureInfo.InvariantCulture) + " total";
        Revision++;
    }

    /// <summary>Growth since the last poll; a decrease means mpv reset the counter, so the new value is the delta.</summary>
    private static long Delta(long? current, ref long? last)
    {
        var value = current ?? 0;
        var delta = last is { } l ? (value >= l ? value - l : value) : 0;
        last = value;
        return delta;
    }
}

/// <summary>A display row whose value is updated in place, so the list doesn't replace items every poll.</summary>
public sealed partial class StatRowItem : ObservableObject
{
    public StatRowItem(StatRow row)
    {
        Section = row.Section;
        Label = row.Label;
        Value = row.Value;
    }

    public string Section { get; private set; }

    public string Label { get; private set; }

    [ObservableProperty]
    public partial string Value { get; set; }

    public void Update(StatRow row)
    {
        Section = row.Section;
        Label = row.Label;
        Value = row.Value;
    }
}
