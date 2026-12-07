namespace Zapline.Core.Models;

public static class ItemKind
{
    public const string Live = "live";
    public const string Movie = "movie";
    public const string Series = "series";
    public const string Episode = "episode";
}

/// <summary>
/// A category as a source delivers it; <paramref name="Key"/> is stable across refreshes. <paramref name="Loaded"/> is
/// false while a slow source has listed the category but not yet delivered its channels (the UI shows "…", not 0).
/// <paramref name="Kind"/> is <see cref="ItemKind"/>: live, movie or series categories share one table.
/// </summary>
public sealed record CategoryRecord(string Key, string Name, int Sort, bool Loaded = true, string Kind = ItemKind.Live);

/// <summary>
/// A live channel as a source delivers it. <paramref name="Stream"/> is the full URL for M3U and the
/// <c>stream_id</c> for Xtream (the URL is built at play time by <c>StreamUrls</c>, so the DB holds no password).
/// <paramref name="Number"/> is the provider number (tvg-chno / Xtream num, only when &gt; 0) or null: the writer
/// numbers the others by their rank in <paramref name="Sort"/> order when it publishes, so a catalog written in any
/// arrival order is numbered identically. <paramref name="Sort"/> is a sort key, not a position: it only has to order
/// the channels (and a duplicate stream id keeps the copy with the lowest key).
/// </summary>
public sealed record ChannelRecord(
    string Key,
    string CategoryKey,
    int? Number,
    string Name,
    string? Logo,
    string Stream,
    string? EpgId,
    string? UserAgent,
    string? Referrer,
    long Sort);

/// <summary>A row of the categories pane. <paramref name="Loaded"/> is false while the category's channels are still arriving.</summary>
public sealed record CategorySummary(string Key, string Name, int ChannelCount, bool Loaded = true);

/// <summary>A row of the channel list (what a virtualized row needs, nothing more).</summary>
public sealed record ChannelSummary(string Key, int Number, string Name, string? Logo, string CategoryKey, bool IsFavorite);

/// <summary>Everything needed to play a channel.</summary>
public sealed record ChannelPlayInfo(
    string Key,
    int Number,
    string Name,
    string? Logo,
    string CategoryKey,
    string Stream,
    string? UserAgent,
    string? Referrer)
{
    /// <summary>The logo (and a view model's filled copy of it) can carry an account: ToString never prints it.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture,
            $"Key = {Key}, Number = {Number}, Name = {Name}, Logo = {Sources.Redact.Url(Logo)}, CategoryKey = {CategoryKey}, Stream = {Sources.Redact.Url(Stream)}, UserAgent = {UserAgent}, Referrer = {Sources.Redact.Url(Referrer)}");
        return true;
    }
}

/// <summary>
/// A movie (spec §4.6). <paramref name="Stream"/> is the Xtream <c>stream_id</c> (URL built at play time from
/// <paramref name="ContainerExt"/>) or the tokenized M3U URL. M3U movies have no year, rating or added time.
/// </summary>
public sealed record MovieRecord(
    string Key,
    string CategoryKey,
    string Name,
    string? Poster,
    int? Year,
    double? Rating,
    string? ContainerExt,
    string Stream,
    string? UserAgent,
    string? Referrer,
    long? AddedAt,
    long Sort);

/// <summary>A series (spec §4.6); its seasons and episodes are fetched lazily in M4.</summary>
public sealed record SeriesRecord(
    string Key,
    string CategoryKey,
    string Name,
    string? Poster,
    int? Year,
    double? Rating,
    long? LastModified,
    long Sort);
