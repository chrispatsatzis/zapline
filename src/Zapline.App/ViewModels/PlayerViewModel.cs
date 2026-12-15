using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Profiles;
using Zapline.Player;
using Zapline.Player.Errors;
using Zapline.Player.Mpv;

namespace Zapline.App.ViewModels;

/// <summary>What the overlays show about the current channel (set instantly while zapping, before the load).</summary>
public sealed record NowPlaying(string Key, int Number, string Name, string? Logo, string? CategoryName)
{
    /// <summary>Logo is the credential-filled URL: ToString never prints it.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture,
            $"Key = {Key}, Number = {Number}, Name = {Name}, Logo = {Zapline.Core.Sources.Redact.Url(Logo)}, CategoryName = {CategoryName}");
        return true;
    }
}

/// <summary>
/// The M1 main-window view model (renamed), minus the dev URL box. Owns the playback surface state for the preview and fullscreen.
/// Threading (M1, unchanged): StatusChanged fires on the player-worker and is marshalled with Post (never Invoke);
/// this class never calls mpv (the UI thread is the render thread).
/// </summary>
public sealed partial class PlayerViewModel : ObservableObject
{
    /// <summary>D10: the render context couldn't be created (ANGLE / Direct3D 11). Audio keeps playing.</summary>
    public const string VideoUnavailableMessage = "Video couldn't start";

    public const string VideoUnavailableDetail =
        "Zapline couldn't start Direct3D 11 for the picture. An old graphics driver, Remote Desktop or a virtual machine can cause this. "
        + "Sound keeps playing.";

    /// <summary>One volume step (keys, wheel).</summary>
    public const int VolumeStep = 5;

    private static readonly TimeSpan IndicatorTime = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromMilliseconds(500);

    private readonly IPlayer _player;
    private readonly IAudioSettings? _audio;
    private readonly TimeProvider _time;
    private PlayerStatus _status = new(PlayerState.Idle);
    private bool _videoFailed;
    private string? _message;
    private readonly object _saveLock = new();
    private bool _restoring;
    private bool _savePending;
    private CancellationTokenSource? _indicatorCts;
    private CancellationTokenSource? _saveCts;

    /// <param name="mpv">Only handed to the video view to create its render context; null in tests.</param>
    /// <param name="audio">Where the volume and mute state are remembered (settings.json); null in tests that don't care.</param>
    public PlayerViewModel(IPlayer player, MpvClient? mpv, IAudioSettings? audio = null, TimeProvider? time = null)
    {
        _player = player;
        if (Cast is { } cast)
        {
            cast.OutputChanged += OnCastOutputChanged;
            cast.AudioChanged += (volume, muted) =>
            {
                _restoring = true;
                Volume = volume;
                IsMuted = muted;
                _restoring = false;
            };
        }
        _audio = audio;
        _time = time ?? TimeProvider.System;
        Mpv = mpv;
        if (audio is not null)
        {
            // Restore before the first Play: the commands are queued ahead of any load on the player's worker.
            _restoring = true;
            Volume = Math.Clamp(audio.Volume, 0, 100);
            IsMuted = audio.Muted;
            _restoring = false;
        }

        player.SetVolume(Volume);
        player.SetMute(IsMuted);
        Stats = new StatsViewModel(player, () => Now is { } n ? (IsVodActive ? n.Name : $"{n.Number} {n.Name} ({n.Key})") : null,
            aspect: () => Aspect, film: () => FilmMode, isVod: () => IsVodActive);
        var ui = Dispatcher.UIThread; // captured on the UI thread: player events come from the worker
        player.StatusChanged += status => ui.Post(() => Apply(status));
        player.PositionChanged += p => ui.Post(() => ApplyPosition(p));
        player.TracksChanged += (r, t) => ui.Post(() => ApplyTracks(r, t));
    }

    public MpvClient? Mpv { get; }

    public StatsViewModel Stats { get; }

    public IPlayer Player => _player;

    public PlayerStatus Status => _status;

    /// <summary>Raised on the UI thread after each status is applied.</summary>
    public event Action<PlayerStatus>? StatusApplied;

    [ObservableProperty]
    public partial bool IsFullscreen { get; set; }

