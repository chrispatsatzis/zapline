namespace Zapline.Core.Storage;

public enum ChannelListKind
{
    All,
    Favorites,
    Recent,
    Category,
}

/// <summary>
/// One channel list as the UI shows it (and as zapping walks it, spec §5.5). <see cref="Filter"/> is the raw text of
/// the search box; it's folded and escaped here.
/// </summary>
public sealed record ChannelQuery(ChannelListKind Kind, string? CategoryKey = null, string? Filter = null)
{
    public const int RecentLimit = 50;

    public static readonly ChannelQuery All = new(ChannelListKind.All);

    public static ChannelQuery ForCategory(string key) => new(ChannelListKind.Category, key);

    public ChannelQuery WithFilter(string? filter) => this with { Filter = string.IsNullOrWhiteSpace(filter) ? null : filter };
}
