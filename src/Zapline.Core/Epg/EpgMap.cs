using Microsoft.Data.Sqlite;
using Zapline.Core.Storage;

namespace Zapline.Core.Epg;

/// <summary>
/// Spec §4.4/§4.5: <c>channel_epg_map</c>, rebuilt after every catalog and guide swap. Review I5: matching runs on a
/// pooled reader, the result is staged in 500-row write batches, and only a short final transaction publishes it, so
/// a favorite or channel setting never waits behind a whole recompute on the single writer.
/// </summary>
public static class EpgMap
{
    private const int BatchSize = 500;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProfileDatabase, SemaphoreSlim> Locks = new();

    /// <summary>
    /// Rebuilds the map from the committed tables and returns the number of mapped channels. <paramref name="publish"/>
    /// runs inside the publishing transaction (with that count), e.g. to record sync state together with the map.
    /// One recompute per database at a time, so a later swap's recompute always reads the later state.
    /// </summary>
    public static async Task<int> RecomputeAsync(ProfileDatabase db, Action<SqliteConnection, SqliteTransaction, int>? publish,
        CancellationToken ct)
    {
        var gate = Locks.GetValue(db, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var matches = await db.ReadAsync(conn => Compute(conn, null), ct).ConfigureAwait(false);
            await db.WriteAsync(conn => ProfileDatabase.Execute(conn,
                "DROP TABLE IF EXISTS temp.epg_map_staging; CREATE TEMP TABLE epg_map_staging(channel_key TEXT PRIMARY KEY, xmltv_id TEXT NOT NULL)"),
                ct).ConfigureAwait(false);
            for (var i = 0; i < matches.Count; i += BatchSize)
            {
                var batch = matches.GetRange(i, Math.Min(BatchSize, matches.Count - i));
                await db.WriteAsync(conn =>
                {
                    using var tx = conn.BeginTransaction();
                    using var insert = conn.CreateCommand();
                    insert.Transaction = tx;
                    insert.CommandText = "INSERT OR REPLACE INTO temp.epg_map_staging(channel_key, xmltv_id) VALUES($k, $x)";
                    var k = insert.Parameters.Add("$k", SqliteType.Text);
                    var x = insert.Parameters.Add("$x", SqliteType.Text);
                    foreach (var (key, id) in batch)
                    {
                        k.Value = key;
                        x.Value = id;
                        insert.ExecuteNonQuery();
                    }

                    tx.Commit();
                }, ct).ConfigureAwait(false);
            }

            // Publishing is not cancellable: the staged rows go live as one short transaction (INSERT … SELECT, no matching).
            return await db.WriteAsync(conn =>
            {
                using var tx = conn.BeginTransaction();
                ProfileDatabase.Execute(conn, """
                    DELETE FROM channel_epg_map;
                    INSERT INTO channel_epg_map(channel_key, xmltv_id)
                      SELECT s.channel_key, s.xmltv_id FROM temp.epg_map_staging s
                      WHERE EXISTS (SELECT 1 FROM channels c WHERE c.key = s.channel_key);
                    -- A pick made after this recompute read its snapshot is re-applied here (the overrides table is tiny). "No guide"
                    -- rows and the rows put back below are removed first; an id missing from the guide keeps the automatic row (D9).
                    DELETE FROM channel_epg_map WHERE channel_key IN (
                      SELECT o.channel_key FROM epg_overrides o
                      WHERE o.xmltv_id IS NULL OR EXISTS (SELECT 1 FROM epg_channels e WHERE e.xmltv_id = o.xmltv_id));
                    INSERT INTO channel_epg_map(channel_key, xmltv_id)
                      SELECT o.channel_key, o.xmltv_id FROM epg_overrides o
                      WHERE o.xmltv_id IS NOT NULL
                        AND EXISTS (SELECT 1 FROM epg_channels e WHERE e.xmltv_id = o.xmltv_id)
                        AND EXISTS (SELECT 1 FROM channels c WHERE c.key = o.channel_key);
                    DROP TABLE temp.epg_map_staging;
                    """, tx);
                using var countCmd = new SqliteCommand("SELECT COUNT(*) FROM channel_epg_map", conn, tx);
                var count = (int)(long)countCmd.ExecuteScalar()!;
                publish?.Invoke(conn, tx, count);
                tx.Commit();
                return count;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The (channel key, guide id) pairs for the tables visible to <paramref name="tx"/>; no writes.</summary>
    public static List<(string Key, string Id)> Compute(SqliteConnection conn, SqliteTransaction? tx)
    {
        if (tx is not null)
        {
            return ComputeIn(conn, tx);
        }

        // One read transaction: all three SELECTs see one snapshot, even if a swap commits in between.
        using var snapshot = conn.BeginTransaction();
        return ComputeIn(conn, snapshot);
    }

    private static List<(string Key, string Id)> ComputeIn(SqliteConnection conn, SqliteTransaction tx)
    {
        var matches = new List<(string Key, string Id)>();
        var matcher = new EpgMatcher();
        foreach (var row in Rows(conn, tx, "SELECT xmltv_id FROM epg_channels"))
        {
            matcher.AddChannel(row[0]!);
        }

        if (matcher.IsEmpty)
        {
            return matches; // no guide yet: nothing to match (and no cost for catalog swaps)
        }

        foreach (var row in Rows(conn, tx,
                     "SELECT n.normalized_name, n.xmltv_id, c.programme_count FROM epg_channel_names n JOIN epg_channels c ON c.xmltv_id = n.xmltv_id"))
        {
            matcher.AddName(row[0]!, row[1]!, int.Parse(row[2]!, System.Globalization.CultureInfo.InvariantCulture));
        }

        foreach (var row in Rows(conn, tx, "SELECT key, epg_id, name FROM channels WHERE is_separator = 0"))
        {
            if (matcher.Match(row[1], row[2]!) is { } id)
            {
                matches.Add((row[0]!, id));
            }
        }

        // Task 12: manual choices win. A null id removes the channel ("No guide"); an id the guide no longer has is
        // ignored, so the automatic match stays until it returns (D9).
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Rows(conn, tx, "SELECT xmltv_id FROM epg_channels"))
        {
            known.Add(row[0]!);
        }

        var overrides = Rows(conn, tx, "SELECT channel_key, xmltv_id FROM epg_overrides").ToList();
        if (overrides.Count > 0)
        {
            var byKey = matches.ToDictionary(m => m.Key, m => m.Id, StringComparer.Ordinal);
            foreach (var row in overrides)
            {
                if (row[1] is null)
                {
                    byKey.Remove(row[0]!);
                }
                else if (known.Contains(row[1]!))
                {
                    byKey[row[0]!] = row[1]!;
                }
            }

            matches = byKey.Select(kv => (kv.Key, kv.Value)).ToList();
        }

        return matches;
    }

    /// <summary>The catalog's guide ids (case-insensitive) and every name key, read off the UI thread.</summary>
    public static Task<EpgAcceptSet> LoadAcceptSetAsync(ProfileDatabase db, CancellationToken ct) => db.ReadAsync(conn =>
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var row in Rows(conn, null, "SELECT epg_id, name FROM channels WHERE is_separator = 0"))
        {
            count++;
            if (!string.IsNullOrWhiteSpace(row[0]))
            {
                ids.Add(row[0]!.Trim());
            }

            foreach (var key in EpgNames.Keys(row[1]))
            {
                keys.Add(key);
            }
        }

        foreach (var row in Rows(conn, null, "SELECT xmltv_id FROM epg_overrides WHERE xmltv_id IS NOT NULL"))
        {
            ids.Add(row[0]!);
        }

        return new EpgAcceptSet(ids, keys) { CatalogChannels = count };
    }, ct);

    private static IEnumerable<string?[]> Rows(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new string?[r.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
            }

            yield return row;
        }
    }
}
