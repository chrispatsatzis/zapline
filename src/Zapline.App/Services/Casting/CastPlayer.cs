using System.Diagnostics;
using Avalonia.Threading;
using Zapline.Player;

namespace Zapline.App.Services.Casting;

/// <summary>Routes the existing player commands to the TV during a Cast session.</summary>
internal sealed class CastPlayer : IPlayer
{
    private readonly IPlayer _local;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SemaphoreSlim _commands = new(1);
    private CancellationTokenSource? _session;
    private CastConnection? _connection;
    private CastRelay? _relay;
    private CastStatus? _remote;
    private PlayRequest? _localRequest;
    private PlaybackPosition? _position;
    private PlayerStatus _status = new(PlayerState.Idle);
    private bool _localStopped;
    private bool _busy;
    private double? _duration;
    private int _revision;
    private int _emptyStatusCount;
    private int _volumeRevision;
    private int _muteRevision;
    private int _volume = 100;
    private bool _muted;
    public event Action<int, bool>? AudioChanged;
    private long? _startupTimestamp;

    public CastPlayer(IPlayer local)
    {
        _local = local;
        _poll.Tick += (_, _) => { if (!_busy) _ = PollAsync(); };
        _local.StatusChanged += OnLocalStatus;
        _local.PositionChanged += OnLocalPosition;
        _local.TracksChanged += OnLocalTracks;
    }

    public CastDevice? Device { get; private set; }
    public PlayRequest? Current { get; private set; }
    public PlayerStatus Status => _session is null ? _local.Status : _status;
    public event Action<PlayerStatus>? StatusChanged;
    public event Action<PlaybackPosition>? PositionChanged;
    public event Action<PlayRequest?, IReadOnlyList<MediaTrack>>? TracksChanged;
    public event Action<string?>? OutputChanged;

