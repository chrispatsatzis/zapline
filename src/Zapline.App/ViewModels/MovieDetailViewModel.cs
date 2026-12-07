using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.Core.Library;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>The Movies detail pane for one movie.</summary>
public sealed partial class MovieDetailViewModel(MoviePlayInfo info, MoviesViewModel page) : ObservableObject
{
    public MoviePlayInfo Info { get; } = info;

    public string Key => Info.Key;

    public string Title => Info.Name;

    public string? Poster => Info.Poster;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FactsLine), nameof(Plot), nameof(CastLine), nameof(DirectorLine), nameof(Backdrop))]
    public partial MovieDetails? Details { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResume), nameof(PlayText))]
    public partial ResumePoint? Resume { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayText), nameof(WatchedText))]
    public partial bool IsWatched { get; set; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingDetails { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    public bool HasResume => Resume is not null;

    public string PlayText => Resume is { } r ? "Resume " + ResumeRules.Clock(r.PositionSeconds) : IsWatched ? "Play again" : "Play";

    public string WatchedText => IsWatched ? "Mark as unwatched" : "Mark as watched";

    public string? Plot => Details?.Plot;

    public string? Backdrop => Details?.Backdrop;

    public string? CastLine => string.IsNullOrWhiteSpace(Details?.Cast) ? null : "Cast: " + Details.Cast;

    public string? DirectorLine => string.IsNullOrWhiteSpace(Details?.Director) ? null : "Director: " + Details.Director;

    /// <summary>"2001 · ★ 7.8 · 1:40:00 · Drama" (only the parts that are known).</summary>
    public string FactsLine
    {
        get
        {
            var parts = new List<string>(4);
            if (LibraryItem.SubtitleFor(Info.Year, Info.Rating) is { } head)
            {
                parts.Add(head);
            }

            if (Details?.DurationSeconds is > 0 and var d)
            {
                parts.Add(ResumeRules.Clock(d));
            }

            if (!string.IsNullOrWhiteSpace(Details?.Genre))
            {
                parts.Add(Details.Genre);
            }

            return string.Join(" · ", parts);
        }
    }

    [RelayCommand]
    private Task PlayAsync() => page.PlayAsync(this, Resume?.PositionSeconds);

    [RelayCommand]
    private Task StartOverAsync() => page.PlayAsync(this, null);

    [RelayCommand]
    private Task ToggleFavoriteAsync() => page.ToggleFavoriteAsync(this);

    [RelayCommand]
    private Task ToggleWatchedAsync() => page.ToggleWatchedAsync(this);
}
