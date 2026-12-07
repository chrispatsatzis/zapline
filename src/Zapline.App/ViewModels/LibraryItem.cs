using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>One virtualized movie or series row: a skeleton until its page arrives, then filled in place.</summary>
public sealed partial class LibraryItem(int index) : ObservableObject
{
    public int Index { get; } = index;

    [ObservableProperty]
    public partial bool IsLoaded { get; set; }

    [ObservableProperty]
    public partial string Kind { get; set; } = ItemKind.Movie;

    [ObservableProperty]
    public partial string Key { get; set; } = "";

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string? Poster { get; set; }

    [ObservableProperty]
    public partial string CategoryKey { get; set; } = "";

    [ObservableProperty]
    public partial string? Subtitle { get; set; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial double? Progress { get; set; }

    [ObservableProperty]
    public partial bool IsWatched { get; set; }

    [ObservableProperty]
    public partial int? Year { get; set; }

    public bool HasProgress => Progress is > 0;

    internal void Fill(LibrarySummary s, string? poster)
    {
        Kind = s.Kind;
        Key = s.Key;
        Name = s.Name;
        Poster = poster;
        CategoryKey = s.CategoryKey;
        Year = s.Year;
        Subtitle = s.Note ?? SubtitleFor(s.Year, s.Rating);
        IsFavorite = s.IsFavorite;
        Progress = s.Progress;
        IsWatched = s.Watched;
        IsLoaded = true;
    }

    internal static string? SubtitleFor(int? year, double? rating)
    {
        var parts = new List<string>(2);
        if (year is { } y)
        {
            parts.Add(y.ToString(CultureInfo.InvariantCulture));
        }

        if (rating is > 0 and var r)
        {
            parts.Add("★ " + r.ToString("0.0", CultureInfo.InvariantCulture));
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}
