using Microsoft.Data.Sqlite;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Search;
using Zapline.Core.Sources;

namespace Zapline.Core.Storage;

/// <summary>
/// Spec §4.5 atomic catalog refresh. <see cref="BeginAsync"/> creates empty staging tables; items are buffered and
/// committed to staging in batches (default 5k rows, one transaction and one prepared statement per batch, through
/// the single writer, so user-data writes interleave between batches). <see cref="CommitAsync"/> swaps staging into
/// place in one short transaction and checkpoints the WAL. Readers never see staging.
/// <para>
/// Channels may arrive in any order: staging is keyed by <see cref="ChannelRecord.Sort"/>, a duplicate stream keeps the
/// copy with the lowest key, and the published tables (checkpoint and final swap) are always written in sort order with
/// the channels that have no provider number numbered by rank. The result is identical whatever the arrival order.
/// </para>
/// </summary>
public sealed class CatalogWriter(ProfileDatabase db, int batchSize = 5000) : ISyncSink
{
    /// <summary>The swap's tail: the failed categories to carry over from the live catalog, and what to record atomically with the swap.</summary>
    public sealed record CommitOptions(
        IReadOnlyCollection<string>? FailedCategories = null,
        bool CategoryListIncomplete = false,
        Func<CommitOutcome, IEnumerable<KeyValuePair<string, string>>>? State = null,
        string? CategoryCountsKey = null);

    /// <param name="KeptCategories">Categories carried over from the live catalog (their old rows are in the new one).</param>
    /// <param name="NotLoadedCategories">Categories that were not received and have no complete old copy: left not loaded.</param>
    /// <param name="Channels">Channels in the catalog now live (what was fetched plus what was kept).</param>
    /// <param name="Categories">Categories in it.</param>
    public readonly record struct CommitOutcome(int KeptCategories, int NotLoadedCategories, int Channels = 0, int Categories = 0);

    private readonly List<CategoryRecord> _categories = [];
    private readonly List<ChannelRecord> _channels = [];
    private readonly List<string> _loaded = [];

    public int ChannelsWritten { get; private set; }

    /// <summary>
    /// What is staged plus what is still buffered. The buffer may hold copies of channels already staged (a duplicate
    /// replaces its twin), so this can run a few hundred above the truth until the next flush; the staged count is exact.
    /// </summary>
    public int ChannelsEstimate => ChannelsWritten + _channels.Count;