    /// <summary>0 to 100. Setting it (slider, keys, wheel) clamps, tells the player, unmutes, flashes the indicator and saves.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSilent), nameof(VolumeGlyph))]
    public partial int Volume { get; set; } = 100;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSilent), nameof(VolumeGlyph))]
    public partial bool IsMuted { get; set; }

    /// <summary>Muted, or turned all the way down.</summary>
    public bool IsSilent => IsMuted || Volume == 0;

    /// <summary>Segoe Fluent speaker glyph for the current level.</summary>
    public string VolumeGlyph => IsSilent ? "\uE74F" : Volume switch { <= 33 => "\uE993", <= 66 => "\uE994", _ => "\uE995" };

    /// <summary>The transient on-screen indicator ("65%" or "Muted"), visible for about 1.2 s after a change.</summary>
    [ObservableProperty]
    public partial bool IsVolumeIndicatorVisible { get; set; }

    [ObservableProperty]
    public partial string VolumeIndicatorText { get; set; } = "";

    /// <summary>Glyph for the transient indicator: the speaker for audio changes, the frame icon for aspect changes.</summary>
    [ObservableProperty]
    public partial string IndicatorGlyph { get; set; } = "\uE995";

    /// <summary>The aspect-ratio override in force for the current channel.</summary>
    [ObservableProperty]
    public partial AspectMode Aspect { get; set; }

    /// <summary>Raised on the UI thread when the user (menu or key) picks an aspect while a channel is playing: (channel key, mode).</summary>
    public event Action<string, AspectMode>? AspectChosen;

    /// <summary>The user picks an aspect: applies it now, flashes the indicator and lets the Live view model remember it.</summary>
    [RelayCommand]
    public void SetAspect(AspectMode mode)
    {
        Aspect = mode;
        _player.SetAspect(mode);
        ShowIndicator("Aspect: " + AspectModes.Label(mode), AspectGlyph);
        if (Now is { } now)
        {
            AspectChosen?.Invoke(now.Key, mode);
        }
    }

    /// <summary>Moves to the next aspect mode (the A key).</summary>
    [RelayCommand]
    public void CycleAspect() => SetAspect(AspectModes.Next(Aspect));

    /// <summary>
    /// Sets the aspect for the channel about to play without a user gesture (reset to Auto, or a remembered pref). Queued
    /// on the player's worker, so it lands before a load issued right after it. No indicator, nothing saved.
    /// </summary>
    public void ApplyAspect(AspectMode mode)
    {
        Aspect = mode;
        _player.SetAspect(mode);
    }

    /// <summary>
    /// The refresh rate of the monitor the window is on (null when unknown). Handed to mpv as <c>display-fps-override</c>:
    /// the render API has no display of its own to ask.
    /// </summary>
    public double? DisplayRefreshHz { get; private set; }

    public void SetDisplayRefresh(double? hz)
    {
        DisplayRefreshHz = hz;
        _player.SetDisplayRefreshRate(hz);
    }

    private const string AspectGlyph = "\uE799";
    private const string FilmGlyph = "\uE714";

    /// <summary>Film mode (repeated-frame removal, 24p in 30p) is on for the current channel.</summary>
    [ObservableProperty]
    public partial bool FilmMode { get; set; }

    /// <summary>Raised on the UI thread when the user (menu or key) toggles film mode while a channel is playing: (channel key, on).</summary>
    public event Action<string, bool>? FilmModeChosen;

    /// <summary>The user switches film mode: applies it now (the player re-initialises its decoder in place), flashes the indicator and lets the Live view model remember it.</summary>
    [RelayCommand]
    public void SetFilmMode(bool on)
    {
        FilmMode = on;
        _player.SetFilmMode(on);
        ShowIndicator(on ? "Film mode: on (24 fps)" : "Film mode: off", FilmGlyph);
        if (Now is { } now)
        {
            FilmModeChosen?.Invoke(now.Key, on);
        }
    }

    [RelayCommand]
    public void ToggleFilmMode() => SetFilmMode(!FilmMode);

    /// <summary>Sets film mode for the channel about to play without a user gesture (reset to off, or a remembered pref). Queued ahead of the load; no indicator, nothing saved.</summary>
    public void ApplyFilmMode(bool on)
    {
        FilmMode = on;
        _player.SetFilmMode(on);
    }

    partial void OnVolumeChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, 100);
        if (clamped != value)
        {
            Volume = clamped;
            return;
        }

        if (_restoring)
        {
            return;
        }

        if (IsMuted && value > 0)
        {
            IsMuted = false; // turning it up un-mutes, like every player
        }

        _player.SetVolume(value);
        AudioChanged();
    }

    partial void OnIsMutedChanged(bool value)
    {
        if (_restoring)
        {
            return;
        }

        _player.SetMute(value);
        AudioChanged();
    }

    [RelayCommand]
    public void VolumeUp()
    {
        IsMuted = false;
        Volume = Math.Min(100, Volume + VolumeStep);
        AudioChanged(); // also when already at 100: show the level
    }

    [RelayCommand]
    public void VolumeDown()
    {
        Volume = Math.Max(0, Volume - VolumeStep);
        AudioChanged();
    }

    [RelayCommand]
    public void ToggleMute()
    {
        if (!IsMuted)
        {
            IsMuted = true;
            return;
        }

        if (Volume == 0)
        {
            Volume = 25; // un-muting at zero would stay silent (and, being a volume change, unmutes)
        }

        IsMuted = false;
    }

    /// <summary>Writes a change that is still waiting out its debounce (the app is closing).</summary>
    public void FlushAudioSettings()
    {
        _saveCts?.Cancel();
        SaveNow();
    }

    private void ShowIndicator(string text, string glyph)
    {
        VolumeIndicatorText = text;
        IndicatorGlyph = glyph;
        IsVolumeIndicatorVisible = true;
        _indicatorCts?.Cancel();
        var indicator = _indicatorCts = new CancellationTokenSource();
        Forget(HideIndicatorAsync(indicator.Token));
    }

    private void AudioChanged()
    {
        ShowIndicator(IsMuted ? "Muted" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Volume}%"), VolumeGlyph);
        if (_audio is not null)
        {
            _savePending = true;
            _saveCts?.Cancel();
            var save = _saveCts = new CancellationTokenSource();
            Forget(SaveLaterAsync(save.Token));
        }
    }

    private async Task HideIndicatorAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(IndicatorTime, _time, ct);
            IsVolumeIndicatorVisible = false;
        }
        catch (OperationCanceledException)
        {
            // a newer change owns the indicator
        }
    }

    private async Task SaveLaterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(SaveDebounce, _time, ct);
            await Task.Run(SaveNow, CancellationToken.None); // a file write: never on the UI thread
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer change (or flushed)
        }
    }

    private void SaveNow()
    {
        int volume;
        bool muted;
        lock (_saveLock)
        {
            if (!_savePending || _audio is null)
            {
                return;
            }

            _savePending = false;
            (volume, muted) = (Volume, IsMuted);
        }

        try
        {
            _audio.SaveAudio(volume, muted);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Saving the volume", ex); // settings.json unwritable or read-only: not worth interrupting playback
        }
    }

    private static async void Forget(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Player view model background task", ex);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusText))]
    public partial string StatusText { get; set; } = "";

    /// <summary>True when there is a status worth showing next to the LIVE badge (buffering, reconnecting, paused, error...).</summary>
    public bool HasStatusText => StatusText.Length > 0;

    [ObservableProperty]
    public partial string? OverlayText { get; set; }

    /// <summary>A second, smaller line on the overlay card (only the video-failure card has one).</summary>
    [ObservableProperty]
    public partial string? OverlayDetail { get; set; }

    [ObservableProperty]
    public partial bool ShowOpenLogs { get; set; }

    /// <summary>Opens the logs folder (App: <c>Launcher.OpenFolder(paths.Logs)</c>); null in tests that don't care.</summary>
    public Action? OpenLogsFolder { get; set; }

    [RelayCommand]
    private void OpenLogs() => OpenLogsFolder?.Invoke();

    [ObservableProperty]
    public partial bool ShowRetry { get; set; }

    /// <summary>Covers the video with black whenever there is no current picture (M1 picture curtain).</summary>
    [ObservableProperty]
    public partial bool IsPictureHidden { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPlayIcon))]
    public partial bool IsPaused { get; set; }

    /// <summary>The play/pause button shows its play icon: paused, or at the end of a movie or episode (where the button restarts it).</summary>
    public bool ShowsPlayIcon => IsPaused || IsEnded;

    /// <summary>True from the first Play until Stop: drives the "nothing playing" placeholder in the preview pane.</summary>
    [ObservableProperty]
    public partial bool HasStream { get; set; }

    [ObservableProperty]
    public partial NowPlaying? Now { get; set; }

    public void Play(PlayRequest request, NowPlaying now)
    {
        _message = null;
        if (CanShowCast && IsOnPc)
            CastMessage = null;
        Now = now;
        HasStream = true;
        IsVodActive = request.Kind == StreamKind.Vod;
        _vodRequest = IsVodActive ? request : null;
        ResetVod();
        IsPictureHidden = true;
        _player.Load(request);
    }

    /// <summary>Zapping: the overlay shows the target channel instantly; the load follows after the debounce.</summary>
    public void ShowPending(NowPlaying now) => Now = now;

    /// <summary>A non-player problem to show on the video area (e.g. credentials can't be read).</summary>
    public void ShowMessage(string message)
    {
        _message = message;
        Apply(_status);
    }

    [RelayCommand]
    public void Stop()
    {
        IsPictureHidden = true;
        HasStream = false;
        Now = null;
        IsVodActive = false;
        _vodRequest = null;
        ResetVod();
        _player.Stop();
    }

    [RelayCommand]
    private void Retry() => _player.Retry();

    [RelayCommand]
    private void TogglePause() => _player.TogglePause();

    [RelayCommand]
    private void ToggleFullscreen() => IsFullscreen = !IsFullscreen;

    [RelayCommand]
    private void ExitFullscreen() => IsFullscreen = false;

    /// <summary>
    /// The video view created a render context, so video output works (again). If it replaced a lost one
    /// (<paramref name="recreated"/>), mpv disabled video for the current file when the old one was freed, so reload
    /// it, but only if something is (or is about to be) playing: never auto-restart after an error or a VOD end.
    /// </summary>
    public void OnVideoRenderContextReady(bool recreated)
    {
        if (_videoFailed)
        {
            _videoFailed = false;
            Apply(_status);
        }

        if (recreated && _status.State is PlayerState.Playing or PlayerState.Paused or PlayerState.Buffering
                or PlayerState.Loading or PlayerState.Reconnecting)
        {
            _player.Retry();
        }
    }

    /// <summary>The video view couldn't create its render context. Playback (audio) continues; say so.</summary>
    public void OnVideoRenderContextFailed()
    {
        _videoFailed = true;
        Apply(_status);
    }

    private void Apply(PlayerStatus status)
    {
        _status = status;
        IsPaused = status.State == PlayerState.Paused;
        StatusText = status.State switch
        {
            // Normal playback has no status note: the LIVE badge already says what the stream is.
            PlayerState.Playing => "",
            PlayerState.Paused => "Paused",
            PlayerState.Buffering => "Buffering",
            PlayerState.Loading => "Connecting",
            PlayerState.Reconnecting => "Reconnecting",
            PlayerState.Error => "Error",
            PlayerState.Ended => "Ended",
            _ => "",
        };
        IsPictureHidden = HasCastDevice || _videoFailed || _message is not null
            || status.State is not (PlayerState.Playing or PlayerState.Paused or PlayerState.Buffering or PlayerState.Ended);
        OverlayDetail = _videoFailed ? VideoUnavailableDetail : null;
        ShowOpenLogs = _videoFailed;
        if (HasCastDevice)
        {
            ShowRetry = false;
            ShowOpenLogs = false;
            OverlayDetail = null;
            OverlayText = CastMessage;
        }
        else if (_videoFailed)
        {
            ShowRetry = false;
            OverlayText = VideoUnavailableMessage;
        }
        else if (_message is not null)
        {
            ShowRetry = false;
            OverlayText = _message;
        }
        else
        {
            ShowRetry = status.State == PlayerState.Error;
            OverlayText = status.State switch
            {
                PlayerState.Loading => "Loading…",
                PlayerState.Buffering => "Buffering…",
                PlayerState.Reconnecting => $"Reconnecting… (attempt {status.Attempt}/{status.MaxAttempts})",
                PlayerState.Error => PlaybackErrorClassifier.Message(status.Error ?? PlaybackErrorKind.Unknown),
                _ => null,
            };
        }

        IsEnded = status.State == PlayerState.Ended;
        StatusApplied?.Invoke(status);
    }
}
