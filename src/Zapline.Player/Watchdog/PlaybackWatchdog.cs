using Zapline.Player.Errors;
using Zapline.Player.Mpv;

namespace Zapline.Player.Watchdog;

/// <summary>
/// Pure playback-health state machine (spec §5.4). Feed it player events and periodic ticks;
/// it answers with the action to take. Not thread-safe: callers serialize access.
/// </summary>
public sealed class PlaybackWatchdog(WatchdogOptions options)
{
    private StreamKind _kind;
    private DateTimeOffset _loadStartedAt;
    private DateTimeOffset _lastProgressAt;
    private DateTimeOffset _healthySince;
    private bool _healthyResetDone;
    private DateTimeOffset _retryAt;
    private double? _duration;
    private double? _finiteDuration; // last duration mpv reported for this load; survives mpv clearing it at end of file
    private double? _clipPosition; // last position seen in this load (LastPosition carries over reloads, this does not)
    private bool _offAirRetried;
    private bool _offAirRetryPending;
    private bool _paused;
    private bool _pausedForCache;
    private NetworkError? _networkError;
    private bool _playedPosition; // LastPosition was reported while playing in this attempt, not the requested start or a reload's seek
    private double? _stoppedAt; // D2: where the VOD picture last stopped; every retry rewinds from here until playback moves on

    public WatchdogState State { get; private set; } = WatchdogState.Idle;
    public int Attempt { get; private set; }
    public int MaxAttempts => options.Backoff.Count;
    public double? LastPosition { get; private set; }

    public void Start(StreamKind kind, DateTimeOffset now, double? startSeconds = null)
    {
        _kind = kind;
        Attempt = 0;
        LastPosition = startSeconds;
        _playedPosition = false;
        _stoppedAt = null;
        _duration = null;
        _offAirRetried = false;
        _offAirRetryPending = false;
        _paused = false;
        BeginLoading(now);
    }

    public void Stop() => State = WatchdogState.Idle;

    public void OnPlaybackRestart(DateTimeOffset now)
    {
        if (State is WatchdogState.Loading or WatchdogState.Ended)
        {
            State = WatchdogState.Playing;
            _healthySince = now;
            _healthyResetDone = false;
            _pausedForCache = false;
        }

        _lastProgressAt = now;
    }

    public void OnPosition(double position, DateTimeOffset now)
    {
        if (LastPosition == position)
        {
            return;
        }

        LastPosition = position;
        if (State == WatchdogState.Playing && (_stoppedAt is not { } stopped || position >= stopped))
        {
            // Only a position reported after playback (re)started, and past the previous stop point, is a new stop point: a
            // reload's own start, or the few frames replayed from the rewind, is not, so a flapping connection does not walk
            // the picture backwards again and again (D2).
            _playedPosition = true;
        }

        _clipPosition = position;
        _lastProgressAt = now;
    }

    public void OnDuration(double? duration)
    {
        _duration = duration;
        if (duration is > 0)
        {
            _finiteDuration = duration;
        }
    }

    /// <summary>The player issued a seek: progress restarts from now (a slow seek over the network is not a stall).</summary>
    public void OnSeek(DateTimeOffset now)
    {
        _stoppedAt = null; // a deliberate seek: the next position played is a new stop point
        _lastProgressAt = now;
    }

    public void OnPaused(bool paused, DateTimeOffset now)
    {
        _paused = paused;
        _lastProgressAt = now;
    }

    public void OnPausedForCache(bool pausedForCache, DateTimeOffset now)
    {
        if (_pausedForCache && !pausedForCache)
        {
            _lastProgressAt = now;
        }

        _pausedForCache = pausedForCache;
    }

    /// <summary>The file opened, so any network error recorded so far is stale (e.g. a late log line from an earlier attempt).</summary>
    public void OnFileLoaded() => _networkError = null;

    /// <summary>True when a network error (log line) was seen for the current attempt.</summary>
    public bool HasNetworkError => _networkError is not null;

    public void OnNetworkError(NetworkError error)
    {
        if (_networkError?.HttpStatus is not null && error.HttpStatus is null)
        {
            return;
        }

        _networkError = error;
    }

