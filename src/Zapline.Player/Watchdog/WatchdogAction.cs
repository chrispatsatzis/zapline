using Zapline.Player.Errors;

namespace Zapline.Player.Watchdog;

public enum WatchdogState
{
    Idle,
    Loading,
    Playing,
    WaitingToRetry,
    Failed,
    Ended,

    /// <summary>A "live" source that turned out to be a short finite clip (a provider placeholder).</summary>
    OffAir,
}

public abstract record WatchdogAction
{
    /// <summary>A failure was detected; a reload is scheduled after the backoff delay.</summary>
    public sealed record Reconnecting(int Attempt, int MaxAttempts) : WatchdogAction;

    /// <summary>The backoff elapsed: reissue the load (VOD resumes from <paramref name="StartSeconds"/>).</summary>
    public sealed record Reload(double? StartSeconds, int Attempt, int MaxAttempts) : WatchdogAction;

    /// <summary>All retries are exhausted.</summary>
    public sealed record Failed(PlaybackErrorKind Kind) : WatchdogAction;

    /// <summary>
    /// A live stream ended after a short finite duration: the provider is sending a placeholder. Playback stops
    /// (no reconnect loop); <paramref name="WillRetry"/> says an automatic retry is still scheduled.
    /// </summary>
    public sealed record OffAir(bool WillRetry) : WatchdogAction;

    /// <summary>The one automatic off-air retry is due: reissue the load.</summary>
    public sealed record OffAirReload : WatchdogAction;

    /// <summary>A VOD title reached its end normally.</summary>
    public sealed record NaturalEnd : WatchdogAction;
}
