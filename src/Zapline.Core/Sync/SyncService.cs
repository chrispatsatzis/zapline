using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;
using Zapline.Core.Sources.M3u;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Storage;

namespace Zapline.Core.Sync;

/// <summary>
/// Spec §4.5. Runs one profile's sync off the caller's thread: source client → <see cref="CatalogWriter"/> staging →
/// atomic swap. Failure or cancellation drops staging and keeps the live catalog. One sync per profile at a time.
/// Error messages are redacted: they never contain a URL credential or the password.
/// </summary>
public sealed class SyncService(ProfileStore store, AppPaths paths, HttpClient http, TimeProvider time,
    SyncServiceOptions? options = null) : IDisposable
{
    /// <summary>Shown when a profile database was written by a newer Zapline.</summary>
    public const string SchemaTooNewText = "This source's channel list was made by a newer version of Zapline. Update Zapline to use it.";

    internal const string LastSuccess = "last_success";
    private const string BulkUnsupportedKey = "xtream_bulk_unsupported";
    private const string CategoryCountsKey = "xtream_category_counts";

    /// <summary>A server whose bulk list broke after a long wait is not asked for it again for this long.</summary>
    private static readonly TimeSpan BulkUnsupportedMemory = TimeSpan.FromDays(14);
    private readonly SyncServiceOptions _options = options ?? new SyncServiceOptions();
    private const string LastResult = "last_result";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, Lazy<Task<ProfileDatabase>>> _databases = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    private readonly CancellationTokenSource _shutdown = new();
    private volatile bool _disposed;

    /// <summary>Raised (on a background thread) after a successful swap, with the profile id.</summary>
    public event Action<string>? CatalogSwapped;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _guideGates = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _libraryGates = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _profileStops = new();
    private readonly ConcurrentDictionary<string, bool> _deletedProfiles = new(); // ids are never reused (ProfileStore.NewId)

    /// <summary>Raised (on a background thread) after a successful guide swap, with the profile id.</summary>
    public event Action<string>? GuideSwapped;

    /// <summary>Raised (on a background thread) after a library phase stored at least one kind, with the profile id.</summary>
    public event Action<string>? LibrarySwapped;

    /// <summary>
    /// Raised (on a background thread) right after one library kind swapped, with the profile id and the kind (movie, series),
    /// before the other kind is fetched: the search index of that kind can be rebuilt without waiting for the whole phase (review M10).
    /// </summary>
    public event Action<string, string>? LibraryKindSwapped;

    /// <summary>Cancelled by <see cref="DeleteProfileDataAsync"/>: the profile's background refreshes stop and release their gates.</summary>
    private CancellationToken ProfileStop(string profileId) =>
        _profileStops.GetOrAdd(profileId, _ => new CancellationTokenSource()).Token;

    /// <summary>Every gate that guards a profile's database, in the one order they are taken: channels, guide, library.</summary>
    /// <summary>
    /// A refresh that queued behind a gate, or started right after <see cref="DeleteProfileDataAsync"/> removed the stop token,
    /// must not open the profile's database again (that would recreate the deleted file).
    /// </summary>
    private void ThrowIfDeleted(string profileId)
    {
        if (_deletedProfiles.ContainsKey(profileId))
        {
            throw new OperationCanceledException("The profile was removed.");
        }
    }

    private SemaphoreSlim[] ProfileGates(string profileId) =>
    [
        _gates.GetOrAdd(profileId, _ => new SemaphoreSlim(1, 1)),
        _guideGates.GetOrAdd(profileId, _ => new SemaphoreSlim(1, 1)),
        _libraryGates.GetOrAdd(profileId, _ => new SemaphoreSlim(1, 1)),
    ];

    public async Task<CatalogRepository> OpenRepositoryAsync(Profile profile) =>
        new(await OpenDatabaseAsync(profile).ConfigureAwait(false));

    public async Task<ProfileDatabase> OpenDatabaseAsync(Profile profile)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfDeleted(profile.Id); // a late reader must not recreate a deleted profile's file
        var entry = _databases.GetOrAdd(profile.Id, id => new Lazy<Task<ProfileDatabase>>(() => OpenNewAsync(id)));
        try
        {
            return await entry.Value.ConfigureAwait(false);
        }
        catch
        {
            // A failed open (locked file, newer schema, full disk) must not stay cached for the whole session.
            _databases.TryRemove(new KeyValuePair<string, Lazy<Task<ProfileDatabase>>>(profile.Id, entry));
            throw;
        }
    }

    private async Task<ProfileDatabase> OpenNewAsync(string id)
    {
        var db = new ProfileDatabase(paths.ProfileDatabase(id));
        try
        {
            await db.InitializeAsync().ConfigureAwait(false);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Removes a profile's catalog files (<c>profiles/&lt;id&gt;.db</c> plus -wal/-shm). Waits for the profile's sync to
    /// finish (cancel it first), closes the database and deletes best effort: a locked file is left for the next start.
    /// </summary>
    public async Task DeleteProfileDataAsync(string profileId)
    {
        _deletedProfiles[profileId] = true; // refreshes that start (or wake up from a gate) after this are refused
        if (_profileStops.TryRemove(profileId, out var stop))
        {
            await stop.CancelAsync().ConfigureAwait(false); // running refreshes of this profile stop and release their gates
        }

        var gates = ProfileGates(profileId);
        var held = 0;
        try
        {
            foreach (var gate in gates)
            {
                await gate.WaitAsync().ConfigureAwait(false);
                held++;
            }

            if (_databases.TryRemove(profileId, out var entry) && entry.IsValueCreated)
            {
                try
                {
                    (await entry.Value.ConfigureAwait(false)).Dispose();
                }
                catch (Exception)
                {
                    // it never opened: nothing to close
                }
            }

            ProfileDatabase.DeleteFiles(paths.ProfileDatabase(profileId));
        }
        finally
        {
            for (var i = held - 1; i >= 0; i--)
            {
                gates[i].Release();
            }
        }
    }

    /// <summary>Closes every open database so each WAL is checkpointed into its .db file.</summary>
    public void Dispose()
    {
        _disposed = true;
        _shutdown.Cancel(); // running syncs stop (and publish nothing); each database then waits for its in-flight write
        foreach (var entry in _databases.Values)
        {
            if (entry.IsValueCreated && entry.Value.IsCompletedSuccessfully)
            {
                entry.Value.Result.Dispose();
            }
        }

        _databases.Clear();
    }

    public async Task<SyncResult> SyncAsync(Profile profile, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(profile.Id, _ => new SemaphoreSlim(1, 1));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ThrowIfDeleted(profile.Id);
            return await Task.Run(() => SyncCoreAsync(profile, progress, linked.Token), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Spec §4.5 "EPG refresh works the same way, independently": one guide refresh per profile at a time, off the
    /// caller's thread, never waiting for (or holding up) a channel sync.
    /// </summary>
    public async Task<GuideResult> RefreshGuideAsync(Profile profile, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var gate = _guideGates.GetOrAdd(profile.Id, _ => new SemaphoreSlim(1, 1));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token, ProfileStop(profile.Id));
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ThrowIfDeleted(profile.Id);
            var result = await Task.Run(async () =>
            {
                ProfileDatabase db;
                try
                {
                    db = await OpenDatabaseAsync(profile).ConfigureAwait(false);
                }
                catch (SchemaTooNewException)
                {
                    return new GuideResult(false, 0, 0, 0, 0, false, TimeSpan.Zero, time.GetUtcNow(), SyncErrorKind.StorageFailed, SchemaTooNewText);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return new GuideResult(false, 0, 0, 0, 0, false, TimeSpan.Zero, time.GetUtcNow(), SyncErrorKind.StorageFailed, GuideSync.StorageText);
                }

                return await new GuideSync(store, http, time, _options.Epg ?? EpgTimeouts.Default)
                    .RunAsync(profile, db, progress, linked.Token).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
            if (result.Success)
            {
                GuideSwapped?.Invoke(profile.Id);
            }

            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Spec §4.1/§4.5: no successful guide import yet, or the last one is older than the profile's guide interval.
    /// <paramref name="automatic"/> (the hourly check, not a user's request) leaves a guide alone for <see cref="RetryBackoff"/>
    /// after a failed attempt, so a server that keeps failing is not hit every hour.
    /// </summary>
    public async Task<bool> IsGuideStaleAsync(Profile profile, bool automatic = false)
    {
        var repo = await OpenRepositoryAsync(profile).ConfigureAwait(false);
        var value = await repo.GetStateAsync(GuideSync.LastSuccess, CancellationToken.None).ConfigureAwait(false);
        var last = ParseTime(value);
        if (last is null || time.GetUtcNow() - last is var age && (age < TimeSpan.Zero || age >= profile.EpgRefreshInterval))
        {
            return !automatic || !InBackoff(ParseTime(await repo.GetStateAsync(GuideSync.LastFailure, CancellationToken.None).ConfigureAwait(false)), last);
        }

        return false;
    }

    /// <summary>How long an automatic refresh leaves a failed guide or library kind alone. A manual update ignores it.</summary>
    public static readonly TimeSpan RetryBackoff = TimeSpan.FromHours(3);

    private static DateTimeOffset? ParseTime(string? value) =>
        value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    /// <summary>The last attempt failed (and nothing succeeded since) less than <see cref="RetryBackoff"/> ago.</summary>
    private bool InBackoff(DateTimeOffset? failure, DateTimeOffset? success) =>
        failure is { } f && (success is null || f >= success) && time.GetUtcNow() - f is var age && age >= TimeSpan.Zero && age < RetryBackoff;

    public async Task<GuideResult?> GetLastGuideResultAsync(Profile profile)
    {
        var value = await (await OpenRepositoryAsync(profile).ConfigureAwait(false))
            .GetStateAsync(GuideSync.LastResult, CancellationToken.None).ConfigureAwait(false);
        return value is null ? null : JsonSerializer.Deserialize<GuideResult>(value, Json);
    }

    public async Task<DateTimeOffset?> GetLastGuideSuccessAsync(Profile profile)
    {
        var value = await (await OpenRepositoryAsync(profile).ConfigureAwait(false))
            .GetStateAsync(GuideSync.LastSuccess, CancellationToken.None).ConfigureAwait(false);
        return value is null ? null : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    public async Task<bool> IsStaleAsync(Profile profile)
    {
        var last = await GetLastSuccessAsync(profile).ConfigureAwait(false);
        if (last is null)
        {
            return true;
        }

        var age = time.GetUtcNow() - last.Value;
        return age < TimeSpan.Zero || age >= profile.RefreshInterval; // negative age: the clock moved back
    }

    public async Task<DateTimeOffset?> GetLastSuccessAsync(Profile profile)
    {
        var repo = await OpenRepositoryAsync(profile).ConfigureAwait(false);
        var value = await repo.GetStateAsync(LastSuccess, CancellationToken.None).ConfigureAwait(false);
        return value is null ? null : DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    public async Task<SyncResult?> GetLastResultAsync(Profile profile)
    {
        var repo = await OpenRepositoryAsync(profile).ConfigureAwait(false);
        var value = await repo.GetStateAsync(LastResult, CancellationToken.None).ConfigureAwait(false);
        return value is null ? null : JsonSerializer.Deserialize<SyncResult>(value, Json);
    }

    /// <summary>
    /// Settings' "Last updated" for any source. A source whose database is open is read through it; a closed one is read
    /// read-only and is never created or migrated, so opening Settings does not leave a database open per source (review M9).
    /// A missing file is "never updated". A newer or corrupt file throws, and the caller shows the row as unreadable.
    /// </summary>
    public async Task<(DateTimeOffset? Success, SyncResult? Result)> PeekSyncStateAsync(Profile profile)
    {
        ThrowIfDeleted(profile.Id);
        if (_databases.TryGetValue(profile.Id, out var entry) && entry.Value.IsCompletedSuccessfully)
        {
            return (await GetLastSuccessAsync(profile).ConfigureAwait(false), await GetLastResultAsync(profile).ConfigureAwait(false));
        }

        var path = paths.ProfileDatabase(profile.Id);
        return await Task.Run(() =>
        {
            if (!File.Exists(path))
            {
                return ((DateTimeOffset?)null, (SyncResult?)null);
            }

            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection(cs);
            conn.Open();
            string? Read(string name)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM sync_state WHERE name = $n";
                cmd.Parameters.AddWithValue("$n", name);
                return cmd.ExecuteScalar() as string;
            }

            var success = Read(LastSuccess);
            var result = Read(LastResult);
            return (success is null ? null : DateTimeOffset.Parse(success, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                result is null ? null : JsonSerializer.Deserialize<SyncResult>(result, Json));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Deviation 5: the Xtream library phase (movies, then series), under its own gate. M3U profiles get their movies
    /// with the playlist, so for them this does nothing.
    /// </summary>
    public async Task<LibraryResult> SyncLibraryAsync(Profile profile, IProgress<SyncProgress>? progress, CancellationToken ct,
        IReadOnlyCollection<string>? kinds = null)
    {
        if (profile.Kind != SourceKind.Xtream)
        {
            return new LibraryResult([], TimeSpan.Zero, time.GetUtcNow());
        }

        var gate = _libraryGates.GetOrAdd(profile.Id, _ => new SemaphoreSlim(1, 1));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token, ProfileStop(profile.Id));
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ThrowIfDeleted(profile.Id);
            var result = await Task.Run(async () =>
            {
                ProfileDatabase db;
                try
                {
                    db = await OpenDatabaseAsync(profile).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var text = ex is SchemaTooNewException ? SchemaTooNewText : SyncResult.Describe(SyncErrorKind.StorageFailed);
                    return new LibraryResult([new LibraryKindResult(ItemKind.Movie, false, 0, 0, SyncErrorKind.StorageFailed, text)],
                        TimeSpan.Zero, time.GetUtcNow());
                }

                return await new LibrarySync(store, http, time, _options.XtreamTimeouts, _options.Xtream)
                    {
                        KindSwapped = kind => LibraryKindSwapped?.Invoke(profile.Id, kind),
                    }
                    .RunAsync(profile, db, kinds, progress, linked.Token).ConfigureAwait(false);
            }, CancellationToken.None).ConfigureAwait(false);
            if (result.Kinds.Any(k => k.Success))
            {
                LibrarySwapped?.Invoke(profile.Id);
            }

            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>An Xtream profile with a library kind (movies, series) that has not succeeded within its catalog refresh interval.</summary>
    public async Task<bool> IsLibraryStaleAsync(Profile profile, bool automatic = false) =>
        (await GetStaleLibraryKindsAsync(profile, automatic).ConfigureAwait(false)).Count > 0;

    /// <summary>
    /// The library kinds that are due: never synced or older than the refresh interval. With <paramref name="automatic"/>, a
    /// kind that failed less than <see cref="RetryBackoff"/> ago is left out. Pass the result to <see cref="SyncLibraryAsync"/>
    /// so a fresh kind is not downloaded again because the other one is stale.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetStaleLibraryKindsAsync(Profile profile, bool automatic = false)
    {
        if (profile.Kind != SourceKind.Xtream)
        {
            return [];
        }

        var repo = await OpenRepositoryAsync(profile).ConfigureAwait(false);
        var stale = new List<string>();
        foreach (var kind in new[] { ItemKind.Movie, ItemKind.Series })
        {
            var last = ParseTime(await repo.GetStateAsync(LibrarySync.LastSuccess(kind), CancellationToken.None).ConfigureAwait(false));
            if ((last is null || time.GetUtcNow() - last is var age && (age < TimeSpan.Zero || age >= profile.RefreshInterval))
                && (!automatic || !InBackoff(
                    ParseTime(await repo.GetStateAsync(LibrarySync.LastFailure(kind), CancellationToken.None).ConfigureAwait(false)), last)))
            {
                stale.Add(kind);
            }
        }

        return stale;
    }

    public ISourceClient CreateClient(Profile profile, ProfileSecrets secrets) =>
        CreateClient(profile, secrets, skipBulk: false, counts: null, movies: false);

    private ISourceClient CreateClient(Profile profile, ProfileSecrets secrets, bool skipBulk, IReadOnlyDictionary<string, int>? counts,
        bool movies = true) =>
        profile.Kind == SourceKind.Xtream
        ? new XtreamSourceClient(profile, secrets, http, _options.XtreamTimeouts,
            (_options.Xtream ?? new XtreamSyncOptions()) with { SkipBulk = skipBulk, CategoryCounts = counts ?? _options.Xtream?.CategoryCounts }, time)
        : new M3uSourceClient(profile, secrets, http, movies);

    private async Task<SyncResult> SyncCoreAsync(Profile profile, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        CatalogRepository? repo = null;
        CatalogWriter? writer = null;
        LibraryWriter? library = null;
        ISourceClient? client = null;
        var firstSync = false;
        var liveAtStart = 0;
        var recorded = false; // last_success / last_result are written by the swap itself
        SyncResult? built = null;
        SyncResult result;
        try
        {
            repo = await OpenRepositoryAsync(profile).ConfigureAwait(false);
            writer = new CatalogWriter(repo.Database);
            var secrets = store.GetSecrets(profile);
            await writer.BeginAsync(ct).ConfigureAwait(false);

            if (profile.Kind != SourceKind.Xtream)
            {
                library = new LibraryWriter(repo.Database, ItemKind.Movie);
                await library.BeginAsync(ct).ConfigureAwait(false);
            }

            // A first sync (no complete catalog yet) publishes partial catalogs as it goes; a refresh of a complete
            // catalog stays atomic and swaps once at the end.
            firstSync = await repo.GetStateAsync(LastSuccess, CancellationToken.None).ConfigureAwait(false) is null;
            var skipBulk = await BulkKnownUnsupportedAsync(repo).ConfigureAwait(false);
            var counts = profile.Kind == SourceKind.Xtream ? await LoadCategoryCountsAsync(repo).ConfigureAwait(false) : null;
            var source = client = CreateClient(profile, secrets, skipBulk, counts);
            var merged = secrets.StreamCredentials?.Count ?? 0;
            var usable = new UsableFlag();
            var stamped = progress is null ? null : new UsableProgress(progress, usable);
            ISyncSink sink = writer;
            if (firstSync)
            {
                // A restarted first sync must not shrink what the user can already browse (the catalog the abandoned run
                // published): nothing is published until this run has staged at least as much.
                liveAtStart = await writer.CountLiveChannelsAsync(ct).ConfigureAwait(false);
                var policy = _options.Checkpoints ?? new CheckpointPolicy();
                var trigger = new CheckpointTrigger(policy with { MinChannels = Math.Max(policy.MinChannels, liveAtStart) }, time,
                    categoryListPending: profile.Kind == SourceKind.Xtream);
                sink = new CheckpointingSink(writer, trigger,
                    beforeCheckpoint: () =>
                    {
                        // The stored URLs refer to account pairs by number: save the pairs found so far before anything refers to them.
                        merged = MergeKnownCredentials(profile, source, merged);
                        return Task.CompletedTask;
                    },
                    onCheckpoint: () =>
                    {
                        // Re-announce the latest report (with its category progress) as usable, so the chip keeps saying how far along it is.
                        if (stamped is null)
                        {
                            usable.Value = true;
                        }
                        else
                        {
                            stamped.MarkUsable(() => new SyncProgress(SyncPhase.Downloading, writer.ChannelsEstimate, 0, null));
                        }

                        CatalogSwapped?.Invoke(profile.Id);
                        return Task.CompletedTask;
                    });
            }

            if (library is not null)
            {
                sink = new LibrarySplitSink(sink, library);
            }

            var stats = await client.SyncAsync(sink, stamped, ct).ConfigureAwait(false);
            await RememberBulkAsync(repo, stats.BulkUnsupported).ConfigureAwait(false);
            MergeKnownCredentials(profile, stats.StreamCredentials, merged); // before the swap, so every stored URL can be filled

            progress?.Report(new SyncProgress(SyncPhase.Saving, stats.Channels, 0, null, Usable: usable.Value));
            // A first sync that did not get everything is committed (the user can browse it) but not recorded as a
            // success: the next start, or Retry, syncs again. A refresh keeps what it could not fetch from the last catalog.
            var incomplete = firstSync && stats.Incomplete;
            await writer.CommitAsync(new CatalogWriter.CommitOptions(
                stats.FailedCategories, stats.CategoryListIncomplete,
                o =>
                {
                    built = new SyncResult(true, o.Channels, o.Categories, stats.Skipped, stats.SkippedVod,
                        time.GetElapsedTime(started), time.GetUtcNow(), KeptCategories: o.KeptCategories,
                        NotLoadedCategories: o.NotLoadedCategories, Incomplete: incomplete, Movies: stats.Movies);
                    var state = StateAfterSwap(built, incomplete);
                    return profile.Kind == SourceKind.Xtream
                        ? state
                        : state.Append(new KeyValuePair<string, string>(GuideSync.TvgUrl, stats.TvgUrl ?? ""));
                },
                CategoryCountsKey: profile.Kind == SourceKind.Xtream && !incomplete ? CategoryCountsKey : null), ct).ConfigureAwait(false);
            recorded = true;
            if (library is not null)
            {
                // The movies swap right after the channels. Nothing shows them until M4, so a failure here never fails the sync.
                try
                {
                    await library.CommitAsync(new LibraryWriter.CommitOptions(State: o =>
                    [
                        new(LibrarySync.LastSuccess(ItemKind.Movie), time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)),
                    ]), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await TryAbortLibraryAsync(library).ConfigureAwait(false);
                }

                library = null;
            }
            progress?.Report(new SyncProgress(SyncPhase.Finishing, stats.Channels, 0, null, Usable: usable.Value));
            result = built!;
        }
        catch (SourceException ex)
        {
            await TryPublishAndAbortAsync(profile, writer, client, firstSync, liveAtStart).ConfigureAwait(false);
            result = Failed(ex.Kind, ex.Message, started); // fixed text by construction: no URL, user or password
        }
        catch (SchemaTooNewException)
        {
            result = Failed(SyncErrorKind.StorageFailed, SchemaTooNewText, started);
        }
        catch (SettingsReadOnlyException)
        {
            // settings.json came from a newer Zapline: the account pairs this catalog needs can't be stored, so don't swap.
            await TryAbortAsync(writer).ConfigureAwait(false);
            result = Failed(SyncErrorKind.SettingsReadOnly, SyncResult.Describe(SyncErrorKind.SettingsReadOnly), started);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryPublishAndAbortAsync(profile, writer, client, firstSync, liveAtStart).ConfigureAwait(false);
            result = Failed(SyncErrorKind.Cancelled, SyncResult.Describe(SyncErrorKind.Cancelled), started);
        }
        catch (Exception ex)
        {
            // Never ex.Message: Sqlite, IO and HTTP messages can carry paths, URLs or credentials.
            await TryPublishAndAbortAsync(profile, writer, client, firstSync, liveAtStart).ConfigureAwait(false);
            var kind = ex switch
            {
                HttpRequestException => SyncErrorKind.Unreachable,
                TimeoutException or OperationCanceledException => SyncErrorKind.Timeout,
                JsonException => SyncErrorKind.InvalidFormat,
                Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or ObjectDisposedException => SyncErrorKind.StorageFailed,
                _ => (SyncErrorKind?)null,
            };
            result = kind is { } k
                ? Failed(k, SyncResult.Describe(k), started)
                : Failed(SyncErrorKind.InvalidFormat, SyncResult.Describe((SyncErrorKind)(-1)), started); // generic "Sync failed."
        }

        if (library is not null)
        {
            await TryAbortLibraryAsync(library).ConfigureAwait(false);
        }

        try
        {
            if (repo is not null && !recorded)
            {
                await repo.SetStateAsync(LastResult, JsonSerializer.Serialize(result, Json), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Recording the result is best effort: the caller still gets it.
        }

        if (result.Success)
        {
            CatalogSwapped?.Invoke(profile.Id);
        }

        return result;
    }

    private async Task<bool> BulkKnownUnsupportedAsync(CatalogRepository repo)
    {
        try
        {
            var value = await repo.GetStateAsync(BulkUnsupportedKey, CancellationToken.None).ConfigureAwait(false);
            return value is not null
                   && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
                   && time.GetUtcNow() - when is { } age && age >= TimeSpan.Zero && age < BulkUnsupportedMemory;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return false; // a hint only
        }
    }

    private async Task RememberBulkAsync(CatalogRepository repo, bool? unsupported)
    {
        if (unsupported is null)
        {
            return;
        }

        try
        {
            await repo.SetStateAsync(BulkUnsupportedKey,
                unsupported == true ? time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture) : "0", CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            // a hint only
        }
    }

    /// <summary>Channels per category from the last successful sync (a hint: unreadable or missing means "none").</summary>
    private async Task<IReadOnlyDictionary<string, int>?> LoadCategoryCountsAsync(CatalogRepository repo)
    {
        try
        {
            var value = await repo.GetStateAsync(CategoryCountsKey, CancellationToken.None).ConfigureAwait(false);
            return value is null ? null : JsonSerializer.Deserialize<Dictionary<string, int>>(value, Json);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>What the swap records in the same transaction: the result, and (unless a first sync came up short) the time of the last success.</summary>
    private static IEnumerable<KeyValuePair<string, string>> StateAfterSwap(SyncResult result, bool incomplete)
    {
        yield return new(LastResult, JsonSerializer.Serialize(result, Json));
        if (!incomplete)
        {
            yield return new(LastSuccess, result.FinishedAt.ToString("O", CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Saves the account pairs the source has tokenized so far (idempotent); returns how many are saved.</summary>
    private int MergeKnownCredentials(Profile profile, ISourceClient source, int alreadyMerged) =>
        MergeKnownCredentials(profile, source.CurrentStreamCredentials, alreadyMerged);

    private int MergeKnownCredentials(Profile profile, IReadOnlyList<StreamCredential>? pairs, int alreadyMerged)
    {
        if (pairs is not { Count: > 0 } || pairs.Count == alreadyMerged)
        {
            return alreadyMerged;
        }

        store.MergeStreamCredentials(profile.Id, pairs);
        return pairs.Count;
    }

    /// <summary>
    /// A first sync that failed or was cancelled leaves what it got: one last checkpoint (unless it would show less than
    /// the catalog the user already has), then the staging area goes. Never masks the original outcome.
    /// </summary>
    private async Task TryPublishAndAbortAsync(Profile profile, CatalogWriter? writer, ISourceClient? client, bool firstSync, int liveAtStart)
    {
        if (writer is not null && firstSync && !_disposed)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (client is not null)
                {
                    MergeKnownCredentials(profile, client, 0);
                }

                if (await writer.CheckpointAsync(limit.Token, Math.Max(1, liveAtStart), keepUnlisted: true).ConfigureAwait(false))
                {
                    CatalogSwapped?.Invoke(profile.Id);
                }
            }
            catch (Exception)
            {
                // best effort: the live catalog is untouched when this fails
            }
        }

        await TryAbortAsync(writer).ConfigureAwait(false);
    }

    /// <summary>Cleanup must never mask the original outcome.</summary>
    private static async Task TryAbortLibraryAsync(LibraryWriter library)
    {
        try
        {
            await library.AbortAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // cleanup never masks the outcome
        }
    }

    private static async Task TryAbortAsync(CatalogWriter? writer)
    {
        if (writer is null)
        {
            return;
        }

        try
        {
            await writer.AbortAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Leftover staging tables are dropped by the next BeginAsync.
        }
    }

    private SyncResult Failed(SyncErrorKind kind, string message, long started) =>
        new(false, 0, 0, 0, 0, time.GetElapsedTime(started), time.GetUtcNow(), kind, message);
}

/// <summary>Test and tuning hooks for <see cref="SyncService"/>; the defaults are the shipping behaviour.</summary>
public sealed record SyncServiceOptions(
    CheckpointPolicy? Checkpoints = null,
    XtreamTimeouts? XtreamTimeouts = null,
    XtreamSyncOptions? Xtream = null,
    EpgTimeouts? Epg = null);

internal sealed class UsableFlag
{
    private volatile bool _value;

    public bool Value
    {
        get => _value;
        set => _value = value;
    }
}

/// <summary>
/// Stamps every report with whether a partial catalog is already live. One lock covers "remember and forward", so the
/// re-announcement at a checkpoint can never overtake (and so replace) a newer report from the source.
/// </summary>
internal sealed class UsableProgress(IProgress<SyncProgress> inner, UsableFlag usable) : IProgress<SyncProgress>
{
    private readonly object _gate = new();
    private SyncProgress? _last;

    public void Report(SyncProgress value)
    {
        lock (_gate)
        {
            _last = value;
            inner.Report(usable.Value && !value.Usable ? value with { Usable = true } : value);
        }
    }

    /// <summary>A partial catalog is live now: say so with the latest report (so the chip keeps its "n of m").</summary>
    public void MarkUsable(Func<SyncProgress> fallback)
    {
        lock (_gate)
        {
            usable.Value = true;
            inner.Report((_last ?? fallback()) with { Usable = true });
        }
    }
}