    public WatchdogAction? OnEndFile(MpvEndFile end, DateTimeOffset now)
    {
        if (State is not (WatchdogState.Loading or WatchdogState.Playing))
        {
            return null;
        }

        if (end.Reason is MpvEndFileReason.Stop or MpvEndFileReason.Quit or MpvEndFileReason.Redirect)
        {
            return null;
        }

        if (end.Reason == MpvEndFileReason.Eof && _kind == StreamKind.Vod && IsNearEnd())
        {
            State = WatchdogState.Ended;
            return new WatchdogAction.NaturalEnd();
        }

        if (end.Reason == MpvEndFileReason.Eof && _kind == StreamKind.Live
            && _finiteDuration is { } clip && clip < options.OffAirMaxDuration.TotalSeconds
            && _clipPosition is { } played && played >= clip - options.OffAirEndTolerance.TotalSeconds)
        {
            // A "live" source that is really a short finished clip (offline-feed placeholder) that played right to its
            // end: looping it forever helps nobody. Say so, and try once more later in case the feed comes back.
            State = WatchdogState.OffAir;
            _offAirRetryPending = !_offAirRetried;
            _retryAt = now + options.OffAirRetryDelay;
            return new WatchdogAction.OffAir(_offAirRetryPending);
        }

        return ScheduleRetry(now, PlaybackErrorClassifier.Classify(_networkError, end));
    }

    public WatchdogAction? Tick(DateTimeOffset now)
    {
        switch (State)
        {
            case WatchdogState.Loading when now - _loadStartedAt >= options.LoadTimeout:
                return ScheduleRetry(now, PlaybackErrorClassifier.Classify(_networkError ?? new NetworkError(null, true), null));

            case WatchdogState.Playing:
                if (!_healthyResetDone && now - _healthySince >= options.HealthyResetAfter)
                {
                    // One-shot per healthy stretch: errors logged later in this attempt must survive until it fails.
                    Attempt = 0;
                    _networkError = null;
                    _healthyResetDone = true;
                }

                if (_paused)
                {
                    return null;
                }

                var limit = _pausedForCache ? options.CacheStallTimeout : options.StallTimeout;
                return now - _lastProgressAt >= limit
                    ? ScheduleRetry(now, PlaybackErrorClassifier.Classify(_networkError ?? new NetworkError(null, true), null))
                    : null;

            case WatchdogState.OffAir when _offAirRetryPending && now >= _retryAt:
                _offAirRetryPending = false;
                _offAirRetried = true;
                BeginLoading(now);
                return new WatchdogAction.OffAirReload();

            case WatchdogState.WaitingToRetry when now >= _retryAt:
                BeginLoading(now);
                return new WatchdogAction.Reload(_kind == StreamKind.Vod ? ResumeAt() : null, Attempt, MaxAttempts);

            default:
                return null;
        }
    }

    private WatchdogAction ScheduleRetry(DateTimeOffset now, PlaybackErrorKind kind)
    {
        if (_playedPosition)
        {
            _stoppedAt = LastPosition; // the picture stopped here; retries resume 5 s before it until a newer one is played
            _playedPosition = false;
        }

        if (Attempt >= MaxAttempts)
        {
            State = WatchdogState.Failed;
            return new WatchdogAction.Failed(kind);
        }

        _retryAt = now + options.Backoff[Attempt];
        Attempt++;
        State = WatchdogState.WaitingToRetry;
        return new WatchdogAction.Reconnecting(Attempt, MaxAttempts);
    }

    private void BeginLoading(DateTimeOffset now)
    {
        State = WatchdogState.Loading;
        _loadStartedAt = now;
        _lastProgressAt = now;
        _networkError = null;
        _pausedForCache = false;
        _finiteDuration = null;
        _clipPosition = null;
    }

    /// <summary>D2: about 5 s before where the picture stopped (once per stop point); the requested start if it never played.</summary>
    private double? ResumeAt() => _stoppedAt is { } stopped
        ? Math.Max(0, stopped - options.VodRetryRewind.TotalSeconds)
        : LastPosition;

    private bool IsNearEnd() =>
        _duration is null ||
        (LastPosition is { } position && position >= _duration.Value - options.VodEndTolerance.TotalSeconds);
}
