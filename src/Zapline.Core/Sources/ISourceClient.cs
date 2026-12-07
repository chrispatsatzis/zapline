using Zapline.Core.Models;

namespace Zapline.Core.Sources;

/// <param name="StreamCredentials">All account pairs the stored URLs refer to (existing + newly found); null when the
/// source stores no URLs (Xtream).</param>
/// <param name="BulkUnsupported">Xtream only: true when the bulk channel list broke off after a long wait (the server
/// can never finish it: remember that and skip it next time), false when it worked, null when it wasn't tried.</param>
/// <param name="FailedCategories">Xtream only: keys of the categories whose channels could not be fetched even after the
/// retries. Whatever channels arrived for them is partial: the catalog must not present them as loaded (and not as
/// "empty").</param>
/// <param name="CategoryListIncomplete">Xtream only: the category list broke off and the retry did not complete it, so
/// categories (and their channels) may be missing altogether.</param>
/// <param name="Movies">Items a movie run (or an M3U playlist) delivered.</param>
/// <param name="Series">Items a series run delivered.</param>
/// <param name="TvgUrl">The playlist header's guide address, already tokenized.</param>
public sealed record SourceStats(int Channels, int Categories, int Skipped, int SkippedVod,
    IReadOnlyList<StreamCredential>? StreamCredentials = null, bool? BulkUnsupported = null,
    IReadOnlyList<string>? FailedCategories = null, bool CategoryListIncomplete = false,
    int Movies = 0, int Series = 0, string? TvgUrl = null)
{
    /// <summary>Something the provider has was not received.</summary>
    public bool Incomplete => CategoryListIncomplete || FailedCategories is { Count: > 0 };
}

/// <summary>
/// Spec §3.3 <c>ISourceClient</c>. The profile and its decrypted secrets are given to the constructor, so a client
/// instance is one sync of one profile. Throws <see cref="SourceException"/> for classified failures.
/// </summary>
public interface ISourceClient
{
    Task<SourceStats> SyncAsync(ISyncSink sink, IProgress<SyncProgress>? progress, CancellationToken ct);

    /// <summary>
    /// The account pairs the URLs stored so far refer to (M3U: placeholders are tokenized as the playlist is read), so a
    /// partial catalog can be published only after they are saved. Null for a source that stores no account in its URLs.
    /// </summary>
    IReadOnlyList<StreamCredential>? CurrentStreamCredentials => null;
}
