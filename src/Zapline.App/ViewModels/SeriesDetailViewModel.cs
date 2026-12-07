using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.Core.Library;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>The Series detail pane: header, season tabs, episodes, the main Play/Continue action.</summary>
public sealed partial class SeriesDetailViewModel(SeriesInfo info, SeriesViewModel page) : ObservableObject
{
    public SeriesInfo Info { get; } = info;

    public string Key => Info.Key;

    public string Title => Info.Name;

    public string? Poster => Info.Poster;

    public string FactsLine => LibraryItem.SubtitleFor(Info.Year, Info.Rating) is { } s
        ? Details?.Genre is { Length: > 0 } g ? $"{s} · {g}" : s
        : Details?.Genre ?? "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FactsLine), nameof(Plot), nameof(Backdrop), nameof(CastLine))]
    public partial SeriesDetails? Details { get; private set; }

    public string? Plot => Details?.Plot;

    public string? Backdrop => Details?.Backdrop;

    public string? CastLine => string.IsNullOrWhiteSpace(Details?.Cast) ? null : "Cast: " + Details.Cast;

    public ObservableCollection<SeasonItem> Seasons { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Episodes), nameof(SeasonWatchedText))]
    public partial SeasonItem? SelectedSeason { get; set; }

    public IReadOnlyList<EpisodeItem> Episodes => SelectedSeason?.Episodes ?? [];

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingEpisodes { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlayTarget))]
    public partial string PlayText { get; private set; } = "";

    public bool HasPlayTarget => _playTarget is not null;

    public string SeasonWatchedText => SelectedSeason?.Episodes.All(e => e.IsWatched) == true ? "Mark season as unwatched" : "Mark season as watched";

    private EpisodeItem? _playTarget;

    /// <summary>Replaces seasons and episodes from <paramref name="details"/> and applies <paramref name="progress"/>.</summary>
    internal void Apply(SeriesDetails details, EpisodeProgress progress)
    {
        var keepSeason = SelectedSeason?.Number;
        Details = details;
        Seasons.Clear();
        foreach (var group in details.Episodes.GroupBy(e => e.Season).OrderBy(g => g.Key == 0 ? int.MaxValue : g.Key))
        {
            Seasons.Add(new SeasonItem(group.Key, group.OrderBy(e => e.Episode).ThenBy(e => e.Sort).Select(e => new EpisodeItem(e, this)).ToList()));
        }

        ApplyProgress(progress, keepSeason);
    }

    internal void ApplyProgress(EpisodeProgress progress, int? keepSeason = null)
    {
        var all = Seasons.SelectMany(s => s.Episodes).ToList();
        foreach (var e in all)
        {
            e.IsWatched = progress.Watched.Contains(e.Key);
            if (progress.Resume.TryGetValue(e.Key, out var r))
            {
                e.ResumeSeconds = r.PositionSeconds;
                e.Progress = r.DurationSeconds is > 0 and var d ? Math.Clamp(r.PositionSeconds / d, 0, 1) : null;
            }
            else
            {
                e.ResumeSeconds = null;
                e.Progress = null;
            }
        }

        // Continue: the most recently saved resume point; else the episode after the last watched one; else the first.
        var resume = progress.Resume.Values.OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        // Specials (season 0) never decide where "after the last watched" is (review M4).
        var regular = all.Where(e => e.Info.Season != 0).ToList();
        var lastWatched = regular.FindLastIndex(e => e.IsWatched);
        _playTarget = resume is not null ? all.FirstOrDefault(e => e.Key == resume.Key)
            : lastWatched >= 0 && lastWatched + 1 < regular.Count ? regular[lastWatched + 1]
            : all.FirstOrDefault();
        var everything = all.Count > 0 && all.All(e => e.IsWatched);
        PlayText = _playTarget is not { } t ? ""
            : everything ? "Watch again"
            : (resume is not null || all.Any(e => e.IsWatched) ? "Continue " : "Play ") + $"S{t.Info.Season} · E{t.Info.Episode}";
        if (everything)
        {
            _playTarget = all[0];
        }

        SelectedSeason = Seasons.FirstOrDefault(s => s.Number == keepSeason)
            ?? Seasons.FirstOrDefault(s => _playTarget is not null && s.Number == _playTarget.Info.Season)
            ?? Seasons.FirstOrDefault();
        OnPropertyChanged(nameof(HasPlayTarget));
        OnPropertyChanged(nameof(SeasonWatchedText));
    }

    [RelayCommand]
    private Task PlayAsync() => _playTarget is { } t ? page.PlayEpisodeAsync(this, t, t.ResumeSeconds) : Task.CompletedTask;

    [RelayCommand]
    private Task ToggleFavoriteAsync() => page.ToggleFavoriteAsync(this);

    [RelayCommand]
    private Task ToggleSeasonWatchedAsync() => page.ToggleSeasonWatchedAsync(this);

    [RelayCommand]
    private Task RetryAsync() => page.RefreshDetailAsync(force: true);

    internal Task PlayEpisodeAsync(EpisodeItem episode, double? start) => page.PlayEpisodeAsync(this, episode, start);

    internal Task ToggleEpisodeWatchedAsync(EpisodeItem episode) => page.ToggleEpisodeWatchedAsync(this, episode);
}
