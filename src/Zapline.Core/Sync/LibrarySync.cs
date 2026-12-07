using System.Globalization;
using System.Text.Json;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Storage;

namespace Zapline.Core.Sync;

/// <summary>
/// Deviation 5: the Xtream library phase. Movies, then series, each with its own writer, swap and state, through the
/// same engine as live channels. One kind failing never touches the other.
/// </summary>
internal sealed class LibrarySync(ProfileStore store, HttpClient http, TimeProvider time, XtreamTimeouts? timeouts, XtreamSyncOptions? options)
{
    public static string LastSuccess(string kind) => $"library_{kind}_last_success";

    /// <summary>When the kind's last non-cancelled attempt failed: automatic refreshes wait out a backoff after it.</summary>
    public static string LastFailure(string kind) => $"library_{kind}_last_failure";

    public static string LastResult(string kind) => $"library_{kind}_last_result";

    private static string CountsKey(string kind) => $"xtream_category_counts_{kind}";

    private static string BulkKey(string kind) => $"xtream_bulk_unsupported_{kind}";

    private static readonly TimeSpan BulkMemory = TimeSpan.FromDays(14);

    /// <summary>Called (on a background thread) right after a kind's swap committed, with the kind (review M10).</summary>
    public Action<string>? KindSwapped { get; init; }

    /// <param name="only">The kinds to run (null: both). A kind that is still fresh is not downloaded again.</param>
    public async Task<LibraryResult> RunAsync(Profile profile, ProfileDatabase db, IReadOnlyCollection<string>? only, IProgress<SyncProgress>? progress,
        CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var kinds = new List<LibraryKindResult>();
        foreach (var kind in new[] { XtreamKind.Movies, XtreamKind.Series })
        {
            if (only is not null && !only.Contains(kind.Kind))
            {
                continue;
            }

            var outcome = await RunKindAsync(profile, db, kind, progress, ct).ConfigureAwait(false);
            kinds.Add(outcome);
            if (outcome.Success)
            {
                try
                {
                    KindSwapped?.Invoke(kind.Kind);
                }
                catch (Exception ex)
                {
                    BackgroundFailures.Report("Handling a library swap", ex); // a subscriber's bug never fails the other kind
                }
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }
        }

        return new LibraryResult(kinds, time.GetElapsedTime(started), time.GetUtcNow());
    }

    private async Task<LibraryKindResult> RunKindAsync(Profile profile, ProfileDatabase db, XtreamKind kind, IProgress<SyncProgress>? progress,
        CancellationToken ct)
    {
        var repo = new CatalogRepository(db);
        var writer = new LibraryWriter(db, kind.Kind);
        LibraryKindResult? built = null;
        try
        {
            var skipBulk = await GetAsync(repo, BulkKey(kind.Kind)) is { } bulk
                           && DateTimeOffset.TryParse(bulk, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
                           && time.GetUtcNow() - when is { } age && age >= TimeSpan.Zero && age < BulkMemory;
            var counts = await GetCountsAsync(repo, CountsKey(kind.Kind));
            var client = new XtreamSourceClient(profile, store.GetSecrets(profile), http, timeouts,
                (options ?? new XtreamSyncOptions()) with { SkipBulk = skipBulk, CategoryCounts = counts }, time);

            await writer.BeginAsync(ct).ConfigureAwait(false);
            var stats = await client.SyncKindAsync(kind, writer, progress, ct).ConfigureAwait(false);
            if (stats.BulkUnsupported is { } unsupported)
            {
                await repo.SetStateAsync(BulkKey(kind.Kind), unsupported ? time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture) : "0",
                    CancellationToken.None).ConfigureAwait(false);
            }

            await writer.CommitAsync(new LibraryWriter.CommitOptions(stats.FailedCategories, stats.CategoryListIncomplete, o =>
            {
                built = new LibraryKindResult(kind.Kind, true, o.Items, o.Categories);
                return
                [
                    new(LastResult(kind.Kind), JsonSerializer.Serialize(built, GuideSync.Json)),
                    new(LastSuccess(kind.Kind), time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)),
                ];
            }, stats.Incomplete ? null : CountsKey(kind.Kind)), ct).ConfigureAwait(false);
            return built!;
        }
        catch (Exception ex)
        {
            try
            {
                await writer.AbortAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // cleanup never masks the outcome
            }

            var (error, message) = SyncErrors.Classify(ex, ct, kind.Noun);
            var failed = new LibraryKindResult(kind.Kind, false, 0, 0, error, message);
            try
            {
                await repo.SetStateAsync(LastResult(kind.Kind), JsonSerializer.Serialize(failed, GuideSync.Json), CancellationToken.None)
                    .ConfigureAwait(false);
                if (error != SyncErrorKind.Cancelled)
                {
                    await repo.SetStateAsync(LastFailure(kind.Kind), time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // best effort
            }

            return failed;
        }
    }

    private static async Task<string?> GetAsync(CatalogRepository repo, string key)
    {
        try
        {
            return await repo.GetStateAsync(key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return null; // hints only
        }
    }

    /// <summary>The per-category item counts of the last run (a hint). Unreadable or malformed JSON means no hint.</summary>
    private static async Task<Dictionary<string, int>?> GetCountsAsync(CatalogRepository repo, string key)
    {
        try
        {
            return await repo.GetStateAsync(key, CancellationToken.None).ConfigureAwait(false) is { } json
                ? JsonSerializer.Deserialize<Dictionary<string, int>>(json)
                : null;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or JsonException)
        {
            return null; // hints only
        }
    }
}
