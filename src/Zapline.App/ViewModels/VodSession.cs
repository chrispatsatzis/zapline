using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Player;

namespace Zapline.App.ViewModels;

/// <summary>What to play: a movie, or an episode (<paramref name="ParentKey"/> = series key). The target is ready (credentials filled).</summary>
public sealed record VodItem(string Kind, string Key, string? ParentKey, string Title, string? Subtitle, string? Poster, StreamTarget Target,
    double? StartSeconds)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"Kind = {Kind}, Key = {Key}, ParentKey = {ParentKey}, Title = {Title}, StartSeconds = {StartSeconds}");
        return true; // Target carries an account: never printed
    }
}

/// <summary>
/// One movie or episode in the player (Task 7). UI thread. Saves progress every 10 s of playing, on pause, on close and
/// on exit; marks watched at 90 % or the natural end; offers the next episode (button in the last 30 s, D7 countdown at
/// the end). The shell owns at most one session; the session never touches Live.
/// </summary>
public sealed partial class VodSession : ObservableObject, IDisposable
{
    public static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);
    public const int CountdownSeconds = 10;

    private readonly PlayerViewModel _player;
    private readonly LibraryRepository _repo;
    private readonly TimeProvider _time;
    private readonly Func<VodItem, CancellationToken, Task<VodItem?>> _resolveNext;
    private readonly Avalonia.Threading.Dispatcher _ui = Avalonia.Threading.Dispatcher.UIThread; // created on the UI thread; timer callbacks post to it
    private ITimer? _saveTimer;
    private ITimer? _countdownTimer;
    private CancellationTokenSource? _nextCts;
    private VodItem? _next;
    private bool _countdownCancelled; // the user cancelled the countdown on this end card; reset when playback resumes
    private bool _watched;
    private bool _closed;
    private bool _switching; // PlayNextAsync is saving before it switches; a second call (tick plus click) must not start another
    private bool _endedSinceLastPlay; // the film reached its end: the next Playing is a rewatch or a seek back
    private PlayerState? _lastState; // OnStatus acts on transitions only: a volume restamp re-raises the same state
    private double _lastSaved = -1;

    /// <param name="resolveNext">Finds the episode after <c>item</c> (null for movies or the last episode); never throws.</param>
    public VodSession(VodItem item, PlayerViewModel player, LibraryRepository repo, TimeProvider time,
        Func<VodItem, CancellationToken, Task<VodItem?>> resolveNext)
    {
        Item = item;
        _player = player;
        _repo = repo;
        _time = time;
        _resolveNext = resolveNext;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Key), nameof(Title), nameof(Subtitle))]
    public partial VodItem Item { get; private set; }

    public string Key => Item.Key;

    public string Title => Item.Title;

    public string? Subtitle => Item.Subtitle;

    /// <summary>"S2 · E1 · Pilot" when there is a next episode; null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNext))]
    public partial string? NextTitle { get; private set; }

    public bool HasNext => NextTitle is not null;

    /// <summary>The last 30 s of an episode that has a next one.</summary>
    [ObservableProperty]
    public partial bool ShowNextButton { get; private set; }

    /// <summary>D7: seconds left before the next episode starts by itself; null when no countdown runs.</summary>
    [ObservableProperty]
    public partial int? NextCountdown { get; private set; }

    /// <summary>The session ended (closed, or replaced by the next item): the shell drops it.</summary>
    public event Action<VodSession>? Closed;

    public void Start()
    {
        _lastState = null;
        _endedSinceLastPlay = false;
        _player.ApplyAspect(AspectMode.Auto);
        _player.ApplyFilmMode(false);
        _player.Play(new PlayRequest(Item.Target.Url, StreamKind.Vod, Item.Title, Item.Target.UserAgent, Item.Target.Referrer, Item.StartSeconds),
            new NowPlaying(Item.Key, 0, Item.Title, Item.Poster, Item.Subtitle));
        _player.IsVodView = true;
        _player.PositionApplied += OnPosition;
        _player.StatusApplied += OnStatus;
        _saveTimer = _time.CreateTimer(_ => _ui.Post(() => Forget(SaveAsync())), null, SaveEvery, SaveEvery);
        Forget(LoadNextAsync());
    }

    [RelayCommand]
    private void PlayAgain()
    {
        StopCountdown();
        _player.Player.Replay();
    }

    [RelayCommand]
    private void CancelNext()
    {
        _countdownCancelled = true;
        StopCountdown();
    }

    [RelayCommand]
    public async Task PlayNextAsync()
    {
        if (_next is not { } next || _closed || _switching)
        {
            return;
        }

        _switching = true;
        try
        {
            StopCountdown();
            await SaveAsync();
            if (_closed || !ReferenceEquals(_next, next))
            {
                return; // closed (Esc, Back, profile switch) or superseded while saving
            }

            Detach();
            Item = next;
            _watched = false;
            _countdownCancelled = false;
            _lastSaved = -1;
            NextTitle = null;
            ShowNextButton = false;
            _next = null;
            Start();
        }
        finally
        {
            _switching = false;
        }
    }

    /// <summary>Saves, stops the player and leaves the player view. Idempotent.</summary>
    public async Task CloseAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        var position = _player.Position;
        var duration = _player.Duration;
        Detach();
        _player.IsVodView = false;
        _player.IsFullscreen = false;
        _player.Stop();
        await SaveAsync(position, duration);
        Closed?.Invoke(this);
    }

    /// <summary>App exit: the last save, run off the UI thread and bounded (the caller waits at most 2 s).</summary>
    public Task FlushAsync()
    {
        var position = _player.Position;
        var duration = _player.Duration;
        return Task.Run(() => SaveAsync(position, duration));
    }

    public void Dispose()
    {
        _closed = true;
        Detach();
    }

    private void Detach()
    {
        _saveTimer?.Dispose();
        _saveTimer = null;
        StopCountdown();
        _nextCts?.Cancel();
        _player.PositionApplied -= OnPosition;
        _player.StatusApplied -= OnStatus;
    }

    private void OnPosition(PlaybackPosition p) =>
        ShowNextButton = _next is not null && p.Duration is { } d && ResumeRules.InNextEpisodeWindow(p.Seconds, d);

    private void OnStatus(PlayerStatus status)
    {
        var previous = _lastState;
        _lastState = status.State;
        if (status.State == previous)
        {
            return; // a volume or mute restamp, or a re-applied status: not a new event
        }

        if (status.State == PlayerState.Paused)
        {
            Forget(SaveAsync());
        }
        else if (status.State == PlayerState.Ended && !_closed)
        {
            _watched = true;
            _endedSinceLastPlay = true;
            Forget(MarkWatchedAsync());
            if (_next is not null && !_countdownCancelled)
            {
                StartCountdown();
            }
        }
        else if (status.State == PlayerState.Playing)
        {
            StopCountdown(); // "Play again" or a seek back from the end card
            _countdownCancelled = false;
            if (_endedSinceLastPlay)
            {
                _endedSinceLastPlay = false;
                _watched = false; // M2: a rewatch saves again (the title stays in Watched)
                _lastSaved = -1;
            }
        }
    }

    private void StartCountdown()
    {
        StopCountdown();
        NextCountdown = CountdownSeconds;
        _countdownTimer = _time.CreateTimer(_ => _ui.Post(Tick), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private void Tick()
    {
        if (NextCountdown is not { } left)
        {
            return;
        }

        if (left <= 1)
        {
            StopCountdown();
            Forget(PlayNextAsync());
        }
        else
        {
            NextCountdown = left - 1;
        }
    }

    private void StopCountdown()
    {
        _countdownTimer?.Dispose();
        _countdownTimer = null;
        NextCountdown = null;
    }

    private async Task LoadNextAsync()
    {
        _nextCts?.Cancel();
        var cts = _nextCts = new CancellationTokenSource();
        var item = Item;
        var next = await _resolveNext(item, cts.Token);
        if (cts.IsCancellationRequested || !ReferenceEquals(item, Item))
        {
            return;
        }

        _next = next;
        NextTitle = next is null ? null : next.Subtitle is { } s ? $"{s} · {next.Title}" : next.Title;
        OnPosition(new PlaybackPosition(_player.Position, _player.Duration)); // a position may have arrived before the next episode resolved

        // The episode may have ended before the next one resolved (a short clip, a slow cache read): start the countdown now.
        if (_player.IsEnded && _next is not null && NextCountdown is null && !_countdownCancelled && !_closed)
        {
            StartCountdown();
        }
    }

    private Task SaveAsync() => SaveAsync(_player.Position, _player.Duration);

    private async Task SaveAsync(double position, double? duration)
    {
        if (_watched || position == _lastSaved || duration is not > 0)
        {
            return; // nothing new; a file whose length is unknown (some live-like VOD) keeps no resume point
        }

        _lastSaved = position;
        try
        {
            var outcome = await _repo.SaveProgressAsync(Item.Kind, Item.Key, Item.ParentKey, position, duration.Value, CancellationToken.None)
                .ConfigureAwait(false);
            _watched |= outcome == ProgressOutcome.Watched;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("Saving the resume point", ex);
        }
    }

    private async Task MarkWatchedAsync()
    {
        try
        {
            await _repo.MarkWatchedAsync(Item.Kind, Item.Key, Item.ParentKey, true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("Marking watched", ex);
        }
    }

    private static async void Forget(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("VOD session", ex);
        }
    }
}
