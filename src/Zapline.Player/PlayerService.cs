using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Zapline.Player.Errors;
using Zapline.Player.Mpv;
using Zapline.Player.Watchdog;

namespace Zapline.Player;

/// <summary>
/// IPlayer over one libmpv instance.
/// <para>
/// Threading: one dedicated worker thread ("player-worker") owns all player state and makes every mpv call.
/// Public methods, mpv event handlers (mpv event thread) and the 250 ms ticker only enqueue work, so the caller
/// never waits on mpv. That matters because the caller is usually the UI thread, which is also the render thread,
/// and libmpv's render API forbids any wait dependency from the render thread on a thread that calls mpv
/// (a loadfile can wait on vo_libmpv, which waits on the render thread).
/// </para>
/// <para>
/// <see cref="StatusChanged"/> is raised on the worker; marshal to the UI thread asynchronously (Post, not Invoke).
/// Never call <see cref="Dispose"/> from a <see cref="StatusChanged"/> handler. Dispose only after any render
/// context is freed.
/// </para>
/// </summary>
public sealed partial class PlayerService : IPlayer
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WorkerJoinTimeout = TimeSpan.FromSeconds(5);

    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Thread _worker;
    private readonly PlaybackWatchdog _watchdog;
    private readonly TimeProvider _time;
    private readonly long _epoch;
    private readonly ITimer _ticker;
    private volatile PlayerStatus _status = new(PlayerState.Idle);
    private volatile PlayRequest? _current;
    private int _disposed;
    private int _tickQueued;

    // Worker-only state.
    private int _volume = 100;
    private bool _muted;
    private AspectMode _aspect = AspectMode.Auto;
    private bool _film;
    private bool _filmApplied;
    private readonly string _configuredHwdec;
    private string _configuredDeinterlace;
    private bool _evenAuto = true;     // Settings → Playback → Even out film frame timing
    private bool _evenApplied;         // the re-spacing vf is on the running stream
    private bool _evenDecided;         // this load's stream has been looked at (applied or not)
    private MpvEndFile? _pendingEnd; // an error end held for one tick (worker only)
    private long _fileLoadedAt;        // _time timestamp of FILE_LOADED, for the settle delay
    private static readonly TimeSpan EvenSettle = TimeSpan.FromSeconds(2); // estimated-vf-fps needs a few dozen frames
    private static readonly TimeSpan EvenGiveUp = TimeSpan.FromSeconds(20);
    private bool _paused;
    private bool _pausedForCache;
    private double? _position;
    private double? _duration;
    private PlaybackPosition? _publishedPosition;

    // Stale-event filter (worker-only). mpv can still deliver events for a file after we issued a loadfile that
    // replaces it: its END_FILE, a late PLAYBACK_RESTART, property changes and FFmpeg error lines. loadfile is
    // synchronous and "replace" leaves only the new entry in the playlist, so right after it (on the worker, which
    // issues every load) playlist/0/id is the new entry's id: _expectedEntryId. END_FILE counts only if it carries
    // that id. Every other per-file event of the new entry comes after its START_FILE, so those count only once
    // START_FILE(_expectedEntryId) has been seen (_started). A loaded entry that mpv replaces before starting simply
    // never matches, and a START_FILE for any other id makes everything after it stale again.
    // A playlist redirect (.m3u/.pls) moves _expectedEntryId to the first inserted entry and remembers the inserted
    // range: when an entry in that range fails and a later one exists, mpv advances to it on its own, so we follow
    // (mirror fallback) instead of telling the watchdog. Stop, failure and shutdown set _expectedEntryId to -1.
    private long _expectedEntryId = -1;
    private bool _started;
    private bool _fileLoaded; // FILE_LOADED seen for the expected entry: track-list changes before it are mpv still filling it in
    private long _redirectLastEntryId = -1;

    public PlayerService(
        IReadOnlyDictionary<string, string>? optionOverrides = null,
        WatchdogOptions? watchdogOptions = null,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _epoch = _time.GetTimestamp();
        _watchdog = new PlaybackWatchdog(watchdogOptions ?? WatchdogOptions.Default);

        var options = new Dictionary<string, string>(MpvDefaults.Options);
        if (optionOverrides is not null)
        {
            foreach (var (name, value) in optionOverrides)
            {
                options[name] = value;
            }
        }

        _configuredHwdec = options.GetValueOrDefault("hwdec", "auto-safe");
        _configuredDeinterlace = options.GetValueOrDefault("deinterlace", "auto");
        Mpv = new MpvClient(options);
        try
        {
            Mpv.StartFile += id => Post(() => OnStartFile(id));
            Mpv.FileLoaded += () => Post(OnFileLoaded);
            Mpv.PlaybackRestart += () => Post(OnPlaybackRestart);
            Mpv.EndFile += end => Post(() => OnEndFile(end));
            Mpv.PropertyChanged += (name, value) => Post(() => OnPropertyChanged(name, value));
            Mpv.LogMessage += OnLogMessage;
            Mpv.Shutdown += () => Post(OnShutdown);
            Mpv.Observe("time-pos", MpvFormat.Double);
            Mpv.Observe("duration", MpvFormat.Double);
            Mpv.Observe("pause", MpvFormat.Flag);
            Mpv.Observe("paused-for-cache", MpvFormat.Flag);
            Mpv.Observe("eof-reached", MpvFormat.Flag);
            Mpv.Observe("track-list", MpvFormat.None);
        }
        catch
        {
            Mpv.Dispose();
            throw;
        }

        _worker = new Thread(RunWorker) { IsBackground = true, Name = "player-worker" };
        _worker.Start();
        _ticker = _time.CreateTimer(_ => PostTick(), null, TickInterval, TickInterval);
    }

    public event Action<PlayerStatus>? StatusChanged;

    public event Action<PlaybackPosition>? PositionChanged;

    public event Action<PlayRequest?, IReadOnlyList<MediaTrack>>? TracksChanged;

    /// <summary>
    /// The underlying client, for the video view's render context and diagnostics. Don't call mpv functions on it
    /// from the UI/render thread; use <see cref="GetPropertyStringAsync"/>.
    /// </summary>
    public MpvClient Mpv { get; }

    /// <summary>The latest status; readable from any thread.</summary>
    public PlayerStatus Status => _status;

    /// <summary>The request being played, as of the last processed command; readable from any thread.</summary>
    public PlayRequest? Current => _current;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Monotonic clock for the watchdog: immune to wall-clock corrections.</summary>
    private DateTimeOffset Now => DateTimeOffset.UnixEpoch + _time.GetElapsedTime(_epoch);

    private bool Stale => !_started;

    public void Load(PlayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Post(() => LoadCore(request));
    }

    public void Stop() => Post(() =>
    {
        _watchdog.Stop();
        _current = null;
        StopMpv();
        SetStatus(new PlayerStatus(PlayerState.Idle));
    });

    public void TogglePause() => Post(() =>
    {
        if (_current is not null)
        {
            Mpv.TryCommand("cycle", "pause");
        }
    });

    public void SetVolume(int volume) => Post(() =>
    {
        _volume = Math.Clamp(volume, 0, 100);
        Mpv.TrySetProperty("volume", _volume.ToString(CultureInfo.InvariantCulture));
        SetStatus(_status); // restamps the volume and notifies
    });

    public void SetMute(bool muted) => Post(() =>
    {
        _muted = muted;
        Mpv.TrySetProperty("mute", muted ? "yes" : "no");
        SetStatus(_status);
    });

    public void SetAspect(AspectMode mode) => Post(() =>
    {
        _aspect = mode;
        Mpv.TrySetProperty("video-aspect-override", AspectModes.MpvValue(mode));
    });

    public void SetDisplayRefreshRate(double? hz) => Post(() =>
        Mpv.TrySetProperty("display-fps-override", hz is > 0 ? hz.Value.ToString("0.###", CultureInfo.InvariantCulture) : "0"));

    public void SetFilmMode(bool on) => Post(() =>
    {
        _film = on;
        ApplyFilm();
    });

    /// <summary>
    /// Settings → Playback → Deinterlace: automatic or off, applied to the running stream at once (an mpv property; the connection
    /// is not reopened). While film mode is on the deinterlacer stays off whatever is chosen. Queued.
    /// </summary>
    public void SetDeinterlace(bool auto) => Post(() =>
    {
        _configuredDeinterlace = auto ? "auto" : "no";
        if (!_filmApplied && Mpv.TrySetProperty("deinterlace", _configuredDeinterlace) < 0)
        {
            Trace.TraceWarning("deinterlace could not be applied (rejected by mpv)");
        }
    });

    /// <summary>
    /// Settings → Playback → Even out film frame timing: automatic or off, applied to the running stream at once. Queued.
    /// Film mode wins while it is on: it replaces the filter chain, and the re-spacing is not applied then.
    /// </summary>
    public void SetEvenFilmTiming(bool auto) => Post(() =>
    {
        _evenAuto = auto;
        _evenDecided = false; // look again: on starts the check, off removes the filter
        if (!auto)
        {
            RemoveEvenTiming();
        }
    });

    /// <summary>Worker only. The tick: once the stream's rates have settled, decides whether to re-space its frames (once per load).</summary>
    private void CheckEvenTiming()
    {
        if (_evenDecided || !_evenAuto || _film || _filmApplied || Stale || !_fileLoaded)
        {
            return;
        }

        var sinceLoad = _time.GetElapsedTime(_fileLoadedAt);
        if (sinceLoad < EvenSettle)
        {
            return;
        }

        // estimated-vf-fps is a running mean and keeps moving for a while: look every tick, and give up on a stream that has
        // not matched by EvenGiveUp (a stream stays decided once the filter is on).
        var container = Mpv.GetDouble("container-fps");
        var estimated = Mpv.GetDouble("estimated-vf-fps");
        if (container is not null && estimated is not null && EvenTiming.Applies(container, estimated))
        {
            _evenDecided = true;
            if (Mpv.TrySetProperty("vf", EvenTiming.Filter(estimated.Value)) < 0)
            {
                Trace.TraceWarning("even film timing could not be applied (vf rejected by mpv)");
                return;
            }

            _evenApplied = true;
        }
        else if (sinceLoad >= EvenGiveUp)
        {
            _evenDecided = true;
        }
    }

    /// <summary>Worker only. Takes the re-spacing filter off the chain (film mode's own filter is not ours to touch).</summary>
    private void RemoveEvenTiming()
    {
        if (_evenApplied && !_filmApplied)
        {
            Mpv.TrySetProperty("vf", "");
        }

        _evenApplied = false;
    }

    /// <summary>
    /// Worker only. Puts mpv's decoder and filter chain in line with <see cref="_film"/>, only when they differ from what
    /// is applied (re-setting an unchanged <c>vf</c> or <c>hwdec</c> would rebuild the chain for nothing). The decoder is
    /// switched first so the filter never sees hardware frames; a failure leaves it unapplied for the next load to retry.
    /// </summary>
    private void ApplyFilm()
    {
        if (_film == _filmApplied)
        {
            return;
        }

        var hwdec = _film ? FilmMode.Hwdec(_configuredHwdec) : _configuredHwdec;
        var vf = _film ? FilmMode.Filter : "";
        // mpv's auto deinterlacer sits in the output chain before the user vf: left on, it would feed 50 fields/s into decimate.
        var failed = Mpv.TrySetProperty("deinterlace", _film ? "no" : _configuredDeinterlace) < 0;
        failed |= Mpv.TrySetProperty("hwdec", hwdec) < 0;
        failed |= Mpv.TrySetProperty("vf", vf) < 0;
        if (failed)
        {
            Trace.TraceWarning("film mode could not be applied (hwdec/vf rejected by mpv)");
            return;
        }

        _filmApplied = _film;
        if (!_film)
        {
            _fileLoadedAt = _time.GetTimestamp(); // the estimate still reads the film chain's rate: give it a fresh settle
        }

        _evenApplied = false; // film mode's vf replaced ours, or "" cleared it
        _evenDecided = false; // leaving film mode: look at the stream again
    }

    public void Seek(double seconds, SeekMode mode) => Post(() =>
    {
        if (_current?.Kind != StreamKind.Vod || Stale || _expectedEntryId < 0 || double.IsNaN(seconds))
        {
            return;
        }

        if (_status.State == PlayerState.Ended)
        {
            Mpv.TrySetProperty("pause", "no"); // keep-open paused at the end; a seek back means "go on watching"
        }

        var value = seconds.ToString("0.###", CultureInfo.InvariantCulture);
        if (Mpv.TryCommand("seek", value, mode == SeekMode.Relative ? "relative" : "absolute") >= 0)
        {
            _watchdog.OnSeek(Now);
        }
    });

    public void Replay() => Seek(0, SeekMode.Absolute);

    public void SetAudioTrack(long id) => Post(() =>
    {
        if (_current is not null)
        {
            Mpv.TrySetProperty("aid", id.ToString(CultureInfo.InvariantCulture));
            PublishTracks();
        }
    });

    public void SetSubtitleTrack(long? id) => Post(() =>
    {
        if (_current is not null)
        {
            Mpv.TrySetProperty("sid", id is { } v ? v.ToString(CultureInfo.InvariantCulture) : "no");
            PublishTracks();
        }
    });

    public void Retry() => Post(() =>
    {
        if (_current is { } request)
        {
            LoadCore(request);
        }
    });

    /// <summary>Reads an mpv property on the worker. Completes with null after dispose or if the property is unavailable.</summary>
    public Task<string?> GetPropertyStringAsync(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = _work.Writer.TryWrite(() =>
        {
            try
            {
                result.TrySetResult(IsDisposed ? null : Mpv.GetString(name));
            }
            catch (Exception ex)
            {
                result.TrySetException(ex);
            }
        });
        if (!queued)
        {
            result.TrySetResult(null);
        }

        return result.Task;
    }

    public Task<PlaybackStats> GetStatsAsync()
    {
        var result = new TaskCompletionSource<PlaybackStats>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = _work.Writer.TryWrite(() =>
        {
            try
            {
                result.TrySetResult(IsDisposed ? PlaybackStats.Empty(_status) : ReadStats());
            }
            catch (Exception ex)
            {
                result.TrySetException(ex);
            }
        });
        if (!queued)
        {
            result.TrySetResult(PlaybackStats.Empty(_status));
        }

        return result.Task;
    }

    private bool _cacheSubKeyFailed; // worker thread only

    [System.Text.RegularExpressions.GeneratedRegex("\"total-bytes\":(\\d+)")]
    private static partial System.Text.RegularExpressions.Regex TotalBytes();

    /// <summary>Worker thread only.</summary>
    private PlaybackStats ReadStats()
    {
        string? S(string name) => Mpv.GetString(name) is { Length: > 0 } v ? v : null;
        double? D(string name) => Mpv.GetDouble(name);
        int? I(string name) => D(name) is { } d ? (int)d : null;
        long? L(string name) => D(name) is { } d ? (long)d : null;
        bool? Flag(string name) => S(name) is { } v ? v == "yes" : null;

        // demuxer-cache-state is a node map: try the sub-property; if it is unavailable, remember that and parse the
        // JSON node form (with a generated regex) instead of retrying the sub-key on every poll.
        long? cacheBytes = null;
        if (!_cacheSubKeyFailed)
        {
            cacheBytes = L("demuxer-cache-state/total-bytes");
            _cacheSubKeyFailed = cacheBytes is null;
        }

        if (cacheBytes is null && S("demuxer-cache-state") is { } cacheState
            && TotalBytes().Match(cacheState) is { Success: true } m)
        {
            cacheBytes = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        return new PlaybackStats(
            _status,
            S("path"),
            S("file-format"),
            S("video-codec"),
            S("current-tracks/video/codec-profile"),
            I("video-params/w"),
            I("video-params/h"),
            I("dwidth"),
            I("dheight"),
            D("container-fps"),
            D("estimated-vf-fps"),
            S("video-params/pixelformat"),
            S("video-params/colormatrix"),
            S("video-params/primaries"),
            S("video-params/gamma"),
            S("audio-codec-name"),
            I("audio-params/samplerate"),
            S("audio-params/hr-channels"),
            D("video-bitrate"),
            D("audio-bitrate"),
            Mpv.GetString("hwdec-current"),
            L("decoder-frame-drop-count"),
            L("frame-drop-count"),
            L("vo-delayed-frame-count"),
            D("avsync"),
            D("display-fps"),
            D("demuxer-cache-duration"),
            D("cache-speed"),
            cacheBytes,
            I("cache-buffering-state"),
            S("paused-for-cache") is { } pfc ? pfc == "yes" : null,
            L("mistimed-frame-count"),
            D("vsync-jitter"),
            D("vsync-ratio"),
            Flag("video-frame-info/interlaced"),
            Flag("video-frame-info/tff"),
            Flag("deinterlace-active"),
            _evenApplied);
    }

    public void Dispose()
    {
        if (Thread.CurrentThread == _worker)
        {
            throw new InvalidOperationException("PlayerService.Dispose must not be called from a StatusChanged handler.");
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ticker.Dispose();
        _work.Writer.TryComplete();
        if (!_worker.Join(WorkerJoinTimeout))
        {
            // MpvHandle is a SafeHandle, so destroying it is deferred until any mpv call the worker is inside returns.
            Trace.TraceWarning("player-worker did not stop in time; disposing mpv anyway");
        }

        // Last: MpvClient.Dispose joins the mpv event thread, whose handlers only enqueue.
        Mpv.Dispose();
    }

    /// <summary>Enqueues work for the worker; skipped once disposed. Internal for tests.</summary>
    internal bool Post(Action work) => _work.Writer.TryWrite(() =>
    {
        if (!IsDisposed)
        {
            work();
        }
    });

    /// <summary>At most one tick is queued at a time, so a stuck worker cannot build a backlog of ticks.</summary>
    private void PostTick()
    {
        if (Interlocked.Exchange(ref _tickQueued, 1) == 0)
        {
            Post(() =>
            {
                Volatile.Write(ref _tickQueued, 0);
                OnTick();
            });
        }
    }

    /// <summary>Visible state while the watchdog considers playback healthy. Internal for tests.</summary>
    internal static PlayerState VisibleState(bool paused, bool pausedForCache) =>
        pausedForCache ? PlayerState.Buffering : paused ? PlayerState.Paused : PlayerState.Playing;

    private void RunWorker()
    {
        var reader = _work.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out var work))
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"player-worker item failed: {ex}");
                }
            }
        }
    }

    private void LoadCore(PlayRequest request)
    {
        _current = request;
        _watchdog.Start(request.Kind, Now, request.StartSeconds);
        if (IssueLoad(request, request.StartSeconds))
        {
            SetStatus(new PlayerStatus(PlayerState.Loading));
        }
    }

    /// <summary>Issues loadfile and records the new entry id. On failure, fails playback and returns false.</summary>
    private bool IssueLoad(PlayRequest request, double? startSeconds)
    {
        // keep-open pauses VOD at EOF; a reload or a new stream must start unpaused.
        Mpv.TrySetProperty("pause", "no");
        Mpv.TrySetProperty("video-aspect-override", AspectModes.MpvValue(_aspect)); // re-applied on every load
        ApplyFilm(); // hwdec + vf are in place before loadfile
        RemoveEvenTiming(); // a new stream gets its own look
        _evenDecided = false;
        _paused = false;
        _position = null;
        _duration = null;
        _publishedPosition = null;
        _pausedForCache = false;
        var result = Mpv.TryCommand(LoadCommand.Build(request, startSeconds));
        if (result < 0)
        {
            return FailLoad($"loadfile failed: {MpvNative.ErrorString(result)} ({result})");
        }

        if (!long.TryParse(Mpv.GetString("playlist/0/id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var entryId))
        {
            return FailLoad("could not read the new playlist entry id");
        }

        _expectedEntryId = entryId;
        _started = false;
        _fileLoaded = false;
        _redirectLastEntryId = -1;
        return true;
    }

    private bool FailLoad(string reason)
    {
        Trace.TraceError($"mpv {reason}");
        StopMpv();
        _watchdog.Stop();
        SetStatus(new PlayerStatus(PlayerState.Error, Error: PlaybackErrorKind.Unknown));
        return false;
    }

    private void StopMpv()
    {
        Mpv.TryCommand("stop");
        ForgetEntry();
    }

    private void ForgetEntry()
    {
        _expectedEntryId = -1;
        _started = false;
        _fileLoaded = false;
        _redirectLastEntryId = -1;
    }

    private void OnStartFile(long entryId)
    {
        _started = entryId == _expectedEntryId;
        _fileLoaded = false;
    }

    private void OnFileLoaded()
    {
        // FILE_LOADED carries no entry id; after START_FILE(expected) it can only be the current entry's.
        if (!Stale)
        {
            _watchdog.OnFileLoaded();
            _fileLoaded = true;
            _fileLoadedAt = _time.GetTimestamp();
            PublishTracks();
        }
    }

    private void OnPlaybackRestart()
    {
        if (Stale)
        {
            return;
        }

        _watchdog.OnPlaybackRestart(Now);
        if (_watchdog.State == WatchdogState.Playing)
        {
            SetStatus(new PlayerStatus(VisibleState(_paused, _pausedForCache)));
        }
    }

    private void OnEndFile(MpvEndFile end)
    {
        if (end.PlaylistEntryId != _expectedEntryId)
        {
            return;
        }

        if (end.Reason == MpvEndFileReason.Redirect)
        {
            if (end.PlaylistInsertNumEntries <= 0)
            {
                FailLoad("playlist redirect had no entries");
                return;
            }

            // A playlist (.m3u/.pls) expanded into its entries; follow the first one. The watchdog ignores Redirect.
            _expectedEntryId = end.PlaylistInsertId;
            _started = false;
            _redirectLastEntryId = end.PlaylistInsertId + end.PlaylistInsertNumEntries - 1;
        }
        else if (end.Reason == MpvEndFileReason.Error && end.PlaylistEntryId < _redirectLastEntryId)
        {
            // Mirror fallback: mpv moves on to the next inserted entry by itself.
            _expectedEntryId = end.PlaylistEntryId + 1;
            _started = false;
            return;
        }

        if (end.Reason == MpvEndFileReason.Error && !_watchdog.HasNetworkError && _pendingEnd is null)
        {
            // mpv delivers END_FILE before the log lines queued with it (the "HTTP error 403" line): hold the end for one worker
            // tick so the status is known when it is classified.
            _pendingEnd = end;
            return;
        }

        Apply(_watchdog.OnEndFile(end, Now));
    }

    /// <summary>Worker only. Classifies an error end that was held for one tick (dropped when a newer load replaced it).</summary>
    private void FlushPendingEnd()
    {
        if (_pendingEnd is not { } end)
        {
            return;
        }

        _pendingEnd = null;
        if (end.PlaylistEntryId == _expectedEntryId)
        {
            Apply(_watchdog.OnEndFile(end, Now));
        }
    }

    private void OnPropertyChanged(string name, object? value)
    {
        var now = Now;
        switch (name)
        {
            case "time-pos" when value is double position && !Stale:
                _position = position;
                _watchdog.OnPosition(position, now);
                break;
            case "duration" when !Stale:
                _duration = value as double?;
                _watchdog.OnDuration(value as double?);
                break;
            case "track-list" when !Stale && _fileLoaded:
                PublishTracks();
                break;
            case "pause" when value is bool paused:
                _paused = paused;
                _watchdog.OnPaused(paused, now);
                RefreshVisibleState();
                break;
            case "paused-for-cache" when value is bool waiting && !Stale:
                _pausedForCache = waiting;
                _watchdog.OnPausedForCache(waiting, now);
                RefreshVisibleState();
                break;
            case "eof-reached" when value is true && _current?.Kind == StreamKind.Vod && !Stale:
                // With keep-open=yes mpv reports VOD EOF here instead of as an end-file event.
                Apply(_watchdog.OnEndFile(new MpvEndFile(MpvEndFileReason.Eof, 0, _expectedEntryId), now));
                break;
        }
    }

    private void RefreshVisibleState()
    {
        if (_status.State is PlayerState.Playing or PlayerState.Paused or PlayerState.Buffering)
        {
            SetStatus(new PlayerStatus(VisibleState(_paused, _pausedForCache)));
        }
    }

    private void OnLogMessage(MpvLogMessage message)
    {
        // Parse on the mpv event thread; only matching lines reach the worker.
        if (NetworkErrorParser.TryParse(message.Text) is { } error)
        {
            Post(() =>
            {
                // The new file's FFmpeg open happens after its START_FILE, so errors seen before it are old.
                if (!Stale)
                {
                    _watchdog.OnNetworkError(error);
                }
            });
        }
    }

    private void OnShutdown()
    {
        // The core quit on its own (not via Dispose): nothing more will play on this instance.
        _watchdog.Stop();
        ForgetEntry();
        SetStatus(new PlayerStatus(PlayerState.Error, Error: PlaybackErrorKind.Unknown));
    }

    private void OnTick()
    {
        if (_pendingEnd is not null)
        {
            Post(FlushPendingEnd); // behind anything already queued, such as the log line that arrived with the end
        }

        Apply(_watchdog.Tick(Now));
        PublishPosition();
        CheckEvenTiming();
    }

    private void PublishPosition()
    {
        if (_current?.Kind != StreamKind.Vod || Stale || _position is not { } seconds)
        {
            return;
        }

        var position = new PlaybackPosition(seconds, _duration is > 0 ? _duration : null, _current);
        if (position == _publishedPosition)
        {
            return;
        }

        _publishedPosition = position;
        try
        {
            PositionChanged?.Invoke(position);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"PositionChanged handler failed: {ex}");
        }
    }

    private void PublishTracks()
    {
        var tracks = TrackList.Parse(Mpv.GetString("track-list"));
        try
        {
            TracksChanged?.Invoke(_current, tracks);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"TracksChanged handler failed: {ex}");
        }
    }

    private void Apply(WatchdogAction? action)
    {
        switch (action)
        {
            case WatchdogAction.Reconnecting reconnecting:
                SetStatus(new PlayerStatus(PlayerState.Reconnecting, reconnecting.Attempt, reconnecting.MaxAttempts));
                break;
            case WatchdogAction.Reload reload when _current is { } request:
                if (IssueLoad(request, reload.StartSeconds))
                {
                    SetStatus(new PlayerStatus(PlayerState.Reconnecting, reload.Attempt, reload.MaxAttempts));
                }

                break;
            case WatchdogAction.Failed failed:
                StopMpv();
                SetStatus(new PlayerStatus(PlayerState.Error, Error: failed.Kind));
                break;
            case WatchdogAction.OffAir:
                StopMpv();
                SetStatus(new PlayerStatus(PlayerState.Error, Error: PlaybackErrorKind.OffAir));
                break;
            case WatchdogAction.OffAirReload when _current is { } offAirRequest:
                if (IssueLoad(offAirRequest, null))
                {
                    SetStatus(new PlayerStatus(PlayerState.Loading));
                }

                break;
            case WatchdogAction.NaturalEnd:
                SetStatus(new PlayerStatus(PlayerState.Ended)); // D1
                break;
        }
    }

    private void SetStatus(PlayerStatus status)
    {
        status = status with { Volume = _volume, Muted = _muted }; // every status carries the current audio state
        if (status == _status)
        {
            return;
        }

        _status = status;
        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            // A throwing subscriber must not abort the rest of the work item.
            Trace.TraceError($"StatusChanged handler failed: {ex}");
        }
    }
}
