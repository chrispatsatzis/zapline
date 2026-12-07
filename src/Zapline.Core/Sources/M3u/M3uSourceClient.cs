using System.Globalization;
using Zapline.Core.Models;

namespace Zapline.Core.Sources.M3u;

/// <summary>
/// Spec §4.2. Every entry keeps its own URL (and per-entry UA/referrer): Zapline never hands the playlist to mpv,
/// because mpv drops the per-file user-agent on redirect-inserted entries (M1 finding).
/// </summary>
/// <param name="movies">File /movie/ and /series/ entries as movies (the sink must take them) instead of skipping them.</param>
public sealed class M3uSourceClient(Profile profile, ProfileSecrets secrets, HttpClient http, bool movies = false) : ISourceClient
{
    public const string Uncategorized = "Uncategorized";
    private const int ProgressEvery = 1000;
    private List<StreamCredential>? _pairs;

    /// <summary>Everything tokenized so far; read from the same flow that parses (the sink's checkpoint callback), or after the run.</summary>
    public IReadOnlyList<StreamCredential>? CurrentStreamCredentials => _pairs?.ToArray();

    public async Task<SourceStats> SyncAsync(ISyncSink sink, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new SyncProgress(SyncPhase.Connecting, 0, 0, null));
        if (profile.Kind == SourceKind.M3uUrl && string.IsNullOrWhiteSpace(secrets.M3uUrl))
        {
            throw new SourceException(SyncErrorKind.InvalidFormat, "This source has no playlist address.");
        }

        using var opened = profile.Kind == SourceKind.M3uFile
            ? await SourceStreams.OpenFileAsync(profile.M3uFilePath ?? "", ct).ConfigureAwait(false)
            : await SourceStreams.OpenUrlAsync(http, secrets.M3uUrl ?? "", profile.UserAgent, ct).ConfigureAwait(false);

        var stats = new M3uParseStats();
        var pairs = _pairs = new List<StreamCredential>(secrets.StreamCredentials ?? []); // existing indices stay valid
        var categories = new Dictionary<string, int>(StringComparer.Ordinal);
        var keys = new KeyDeduper();
        var channels = 0;
        var skippedVod = 0;
        var movieCategories = new Dictionary<string, int>(StringComparer.Ordinal);
        var movieKeys = new KeyDeduper();
        var movieCount = 0;

        await foreach (var e in M3uParser.ParseAsync(opened.Stream, stats, ct).ConfigureAwait(false))
        {
            if (ItemKeys.IsVod(e.Url))
            {
                if (!movies)
                {
                    skippedVod++;
                    continue;
                }

                // Spec §4.2: /movie/ and /series/ entries are movies (series episodes in a playlist have no series structure).
                var movieGroup = e.GroupTitle ?? e.ExtGrp ?? Uncategorized;
                if (!movieCategories.ContainsKey(movieGroup))
                {
                    movieCategories[movieGroup] = movieCategories.Count;
                    await sink.AddCategoryAsync(new CategoryRecord(movieGroup, movieGroup, movieCategories[movieGroup], Kind: ItemKind.Movie), ct)
                        .ConfigureAwait(false);
                }

                await sink.AddMovieAsync(new MovieRecord(movieKeys.Unique(ItemKeys.MovieKey(e.Url), movieGroup), movieGroup, e.Name,
                    Tokenized(e.TvgLogo, pairs), ItemKeys.YearOf(e.Name), null, ItemKeys.ContainerOf(e.Url),
                    StreamCredentials.Tokenize(e.Url, pairs), e.UserAgent, Tokenized(e.Referrer, pairs), null, movieCount), ct)
                    .ConfigureAwait(false);
                movieCount++;
                continue;
            }

            var group = e.GroupTitle ?? e.ExtGrp ?? Uncategorized;
            if (!categories.ContainsKey(group))
            {
                categories[group] = categories.Count;
                await sink.AddCategoryAsync(new CategoryRecord(group, group, categories[group]), ct).ConfigureAwait(false);
            }

            var key = keys.Unique(ItemKeys.LiveKey(e.TvgId, e.Name, e.Url), group); // from the raw URL
            int? number = int.TryParse(e.TvgChno, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
            var stream = StreamCredentials.Tokenize(e.Url, pairs); // the account never reaches SQLite (deviation 8)
            await sink.AddChannelAsync(
                new ChannelRecord(key, group, number, e.Name, Tokenized(e.TvgLogo, pairs), stream, e.TvgId, e.UserAgent,
                    Tokenized(e.Referrer, pairs), channels),
                ct).ConfigureAwait(false);
            channels++;

            if (channels % ProgressEvery == 0)
            {
                progress?.Report(new SyncProgress(SyncPhase.Downloading, channels, opened.BytesRead(), opened.Length));
            }
        }

        if (channels == 0 && skippedVod == 0 && movieCount == 0 && !stats.LooksLikeM3u)
        {
            throw new SourceException(SyncErrorKind.InvalidFormat, "That doesn't look like an M3U playlist.");
        }

        progress?.Report(new SyncProgress(SyncPhase.Downloading, channels, opened.BytesRead(), opened.Length));
        var tvg = stats.TvgUrl is { } raw ? StreamCredentials.Tokenize(raw, pairs) : null; // the account never reaches SQLite
        return new SourceStats(channels, categories.Count, stats.Skipped, skippedVod, pairs, Movies: movieCount, TvgUrl: tvg);
    }

    private static string? Tokenized(string? url, List<StreamCredential> pairs) =>
        url is null ? null : StreamCredentials.Tokenize(url, pairs);
}
