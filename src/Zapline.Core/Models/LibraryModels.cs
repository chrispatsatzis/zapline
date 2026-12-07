namespace Zapline.Core.Models;

public enum LibraryListKind
{
    Category,
    All,
    Favorites,
    ContinueWatching,
}

/// <summary>Spec §6.5: Default (provider order), A–Z, Year and Added (newest first; empty values last).</summary>
public enum LibrarySort
{
    Default,
    Name,
    Year,
    Added,
}

/// <param name="Kind"><see cref="ItemKind.Movie"/> or <see cref="ItemKind.Series"/>.</param>
public sealed record LibraryQuery(string Kind, LibraryListKind List, string? CategoryKey = null, LibrarySort Sort = LibrarySort.Default,
    string? Filter = null)
{
    /// <summary>Continue watching holds the 50 most recent titles (deviation 13).</summary>
    public const int ContinueLimit = 50;

    public static LibraryQuery All(string kind, LibrarySort sort = LibrarySort.Default) => new(kind, LibraryListKind.All, Sort: sort);

    public static LibraryQuery ForCategory(string kind, string key, LibrarySort sort = LibrarySort.Default) =>
        new(kind, LibraryListKind.Category, key, sort);

    public static LibraryQuery Favorites(string kind) => new(kind, LibraryListKind.Favorites);

    public static LibraryQuery Continue(string kind) => new(kind, LibraryListKind.ContinueWatching);

    public LibraryQuery WithFilter(string? filter) => this with { Filter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim() };
}

/// <summary>A movie or series row (what a virtualized row needs, nothing more).</summary>
/// <param name="Progress">Movies: resume position / duration (0–1) when a resume row exists.</param>
/// <param name="Note">Series in Continue watching: "S2 · E5" of the most recent episode.</param>
public sealed record LibrarySummary(string Kind, string Key, string Name, string? Poster, int? Year, double? Rating, string CategoryKey,
    bool IsFavorite, double? Progress = null, bool Watched = false, string? Note = null);

/// <summary>Everything needed to play a movie. <paramref name="Stream"/> is the Xtream stream id or the tokenized M3U URL.</summary>
public sealed record MoviePlayInfo(string Key, string Name, string CategoryKey, string? Poster, int? Year, double? Rating,
    string? ContainerExt, string Stream, string? UserAgent, string? Referrer)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Key = ").Append(Key).Append(", Name = ").Append(Name).Append(" (stream redacted)");
        return true;
    }
}

public sealed record SeriesInfo(string Key, string Name, string CategoryKey, string? Poster, int? Year, double? Rating, long? LastModified);

/// <summary>Spec §4.6 movie_details (lazy cache).</summary>
public sealed record MovieDetails(string Key, string? Plot, string? Cast, string? Director, string? Genre, int? DurationSeconds,
    string? Backdrop, string? ReleaseDate, DateTimeOffset FetchedAt);

/// <summary>Spec §4.6 series_details + episodes (lazy cache).</summary>
public sealed record SeriesDetails(string SeriesKey, string? Plot, string? Cast, string? Director, string? Genre, string? Backdrop,
    long? LastModified, DateTimeOffset FetchedAt, IReadOnlyList<EpisodeInfo> Episodes);

/// <param name="Key">The provider's episode id (spec §4.3: the <c>id</c> field of get_series_info).</param>
public sealed record EpisodeInfo(string Key, string SeriesKey, int Season, int Episode, string Title, string? ContainerExt,
    int? DurationSeconds, string? Plot, string? Image, long Sort);

/// <param name="Kind"><see cref="ItemKind.Movie"/> or <see cref="ItemKind.Episode"/>.</param>
/// <param name="ParentKey">The series key of an episode; null for movies.</param>
public sealed record ResumePoint(string Kind, string Key, string? ParentKey, double PositionSeconds, double? DurationSeconds,
    DateTimeOffset UpdatedAt);

public sealed record EpisodeProgress(IReadOnlyDictionary<string, ResumePoint> Resume, IReadOnlySet<string> Watched)
{
    public static readonly EpisodeProgress Empty = new(new Dictionary<string, ResumePoint>(), new HashSet<string>());
}

/// <summary>What <c>LibraryRepository.SaveProgressAsync</c> did with a position (spec §5.6 thresholds).</summary>
public enum ProgressOutcome
{
    Cleared,
    Saved,
    Watched,
}

/// <summary>A category in the Settings hidden-categories manager.</summary>
public sealed record HiddenCategoryRow(string Kind, string Key, string Name, bool Hidden);

/// <summary>One search result. <paramref name="Number"/> is set for channels, <paramref name="Year"/> for movies and series.</summary>
public sealed record SearchHit(string Kind, string Key, string Name, string? Image, string CategoryKey, string? CategoryName, int? Number,
    int? Year);

/// <param name="Total">Matches in this kind, counted up to <c>SearchRepository.CountCap</c>.</param>
public sealed record SearchGroup(string Kind, IReadOnlyList<SearchHit> Hits, int Total, bool TotalCapped);

/// <param name="UsedIndex">False when at least one kind fell back to the LIKE scan (its FTS index was not current).</param>
public sealed record SearchResults(string Text, IReadOnlyList<SearchGroup> Groups, bool UsedIndex)
{
    public static SearchResults Empty(string text) => new(text, [], true);

    public int HitCount => Groups.Sum(g => g.Hits.Count);
}
