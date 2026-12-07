namespace Zapline.Player.Watchdog;

/// <summary>Timing rules from spec §5.4. LoadTimeout = mpv network-timeout (15 s) + 5 s.</summary>
public sealed record WatchdogOptions
{
    public static WatchdogOptions Default { get; } = new();

    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan CacheStallTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan HealthyResetAfter { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan VodEndTolerance { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>D2: a VOD reconnect starts this far before the last played position.</summary>
    public TimeSpan VodRetryRewind { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A live stream that ends (EOF) after a finite duration shorter than this is a provider placeholder, not a drop.</summary>
    public TimeSpan OffAirMaxDuration { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How close to its end the position must be when a short live clip ends for it to count as "played through" (a
    /// placeholder) rather than "cut off" (a dropped connection on a stream that happens to know its length).
    /// </summary>
    public TimeSpan OffAirEndTolerance { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The single automatic retry of an off-air channel.</summary>
    public TimeSpan OffAirRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    public IReadOnlyList<TimeSpan> Backoff { get; init; } =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15),
    ];
}
