using Zapline.Player;

namespace Zapline.App.Tests;

/// <summary>Records commands; tests raise status changes as the player-worker would.</summary>
internal sealed class FakePlayer : IPlayer
{
    public List<PlayRequest> Loads { get; } = [];

    public int Stops { get; private set; }

    public int Retries { get; private set; }

    public int Pauses { get; private set; }

    public PlayerStatus Status { get; private set; } = new(PlayerState.Idle);

    public PlayRequest? Current { get; private set; }

    public event Action<PlayerStatus>? StatusChanged;

    public void Load(PlayRequest request)
    {
        Loads.Add(request);
        Commands.Add("load:" + request.Url);
        Current = request;
    }

    /// <summary>Invoked inside Stop(), so a test can observe the state of the world at that moment.</summary>
    public Action? OnStop { get; set; }

    public void Stop()
    {
        Stops++;
        OnStop?.Invoke();
    }

    public void TogglePause() => Pauses++;

    /// <summary>Every SetVolume call, in order (the real player enqueues them on its worker).</summary>
    public List<int> Volumes { get; } = [];

    public List<bool> Mutes { get; } = [];

    public void SetVolume(int volume) => Volumes.Add(volume);

    public void SetMute(bool muted) => Mutes.Add(muted);

    /// <summary>Every SetAspect call, in order.</summary>
    public List<AspectMode> Aspects { get; } = [];

    public void SetAspect(AspectMode mode) => Aspects.Add(mode);

    /// <summary>Every SetFilmMode call, in order.</summary>
    public List<bool> FilmModes { get; } = [];

    /// <summary>Every command that matters for ordering (film-mode sets and loads), in call order: "film:on", "film:off", "load:URL".</summary>
    public List<string> Commands { get; } = [];

    public void SetFilmMode(bool on)
    {
        FilmModes.Add(on);
        Commands.Add(on ? "film:on" : "film:off");
    }

    /// <summary>Every SetDeinterlace call, in order.</summary>
    public List<bool> Deinterlaces { get; } = [];

    public void SetDeinterlace(bool auto) => Deinterlaces.Add(auto);

    /// <summary>Every SetEvenFilmTiming call, in order.</summary>
    public List<bool> EvenFilmTimings { get; } = [];

    public void SetEvenFilmTiming(bool auto) => EvenFilmTimings.Add(auto);

    /// <summary>Every SetDisplayRefreshRate call, in order.</summary>
    public List<double?> RefreshRates { get; } = [];

    public void SetDisplayRefreshRate(double? hz) => RefreshRates.Add(hz);

    public void Retry() => Retries++;

    public Task<string?> GetPropertyStringAsync(string name) => Task.FromResult<string?>(null);

    public PlaybackStats Stats { get; set; } = PlaybackStats.Empty(new PlayerStatus(PlayerState.Idle));

    public int StatsCalls { get; private set; }

    public Task<PlaybackStats> GetStatsAsync()
    {
        StatsCalls++;
        return Task.FromResult(Stats with { Status = Status });
    }

    /// <summary>Raises StatusChanged from a background thread, like PlayerService's worker.</summary>
    public Task RaiseAsync(PlayerStatus status) => Task.Run(() =>
    {
        Status = status;
        StatusChanged?.Invoke(status);
    });

    public List<(double Seconds, SeekMode Mode)> Seeks { get; } = [];

    public int Replays { get; private set; }

    public List<long> AudioTracks { get; } = [];

    public List<long?> SubtitleTracks { get; } = [];

    public event Action<PlaybackPosition>? PositionChanged;

    public event Action<PlayRequest?, IReadOnlyList<MediaTrack>>? TracksChanged;

    public void Seek(double seconds, SeekMode mode) => Seeks.Add((seconds, mode));

    public void Replay() => Replays++;

    public void SetAudioTrack(long id) => AudioTracks.Add(id);

    public void SetSubtitleTrack(long? id) => SubtitleTracks.Add(id);

    /// <summary>Raises PositionChanged from a background thread, like the worker's tick.</summary>
    public Task RaisePositionAsync(double seconds, double? duration) => RaisePositionAsync(seconds, duration, Current);

    /// <summary>A tick for an explicit load (a stale one for the previous file, in the race tests).</summary>
    public Task RaisePositionAsync(double seconds, double? duration, PlayRequest? request) =>
        Task.Run(() => PositionChanged?.Invoke(new PlaybackPosition(seconds, duration, request)));

    public Task RaiseTracksAsync(params MediaTrack[] tracks) => RaiseTracksAsync(Current, tracks);

    public Task RaiseTracksAsync(PlayRequest? request, params MediaTrack[] tracks) => Task.Run(() => TracksChanged?.Invoke(request, tracks));

    public void Dispose()
    {
    }
}