    /// <summary>Channels in the catalog that is live right now.</summary>
    public Task<int> CountLiveChannelsAsync(CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM channels WHERE is_separator = 0";
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }, ct);

    public int CategoriesWritten { get; private set; }

    public Task BeginAsync(CancellationToken ct) => db.WriteAsync(conn => ProfileDatabase.Execute(conn,
        "DROP TABLE IF EXISTS channels_staging; DROP TABLE IF EXISTS categories_staging;\n"
        + Migrations.CategoriesTableSql("categories_staging") + ";\n"
        + Migrations.ChannelsTableSql("channels_staging") + ";"), ct);

    public async ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct)
    {
        _categories.Add(category);
        if (_categories.Count >= batchSize)
        {
            await FlushCategoriesAsync(ct).ConfigureAwait(false);
        }
    }

    public ValueTask MarkCategoryLoadedAsync(string key, CancellationToken ct)
    {
        _loaded.Add(key);
        return ValueTask.CompletedTask;
    }

    public async ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct)
    {
        _channels.Add(channel);
        if (_channels.Count >= batchSize)
        {
            await FlushChannelsAsync(ct).ConfigureAwait(false);
        }
    }

    public Task<CommitOutcome> CommitAsync(CancellationToken ct) => CommitAsync(new CommitOptions(), ct);

    public async Task<CommitOutcome> CommitAsync(CommitOptions options, CancellationToken ct)
    {
        await FlushCategoriesAsync(ct).ConfigureAwait(false);
        await FlushChannelsAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // The swap itself is not cancellable: once started it must finish or roll back as a unit.
        var outcome = await db.WriteAsync(conn =>
        {
            CommitOutcome result;
            using (var tx = conn.BeginTransaction())
            {
                // Everything is loaded now, except what the source could not fetch: that is filled from the catalog that
                // is live (never presented as an empty category), or stays not loaded.
                ProfileDatabase.Execute(conn, "UPDATE categories_staging SET loaded = 1", tx);
                var kept = LiveKeeper.Run(conn, tx, "categories_staging", "channels_staging", "categories", "channels",
                    options.FailedCategories ?? [], options.CategoryListIncomplete);

                // The final pass: rewrite the channels in sort order (so row ids and numbers do not depend on arrival order).
                ProfileDatabase.Execute(conn,
                    "DROP TABLE IF EXISTS channels_sorted;\n"
                    + Migrations.ChannelsTableSql("channels_sorted") + ";\n"
                    + CopyOrdered("channels_staging", "channels_sorted") + ";\n"
                    + "DROP TABLE channels_staging;\n"
                    + "DROP TABLE IF EXISTS channels;\n"
                    + "ALTER TABLE channels_sorted RENAME TO channels;\n"
                    + "INSERT OR IGNORE INTO categories_staging(kind, key, name, sort, loaded)\n"
                    + "  SELECT kind, key, name, sort, loaded FROM categories WHERE kind <> 'live';\n"
                    + "DROP TABLE IF EXISTS categories;\n"
                    + "ALTER TABLE categories_staging RENAME TO categories;\n"
                    + Migrations.ChannelIndexesSql, tx);

                result = new CommitOutcome(kept.Kept, kept.NotLoaded, Count(conn, tx, "channels", "WHERE is_separator = 0"), Count(conn, tx, "categories", "WHERE kind = 'live'"));

                // Recorded in the same transaction as the swap: a catalog is never live without its sync state.
                if (options.CategoryCountsKey is { } countsKey)
                {
                    WriteState(conn, tx, countsKey, CategoryCounts(conn, tx));
                }

                foreach (var (name, value) in options.State?.Invoke(result) ?? [])
                {
                    WriteState(conn, tx, name, value);
                }

                WriteState(conn, tx, SearchKeys.Generation(ItemKind.Live), SearchKeys.NewGeneration());
                tx.Commit();
            }

            ProfileDatabase.Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
            return result;
        }, CancellationToken.None).ConfigureAwait(false);
        await RecomputeMapQuietlyAsync(db).ConfigureAwait(false);
        return outcome;
    }

    private static int Count(SqliteConnection conn, SqliteTransaction tx, string table, string where = "")
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(*) FROM {table} {where}";
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static void WriteState(SqliteConnection conn, SqliteTransaction tx, string name, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO sync_state(name, value) VALUES($n, $v) ON CONFLICT(name) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    private static string CategoryCounts(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT category_key, COUNT(*) FROM channels GROUP BY category_key";
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(0)] = r.GetInt32(1);
        }

        return System.Text.Json.JsonSerializer.Serialize(map);
    }

    /// <summary>Rows in sort order; a channel without a provider number (0 in staging) gets its rank in that order.</summary>
    private static string CopyOrdered(string from, string to) => $"""
        INSERT INTO {to}(key, category_key, number, name, search_name, logo, stream_url_or_id, epg_id, ua, referrer, sort, is_separator)
        SELECT key, category_key, CASE WHEN number > 0 THEN number ELSE ROW_NUMBER() OVER (ORDER BY sort) END,
               name, search_name, logo, stream_url_or_id, epg_id, ua, referrer, sort, is_separator
        FROM {from} ORDER BY sort
        """;

    /// <summary>
    /// Publishes what has been staged so far as the live catalog and keeps staging for the rest. Used while a slow first
    /// sync is still running so the user can already browse a partial list. Copies (rather than renames) staging, in one
    /// short transaction; user data (favorites, history, hidden categories) lives in other tables keyed by item key, so
    /// it is untouched. The final <see cref="CommitAsync(CancellationToken)"/> still swaps in the complete catalog.
    /// <para>
    /// A checkpoint never makes the visible catalog smaller than it was: channels whose category the source has not
    /// delivered yet are published as "Other (x)" (the real name arrives with the category list), and categories that
    /// are still loading (and, while the category list is incomplete, those not listed yet) keep the rows the live
    /// catalog had for them (a restarted first sync).
    /// Channel numbers can shift between checkpoints (those without a provider number are numbered by rank): acceptable
    /// for a catalog that is still arriving, and settled by the final swap.
    /// </para>
    /// </summary>
    /// <param name="minChannels">Do nothing (return false) when fewer channels than this are staged.</param>
    /// <param name="keepUnlisted">The source's category list is not complete (yet): the live catalog's categories that
    /// staging does not have are carried over too.</param>
    public async Task<bool> CheckpointAsync(CancellationToken ct, int minChannels = 0, bool keepUnlisted = false)
    {
        await FlushCategoriesAsync(ct).ConfigureAwait(false);
        await FlushChannelsAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (ChannelsWritten < minChannels)
        {
            return false;
        }

        await db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            ProfileDatabase.Execute(conn,
                "DROP TABLE IF EXISTS channels_prev; DROP TABLE IF EXISTS categories_prev;\n"
                + "ALTER TABLE channels RENAME TO channels_prev;\nALTER TABLE categories RENAME TO categories_prev;\n"
                + Migrations.ChannelsTableSql("channels") + ";\n"
                + CopyOrdered("channels_staging", "channels") + ";\n"
                + Migrations.CategoriesTableSql("categories") + ";\n"
                + "INSERT INTO categories SELECT * FROM categories_staging;\n"
                + OrphanCategoriesSql, tx);
            LiveKeeper.Run(conn, tx, "categories", "channels", "categories_prev", "channels_prev", [], restoreMissing: keepUnlisted,
                failedSql: "SELECT key FROM categories_staging WHERE kind = 'live' AND loaded = 0");
            ProfileDatabase.Execute(conn,
                "INSERT OR IGNORE INTO categories(kind, key, name, sort, loaded)\n"
                + "  SELECT kind, key, name, sort, loaded FROM categories_prev WHERE kind <> 'live';\n"
                + "DROP TABLE channels_prev; DROP TABLE categories_prev;\n" + Migrations.ChannelIndexesSql, tx);
            WriteState(conn, tx, SearchKeys.Generation(ItemKind.Live), SearchKeys.NewGeneration());
            tx.Commit();
        }, CancellationToken.None).ConfigureAwait(false);
        await RecomputeMapQuietlyAsync(db).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The swap is already committed: a failing guide-map recompute must not turn it into a failed sync. The map stays as it
    /// was (stale, never partial) until the next swap; the failure goes to the app's error log.
    /// </summary>
    private static async Task RecomputeMapQuietlyAsync(ProfileDatabase db)
    {
        try
        {
            await EpgMap.RecomputeAsync(db, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            BackgroundFailures.Report("Guide channel matching after a catalog swap", ex);
        }
    }

    /// <summary>
    /// Channels whose category the source has not announced (Xtream: ids missing from the category list) are filed under
    /// "Other (id)" / "Uncategorized", as the source itself does at the end, so a checkpoint never hides them.
    /// </summary>
    private static readonly string OrphanCategoriesSql = $"""
        INSERT OR IGNORE INTO categories(kind, key, name, sort, loaded)
        SELECT 'live', o.category_key,
               CASE WHEN o.category_key = '{Sources.Xtream.XtreamSourceClient.UncategorizedKey}' THEN 'Uncategorized' ELSE 'Other (' || o.category_key || ')' END,
               (SELECT COALESCE(MAX(sort), -1) + 1 FROM categories) + ROW_NUMBER() OVER (ORDER BY o.first_sort, o.category_key) - 1,
               1
        FROM (SELECT category_key, MIN(sort) AS first_sort FROM channels_staging
              WHERE category_key NOT IN (SELECT key FROM categories_staging WHERE kind = 'live') GROUP BY category_key) o
        """;

    public Task AbortAsync()
    {
        _categories.Clear();
        _channels.Clear();
        _loaded.Clear();
        return db.WriteAsync(conn => ProfileDatabase.Execute(conn,
            "DROP TABLE IF EXISTS channels_staging; DROP TABLE IF EXISTS categories_staging;"), CancellationToken.None);
    }

    private async Task FlushCategoriesAsync(CancellationToken ct)
    {
        if (_categories.Count == 0 && _loaded.Count == 0)
        {
            return;
        }

        var batch = _categories.ToArray();
        var loaded = _loaded.ToArray();
        _categories.Clear();
        _loaded.Clear();
        var inserted = await db.WriteAsync(conn =>
        {
            var count = 0;
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO categories_staging(kind, key, name, sort, loaded) VALUES('live', $key, $name, $sort, $loaded)";
            var key = cmd.Parameters.Add("$key", SqliteType.Text);
            var name = cmd.Parameters.Add("$name", SqliteType.Text);
            var sort = cmd.Parameters.Add("$sort", SqliteType.Integer);
            var isLoaded = cmd.Parameters.Add("$loaded", SqliteType.Integer);
            cmd.Prepare();
            foreach (var c in batch)
            {
                key.Value = c.Key;
                name.Value = c.Name;
                sort.Value = c.Sort;
                isLoaded.Value = c.Loaded ? 1 : 0;
                count += cmd.ExecuteNonQuery();
            }

            if (loaded.Length > 0)
            {
                using var mark = conn.CreateCommand();
                mark.Transaction = tx;
                mark.CommandText = "UPDATE categories_staging SET loaded = 1 WHERE kind='live' AND key = $key";
                var markKey = mark.Parameters.Add("$key", SqliteType.Text);
                foreach (var k in loaded)
                {
                    markKey.Value = k;
                    mark.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return count;
        }, ct).ConfigureAwait(false);
        CategoriesWritten += inserted;
    }

    private async Task FlushChannelsAsync(CancellationToken ct)
    {
        if (_channels.Count == 0)
        {
            return;
        }

        var batch = _channels.ToArray();
        _channels.Clear();
        ChannelsWritten = await db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO channels_staging(key, category_key, number, name, search_name, logo, stream_url_or_id, epg_id, ua, referrer, sort, is_separator)
                VALUES($key, $cat, $num, $name, $search, $logo, $stream, $epg, $ua, $ref, $sort, $sep)
                ON CONFLICT(key) DO UPDATE SET category_key = excluded.category_key, number = excluded.number,
                    name = excluded.name, search_name = excluded.search_name, logo = excluded.logo,
                    stream_url_or_id = excluded.stream_url_or_id, epg_id = excluded.epg_id, ua = excluded.ua,
                    referrer = excluded.referrer, sort = excluded.sort,
                    is_separator = excluded.is_separator
                WHERE excluded.sort < channels_staging.sort
                """;
            var p = new[] { "$key", "$cat", "$num", "$name", "$search", "$logo", "$stream", "$epg", "$ua", "$ref", "$sort", "$sep" }
                .Select(n => cmd.Parameters.Add(n, n is "$num" or "$sort" or "$sep" ? SqliteType.Integer : SqliteType.Text))
                .ToArray();
            cmd.Prepare();
            foreach (var c in batch)
            {
                p[0].Value = c.Key;
                p[1].Value = c.CategoryKey;
                p[2].Value = c.Number is > 0 ? c.Number : 0; // 0: numbered by rank when published
                p[3].Value = c.Name;
                p[4].Value = TextFold.Fold(c.Name);
                p[5].Value = (object?)c.Logo ?? DBNull.Value;
                p[6].Value = c.Stream;
                p[7].Value = (object?)c.EpgId ?? DBNull.Value;
                p[8].Value = (object?)c.UserAgent ?? DBNull.Value;
                p[9].Value = (object?)c.Referrer ?? DBNull.Value;
                p[10].Value = c.Sort;
                p[11].Value = ChannelNames.IsSeparator(c.Name) ? 1 : 0;
                cmd.ExecuteNonQuery();
            }

            // An upsert reports a change for a replaced duplicate too, so the number of channels is read back.
            using var total = conn.CreateCommand();
            total.Transaction = tx;
            total.CommandText = "SELECT COUNT(*) FROM channels_staging";
            var written = Convert.ToInt32(total.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            tx.Commit();
            return written;
        }, ct).ConfigureAwait(false);
    }
}
