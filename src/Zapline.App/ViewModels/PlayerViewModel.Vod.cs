using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.Core.Library;
using Zapline.Player;

namespace Zapline.App.ViewModels;

/// <summary>One row of the "Audio & subtitles" flyout. Id null is "Off" (subtitles only).</summary>
public sealed record TrackOption(long? Id, TrackKind Kind, string Label, bool IsSelected);

public sealed partial class PlayerViewModel
{
    public const double SmallSeek = 10;
    public const double LargeSeek = 60;

    /// <summary>A movie or episode owns the player (Live ignores player events meanwhile).</summary>
    [ObservableProperty]
    public partial bool IsVodActive { get; private set; }

    /// <summary>D6: the full-window player view is showing (the rail and page hide; the title bar stays unless fullscreen).</summary>
    [ObservableProperty]
    public partial bool IsVodView { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText), nameof(RemainingText))]
    public partial double Position { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText), nameof(RemainingText), nameof(HasDuration))]
    public partial double? Duration { get; private set; }

    /// <summary>0…1 for the seek bar; two-way: the view writes it while scrubbing.</summary>
    [ObservableProperty]
    public partial double SeekFraction { get; set; }

    [ObservableProperty]
    public partial bool IsScrubbing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsPlayIcon))]
    public partial bool IsEnded { get; private set; }

    /// <summary>The VOD load the position and track events must belong to (null when no VOD plays).</summary>
    private PlayRequest? _vodRequest;

    public bool HasDuration => Duration is > 0;

    public string PositionText => ResumeRules.Clock(IsScrubbing && Duration is { } d ? SeekFraction * d : Position);

    public string RemainingText => Duration is { } total ? "−" + ResumeRules.Clock(Math.Max(0, total - (IsScrubbing ? SeekFraction * total : Position))) : "";

    public ObservableCollection<TrackOption> AudioTracks { get; } = [];

    public ObservableCollection<TrackOption> SubtitleTracks { get; } = [];

    public bool HasTrackChoice => AudioTracks.Count > 1 || SubtitleTracks.Count > 1;

    /// <summary>Raised on the UI thread for every applied position (VodSession listens).</summary>
    public event Action<PlaybackPosition>? PositionApplied;

    public void SeekBy(double seconds)
    {
        if (IsVodActive)
        {
            _player.Seek(seconds, SeekMode.Relative);
        }
    }

    public void SeekTo(double seconds)
    {
        if (IsVodActive)
        {
            _player.Seek(Math.Max(0, seconds), SeekMode.Absolute);
        }
    }

    [RelayCommand]
    private void SeekBack() => SeekBy(-SmallSeek);

    [RelayCommand]
    private void SeekForward() => SeekBy(SmallSeek);

    public void BeginScrub() => IsScrubbing = true;

    public void EndScrub()
    {
        if (!IsScrubbing)
        {
            return;
        }

        IsScrubbing = false;
        if (Duration is { } total)
        {
            SeekTo(SeekFraction * total);
        }
    }

    partial void OnSeekFractionChanged(double value)
    {
        if (IsScrubbing)
        {
            OnPropertyChanged(nameof(PositionText));
            OnPropertyChanged(nameof(RemainingText));
        }
    }

    [RelayCommand]
    public void SelectTrack(TrackOption? option)
    {
        if (option is null)
        {
            return;
        }

        ObservableCollection<TrackOption> list;
        if (option.Kind == TrackKind.Audio && option.Id is { } id)
        {
            _player.SetAudioTrack(id);
            list = AudioTracks;
        }
        else if (option.Kind == TrackKind.Subtitle)
        {
            _player.SetSubtitleTrack(option.Id);
            list = SubtitleTracks;
        }
        else
        {
            return;
        }

        // Optimistic (review C5): mark the choice now, so L / V cycle from it at once and the flyout's check moves without
        // waiting for mpv's track-list event (which replaces the collection with the same state when it arrives).
        for (var i = 0; i < list.Count; i++)
        {
            var t = list[i];
            if (t.IsSelected != (t.Id == option.Id))
            {
                list[i] = t with { IsSelected = t.Id == option.Id };
            }
        }
    }

    /// <summary>D5: L cycles audio tracks.</summary>
    public void NextAudioTrack() => SelectTrack(Following(AudioTracks));

    /// <summary>D5: V cycles subtitles, Off included.</summary>
    public void NextSubtitleTrack() => SelectTrack(Following(SubtitleTracks));

    private static TrackOption? Following(IList<TrackOption> list)
    {
        if (list.Count < 2)
        {
            return null;
        }

        var i = Enumerable.Range(0, list.Count).FirstOrDefault(i => list[i].IsSelected);
        return list[(i + 1) % list.Count];
    }

    private void ApplyPosition(PlaybackPosition p)
    {
        if (!IsVodActive || !ReferenceEquals(p.Request, _vodRequest))
        {
            return; // a tick the worker published for the previous load
        }

        Position = p.Seconds;
        Duration = p.Duration;
        if (!IsScrubbing)
        {
            SeekFraction = p.Duration is > 0 and var d ? Math.Clamp(p.Seconds / d, 0, 1) : 0;
        }

        PositionApplied?.Invoke(p);
    }

    private void ApplyTracks(PlayRequest? request, IReadOnlyList<MediaTrack> tracks)
    {
        AudioTracks.Clear();
        SubtitleTracks.Clear();
        if (IsVodActive && ReferenceEquals(request, _vodRequest))
        {
            foreach (var t in tracks.Where(t => t.Kind == TrackKind.Audio))
            {
                AudioTracks.Add(new TrackOption(t.Id, t.Kind, t.Label, t.IsSelected));
            }

            var subs = tracks.Where(t => t.Kind == TrackKind.Subtitle).ToList();
            if (subs.Count > 0)
            {
                SubtitleTracks.Add(new TrackOption(null, TrackKind.Subtitle, "Off", !subs.Any(s => s.IsSelected)));
                foreach (var t in subs)
                {
                    SubtitleTracks.Add(new TrackOption(t.Id, t.Kind, t.Label, t.IsSelected));
                }
            }
        }

        OnPropertyChanged(nameof(HasTrackChoice));
    }

    private void ResetVod()
    {
        IsScrubbing = false;
        Position = 0;
        Duration = null;
        SeekFraction = 0;
        IsEnded = false;
        AudioTracks.Clear();
        SubtitleTracks.Clear();
        OnPropertyChanged(nameof(HasTrackChoice));
    }
}
