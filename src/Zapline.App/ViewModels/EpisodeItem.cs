using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.Core.Library;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

public sealed partial class EpisodeItem(EpisodeInfo info, SeriesDetailViewModel owner) : ObservableObject
{
    public EpisodeInfo Info { get; } = info;

    public string Key => Info.Key;

    public string Heading => $"E{Info.Episode} · {(string.IsNullOrWhiteSpace(Info.Title) ? "Episode " + Info.Episode.ToString(CultureInfo.InvariantCulture) : Info.Title)}";

    public string? DurationText => Info.DurationSeconds is > 0 and var d ? ResumeRules.Clock(d) : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial double? Progress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchedText))]
    public partial bool IsWatched { get; set; }

    [ObservableProperty]
    public partial double? ResumeSeconds { get; set; }

    public bool HasProgress => Progress is > 0;

    public string WatchedText => IsWatched ? "Mark as unwatched" : "Mark as watched";

    [RelayCommand]
    private Task PlayAsync() => owner.PlayEpisodeAsync(this, ResumeSeconds);

    [RelayCommand]
    private Task ToggleWatchedAsync() => owner.ToggleEpisodeWatchedAsync(this);
}

public sealed record SeasonItem(int Number, IReadOnlyList<EpisodeItem> Episodes)
{
    public string Label => Number == 0 ? "Specials" : "Season " + Number.ToString(CultureInfo.InvariantCulture);
}