    public async Task ConnectAsync(CastDevice device)
    {
        if (_session is not null || Current is not { } item || !CastRelay.Supports(item))
            return;

        var session = new CancellationTokenSource();
        _session = session;
        Device = device;
        OutputChanged?.Invoke($"Connecting to {device.Name}…");
        var revision = ++_revision;
        await PerformAsync(session, revision, async cancellation =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(22));
            var connection = await CastConnection.OpenAsync(device, timeout.Token);
            if (cancellation.IsCancellationRequested)
            {
                connection.Dispose();
                cancellation.ThrowIfCancellationRequested();
            }
            _connection = connection;
            var volumeRevision = _volumeRevision;
            var muteRevision = _muteRevision;
            var audio = await connection.PrepareAudioAsync(_volume, _muted, timeout.Token);
            cancellation.ThrowIfCancellationRequested();
            AudioChanged?.Invoke(volumeRevision == _volumeRevision ? audio.Volume : _volume,
                muteRevision == _muteRevision ? audio.Muted : _muted);
            if (revision == _revision)
                await SendItemAsync(item, Volatile.Read(ref _position)?.Seconds ?? item.StartSeconds ?? 0, cancellation);
        });
    }

    public void Load(PlayRequest request)
    {
        Current = request;
        Volatile.Write(ref _position, null);
        _duration = null;
        if (_session is not { } session)
        {
            LoadLocal(request, request.StartSeconds);
            return;
        }

        if (!CastRelay.Supports(request))
        {
            _ = EndAsync(resumeLocal: true, "This format is playing on the PC.");
            return;
        }

        var revision = ++_revision;
        SetState(PlayerState.Loading);
        _ = PerformAsync(session, revision, cancellation => SendItemAsync(request, request.StartSeconds ?? 0, cancellation));
    }

    private async Task SendItemAsync(PlayRequest request, double start, CancellationToken cancellation)
    {
        var connection = _connection ?? throw new IOException("The receiver is unavailable.");
        var previous = _relay;
        _relay = null;
        if (previous is not null)
            await previous.DisposeAsync();
        cancellation.ThrowIfCancellationRequested();
        var receiver = Device!.Address;
        var replacement = await Task.Run(() => CastRelay.OpenAsync(connection.LocalAddress, receiver, request, cancellation), cancellation);
        if (cancellation.IsCancellationRequested)
        {
            await replacement.DisposeAsync();
            cancellation.ThrowIfCancellationRequested();
        }

        _relay = replacement;
        if (!_localStopped)
        {
            _localStopped = true;
            _local.Stop();
            for (var attempt = 0; attempt < 20 && _local.Status.State != PlayerState.Idle; attempt++)
                await Task.Delay(50, cancellation);
        }

        SetState(PlayerState.Loading);
        TracksChanged?.Invoke(request, []);
        _remote = null;
        _emptyStatusCount = 0;
        _startupTimestamp = Stopwatch.GetTimestamp();
        var status = await connection.LoadAsync(replacement.Url, replacement.ContentType, request.Title,
            request.Kind == StreamKind.Live, start, cancellation);
        cancellation.ThrowIfCancellationRequested();
        ApplyRemote(status, request);
        OutputChanged?.Invoke($"Casting to {Device!.Name}");
        _poll.Start();
    }

    private Task PollAsync() => CommandAsync("GET_STATUS");

    private Task CommandAsync(string command, double? seconds = null)
    {
        if (_session is not { } session || Current is not { } request)
            return Task.CompletedTask;
        return PerformAsync(session, _revision, async cancellation =>
        {
            if (_connection is null || _relay is null || (command != "GET_STATUS" && _remote is null))
                return;
            var status = await _connection.ControlAsync(command, command == "GET_STATUS" ? null : _remote?.SessionId, seconds, cancellation);
            ApplyRemote(status, request);
        });
    }

    private void ApplyRemote(CastStatus? status, PlayRequest request)
    {
        if (!ReferenceEquals(request, Current))
            return;
        if (_startupTimestamp is { } start && Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(35))
            throw new IOException("The receiver did not begin playback.");
        if (status is null)
        {
            if (_status.State != PlayerState.Ended && ++_emptyStatusCount >= 4)
                throw new IOException("The receiver no longer has a media session.");
            return;
        }
        _emptyStatusCount = 0;
        if (status.ContentId is { } content && content != _relay!.Url.AbsoluteUri)
            throw new IOException("Another sender replaced the media.");
        if (status.IdleReason is "ERROR" or "CANCELLED" or "INTERRUPTED")
            throw new IOException("The TV ended playback.");
        _remote = status;
        if (status.State is "PLAYING" or "PAUSED")
            _startupTimestamp = null;
        _duration = status.Duration ?? _duration;
        if (request.Kind == StreamKind.Vod && status.State != "IDLE")
        {
            var position = new PlaybackPosition(status.Position, _duration, request);
            Volatile.Write(ref _position, position);
            PositionChanged?.Invoke(position);
        }
        SetState(status.State switch
        {
            "PLAYING" => PlayerState.Playing,
            "PAUSED" => PlayerState.Paused,
            "BUFFERING" => PlayerState.Buffering,
            "IDLE" when status.IdleReason == "FINISHED" && request.Kind == StreamKind.Vod => PlayerState.Ended,
            _ => PlayerState.Loading,
        });
    }

    private async Task PerformAsync(CancellationTokenSource session, int revision, Func<CancellationToken, Task> work)
    {
        var cancellation = session.Token;
        try
        {
            await _commands.WaitAsync(cancellation);
            try
            {
                if (revision != _revision || _session != session)
                    return;
                _busy = true;
                await work(cancellation);
            }
            finally
            {
                _busy = false;
                _commands.Release();
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && _session == session)
        {
            await EndAsync(resumeLocal: true, "The TV could not play this stream. On Windows, allow Zapline on private networks if prompted.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && _session != session)
        {
            // The output was changed while a command was in flight.
        }
    }

    public async Task EndAsync(bool resumeLocal, string? message = null)
    {
        if (_session is not { } session)
            return;
        _session = null;
        _revision++;
        _poll.Stop();
        session.Cancel();
        Device = null;
        AudioChanged?.Invoke(_volume, _muted);
        var stopped = _localStopped;
        _localStopped = false;
        var connection = _connection;
        _connection = null;
        var relay = _relay;
        _relay = null;
        relay?.Revoke();
        var remote = _remote;
        _remote = null;
        var position = Volatile.Read(ref _position);
        var current = Current;
        if (message is not null)
            OutputChanged?.Invoke(message);
        else
            OutputChanged?.Invoke(null);

        try
        {
            await _commands.WaitAsync();
            try
            {
                if (connection is not null && remote is not null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    try
                    {
                        await connection.ControlAsync("STOP", remote.SessionId, null, timeout.Token);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException) { }
                }
            }
            finally
            {
                connection?.Dispose();
                _commands.Release();
            }
        }
        finally
        {
            if (relay is not null)
                await relay.DisposeAsync();
            session.Dispose();
            if (resumeLocal && (stopped || !ReferenceEquals(_localRequest, current))
                && current is not null && ReferenceEquals(Current, current) && _session is null)
                LoadLocal(current, position?.Seconds ?? current.StartSeconds);
        }
    }

    private void LoadLocal(PlayRequest request, double? position)
    {
        _localRequest = request.Kind == StreamKind.Vod && position != request.StartSeconds
            ? request with { StartSeconds = position } : request;
        _local.Load(_localRequest);
    }

    private void OnLocalStatus(PlayerStatus status)
    {
        if (_session is null)
            StatusChanged?.Invoke(status);
    }

    private void OnLocalPosition(PlaybackPosition position)
    {
        if (_localStopped || !ReferenceEquals(position.Request, _localRequest))
            return;
        position = position with { Request = Current };
        Volatile.Write(ref _position, position);
        if (_session is null)
            PositionChanged?.Invoke(position);
    }

    private void OnLocalTracks(PlayRequest? request, IReadOnlyList<MediaTrack> tracks)
    {
        if (_session is null && ReferenceEquals(request, _localRequest))
            TracksChanged?.Invoke(Current, tracks);
    }

    private void SetState(PlayerState state)
    {
        _status = _local.Status with { State = state };
        StatusChanged?.Invoke(_status);
    }

    public void Stop()
    {
        Current = null;
        _localRequest = null;
        Volatile.Write(ref _position, null);
        _ = EndAsync(resumeLocal: false);
        _local.Stop();
    }

    public void TogglePause()
    {
        if (_session is null) _local.TogglePause();
        else _ = CommandAsync(_remote?.State == "PAUSED" ? "PLAY" : "PAUSE");
    }

    public void Seek(double seconds, SeekMode mode)
    {
        if (_session is null)
            _local.Seek(seconds, mode);
        else if (Current?.Kind == StreamKind.Vod)
            _ = CommandAsync("SEEK", Math.Max(0, mode == SeekMode.Relative ? (_remote?.Position ?? 0) + seconds : seconds));
    }

    public void Replay()
    {
        if (_session is null)
            _local.Replay();
        else if (Current is { Kind: StreamKind.Vod } request)
            _ = PerformAsync(_session, ++_revision, cancellation => SendItemAsync(request, 0, cancellation));
    }

    public void Retry() { if (_session is null) _local.Retry(); }
    public void SetVolume(int volume)
    {
        _volume = volume;
        _local.SetVolume(volume);
        if (_session is { } session)
        {
            var revision = ++_volumeRevision;
            _ = PerformAsync(session, _revision, async cancellation =>
            {
                if (revision == _volumeRevision && _connection is { } connection)
                    await connection.SetVolumeAsync(new { level = Math.Clamp(volume, 0, 100) / 100.0 }, cancellation);
            });
        }
    }

    public void SetMute(bool muted)
    {
        _muteRevision++;
        _muted = muted;
        _local.SetMute(muted);
        if (_session is { } session)
        {
            _ = PerformAsync(session, _revision, async cancellation =>
            {
                if (_connection is { } connection)
                    await connection.SetVolumeAsync(new { muted }, cancellation);
            });
        }
    }
    public void SetAspect(AspectMode mode) => _local.SetAspect(mode);
    public void SetFilmMode(bool on) => _local.SetFilmMode(on);
    public void SetDeinterlace(bool auto) => _local.SetDeinterlace(auto);
    public void SetEvenFilmTiming(bool auto) => _local.SetEvenFilmTiming(auto);
    public void SetDisplayRefreshRate(double? hz) => _local.SetDisplayRefreshRate(hz);
    public Task<string?> GetPropertyStringAsync(string name) => _local.GetPropertyStringAsync(name);
    public Task<PlaybackStats> GetStatsAsync() => _local.GetStatsAsync();
    public void SetAudioTrack(long id) => _local.SetAudioTrack(id);
    public void SetSubtitleTrack(long? id) => _local.SetSubtitleTrack(id);

    public void Dispose()
    {
        Stop();
        _local.Dispose();
    }
}
