using Microsoft.Data.Sqlite;

namespace Zapline.Core.Storage;

/// <summary>What <see cref="LiveKeeper"/> carried over from the live catalog.</summary>
/// <param name="Kept">Categories whose old rows were carried over and that still count as loaded (their old catalog was complete).</param>
/// <param name="NotLoaded">Failed categories that end up not loaded (nothing, or only an old partial copy, to show for them).</param>
internal readonly record struct KeepOutcome(int Kept, int NotLoaded);

/// <summary>
/// Carries categories (and their channels) over from the catalog that is live now into the one being built, so a sync
/// that could not fetch everything never makes the catalog smaller than what the user already has: a category that
/// failed, a category list that broke off, and the categories a restarted first sync has not reached yet.
/// <para>
/// Carried-over rows are ordered after the category's new rows (sort key base + category order x 1M + 500k + rank) and
/// keep their old numbers, so after a partial refresh a few channel numbers can repeat or shift; the next complete sync
/// renumbers everything.
/// </para>
/// </summary>
internal static class LiveKeeper
{
    private const long PerCategoryBase = 1_000_000_000L;
    private const long PerCategoryStride = 1_000_000L;

    /// <param name="targetCategories">Table being built (staging, or the published copy at a checkpoint).</param>
    /// <param name="targetChannels">Its channels.</param>
    /// <param name="oldCategories">The live tables to take from.</param>
    /// <param name="oldChannels">Its channels.</param>
    /// <param name="failed">Categories that must be filled from the old rows (and are not loaded now).</param>
    /// <param name="failedSql">Or a query for their keys (a checkpoint: every category still loading in staging).</param>
    /// <param name="restoreMissing">Also bring over every old category the target does not have at all (the category list
    /// broke off, or has not been fully received yet), and give the target's "Other (x)" stand-ins their real names back.</param>
    public static KeepOutcome Run(SqliteConnection conn, SqliteTransaction tx, string targetCategories, string targetChannels,
        string oldCategories, string oldChannels, IReadOnlyCollection<string> failed, bool restoreMissing,
        string? failedSql = null)
    {
        if (failed.Count == 0 && !restoreMissing && failedSql is null)
        {
            return new KeepOutcome(0, 0);
        }

        ProfileDatabase.Execute(conn, "DROP TABLE IF EXISTS temp.keep_keys; CREATE TEMP TABLE keep_keys(key TEXT PRIMARY KEY, failed INTEGER NOT NULL)", tx);
        try
        {
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = "INSERT OR IGNORE INTO temp.keep_keys(key, failed) VALUES($k, 1)";
                var key = insert.Parameters.Add("$k", SqliteType.Text);
                foreach (var k in failed)
                {
                    key.Value = k;
                    insert.ExecuteNonQuery();
                }
            }

            if (failedSql is not null)
            {
                Exec(conn, tx, $"INSERT OR IGNORE INTO temp.keep_keys(key, failed) SELECT key, 1 FROM ({failedSql})");
            }

            var offset = ScalarLong(conn, tx, $"SELECT COALESCE(MAX(sort), -1) + 1 FROM {targetCategories} WHERE kind = 'live'");
            if (restoreMissing)
            {
                // The target's own stand-in categories ("Other (x)": channels whose category never arrived) get their real name back.
                Exec(conn, tx, $"""
                    UPDATE {targetCategories}
                    SET name = (SELECT o.name FROM {oldCategories} o WHERE o.kind = 'live' AND o.key = {targetCategories}.key),
                        sort = $offset + (SELECT o.sort FROM {oldCategories} o WHERE o.kind = 'live' AND o.key = {targetCategories}.key)
                    WHERE kind = 'live' AND name = 'Other (' || key || ')'
                      AND EXISTS (SELECT 1 FROM {oldCategories} o WHERE o.kind = 'live' AND o.key = {targetCategories}.key AND o.name <> {targetCategories}.name)
                    """, ("$offset", offset));
                Exec(conn, tx, $"""
                    INSERT OR IGNORE INTO temp.keep_keys(key, failed)
                    SELECT o.key, 0 FROM {oldCategories} o
                    WHERE o.kind = 'live' AND NOT EXISTS (SELECT 1 FROM {targetCategories} t WHERE t.kind = 'live' AND t.key = o.key)
                    """);
            }

            // Categories the target lacks: back in, as they were.
            Exec(conn, tx, $"""
                INSERT OR IGNORE INTO {targetCategories}(kind, key, name, sort, loaded)
                SELECT 'live', o.key, o.name, $offset + o.sort, o.loaded
                FROM {oldCategories} o JOIN temp.keep_keys k ON k.key = o.key
                WHERE o.kind = 'live'
                """, ("$offset", offset));

            // Their rows, after whatever the target already has for the category (INSERT OR IGNORE: a channel that did arrive wins).
            Exec(conn, tx, $"""
                INSERT OR IGNORE INTO {targetChannels}(key, category_key, number, name, search_name, logo, stream_url_or_id, epg_id, ua, referrer, sort, is_separator)
                SELECT ch.key, ch.category_key, ch.number, ch.name, ch.search_name, ch.logo, ch.stream_url_or_id, ch.epg_id, ch.ua, ch.referrer,
                       {PerCategoryBase} + t.sort * {PerCategoryStride} + 500000
                       + ROW_NUMBER() OVER (PARTITION BY ch.category_key ORDER BY ch.sort), ch.is_separator
                FROM {oldChannels} ch
                JOIN temp.keep_keys k ON k.key = ch.category_key
                JOIN {targetCategories} t ON t.kind = 'live' AND t.key = ch.category_key
                """);

            // A failed category is as loaded as the copy it was filled from (a complete old catalog: loaded; an old partial one: not).
            // One with no old copy at all stays as it is: not loaded.
            Exec(conn, tx, $"""
                UPDATE {targetCategories}
                SET loaded = COALESCE((SELECT o.loaded FROM {oldCategories} o WHERE o.kind = 'live' AND o.key = {targetCategories}.key), 0)
                WHERE kind = 'live' AND key IN (SELECT key FROM temp.keep_keys WHERE failed = 1)
                """);

            var kept = (int)ScalarLong(conn, tx, $"""
                SELECT COUNT(*) FROM {targetCategories} t JOIN temp.keep_keys k ON k.key = t.key
                WHERE t.kind = 'live' AND t.loaded = 1
                """);
            var notLoaded = (int)ScalarLong(conn, tx, $"""
                SELECT COUNT(*) FROM {targetCategories} t JOIN temp.keep_keys k ON k.key = t.key
                WHERE t.kind = 'live' AND k.failed = 1 AND t.loaded = 0
                """);
            return new KeepOutcome(kept, notLoaded);
        }
        finally
        {
            ProfileDatabase.Execute(conn, "DROP TABLE IF EXISTS temp.keep_keys", tx);
        }
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql, params (string Name, long Value)[] args)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        cmd.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
