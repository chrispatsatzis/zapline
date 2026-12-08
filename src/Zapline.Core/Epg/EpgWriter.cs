using Microsoft.Data.Sqlite;
using Zapline.Core.Storage;

namespace Zapline.Core.Epg;

/// <summary>
/// Spec §4.5 for the guide: staging tables filled in batches on the single writer, then one short swap transaction
/// (rename live to <c>programmes_old</c>, rename staging), then the old table dropped in its own write, then
/// <c>channel_epg_map</c> rebuilt by <see cref="EpgMap.RecomputeAsync"/> (state recorded with the map), then a WAL
/// checkpoint. Readers keep seeing the old guide until the swap commits. Never touches the catalog tables.
/// The guide swap and the map publish are two commits, on purpose: matching a whole guide inside the swap transaction would
/// hold the single writer for seconds. In between, readers see the new guide with the previous map; the map is recomputed
/// right after and a crash in between is repaired by the next catalog or guide swap, which recomputes it again.
/// </summary>
public sealed class EpgWriter(ProfileDatabase db, int batchSize = 5000)
{
    /// <param name="KeepUnseen">The file was cut short: keep the previous programmes of guide channels this import has none for.</param>
    /// <param name="KeepFrom">Unix seconds: kept programmes must end after this (retention).</param>
    public sealed record CommitOptions(bool KeepUnseen = false, long KeepFrom = 0,
        Func<Outcome, IEnumerable<KeyValuePair<string, string>>>? State = null);

    public readonly record struct Outcome(int Programmes, int Channels, int MatchedChannels, int KeptChannels);

    private readonly List<XmltvChannel> _channels = [];
    private readonly List<XmltvProgramme> _programmes = [];
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

    /// <summary>Programmes stored in staging so far (duplicates of one channel + start collapse).</summary>
    public int ProgrammesWritten { get; private set; }

    public int ProgrammesBuffered => _programmes.Count;

    public async Task BeginAsync(CancellationToken ct)
    {
        // A programmes_old left by a crash between the swap and its drop: dropping a big table is a long write, so it
        // gets a write of its own here instead of lengthening the swap transaction.
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "DROP TABLE IF EXISTS programmes_old"), ct).ConfigureAwait(false);
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn,
            DropStaging
            + Migrations.EpgChannelsTableSql("epg_channels_staging") + ";\n"
            + Migrations.EpgChannelNamesTableSql("epg_channel_names_staging") + ";\n"
            + Migrations.ProgrammesTableSql("programmes_staging")), ct).ConfigureAwait(false);
    }

    public async ValueTask AddChannelAsync(XmltvChannel channel, CancellationToken ct)
    {
        _channels.Add(channel);
        if (_channels.Count >= batchSize)
        {
            await FlushChannelsAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask AddProgrammeAsync(XmltvProgramme programme, CancellationToken ct)
    {
        _programmes.Add(programme);
        if (_programmes.Count >= batchSize)
        {
            await FlushProgrammesAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<Outcome> CommitAsync(CommitOptions options, CancellationToken ct)
    {
        await FlushChannelsAsync(ct).ConfigureAwait(false);
        await FlushProgrammesAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Counts and the copy of the previous programmes of channels a cut file never reached (can be millions of rows) go
        // into staging in a write of their own, so the swap below holds the single writer only for the renames (review M2).
        // A crash or cancel in between leaves staging behind; the next import drops it.
        var kept = await db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            WriteCounts(conn, tx);
            var keptChannels = 0;
            if (options.KeepUnseen)
            {
                using var keep = conn.CreateCommand();
                keep.Transaction = tx;
                keep.CommandText = KeepUnseenSql;
                keep.Parameters.AddWithValue("$from", options.KeepFrom);
                keep.ExecuteNonQuery();
                keptChannels = (int)Scalar(conn, tx, "SELECT COUNT(*) FROM temp.epg_keep");
                ProfileDatabase.Execute(conn, "DROP TABLE temp.epg_keep", tx);
            }

            tx.Commit();
            return keptChannels;
        }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // The swap is not cancellable: once started it must finish or roll back as a unit. It only renames tables;
        // the old programmes table is dropped afterwards in its own write, and the map is rebuilt in batches (review I5).
        var (programmes, channels) = await db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            ProfileDatabase.Execute(conn, """
                DROP TABLE IF EXISTS programmes_old;
                ALTER TABLE programmes RENAME TO programmes_old; ALTER TABLE programmes_staging RENAME TO programmes;
                DROP TABLE epg_channels; ALTER TABLE epg_channels_staging RENAME TO epg_channels;
                DROP TABLE epg_channel_names; ALTER TABLE epg_channel_names_staging RENAME TO epg_channel_names;
                """, tx);
            var counts = ((int)Scalar(conn, tx, "SELECT COUNT(*) FROM programmes"), (int)Scalar(conn, tx, "SELECT COUNT(*) FROM epg_channels"));
            tx.Commit();
            return counts;
        }, CancellationToken.None).ConfigureAwait(false);

        // Dropping a big table is a long write of its own: other writes can run before it.
        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "DROP TABLE IF EXISTS programmes_old"), CancellationToken.None)
            .ConfigureAwait(false);
        await GiveBackFreePagesAsync().ConfigureAwait(false);

        var outcome = default(Outcome);
        await EpgMap.RecomputeAsync(db, (conn, tx, matched) =>
        {
            outcome = new Outcome(programmes, channels, matched, kept);
            foreach (var (name, value) in options.State?.Invoke(outcome) ?? [])
            {
                CatalogWriter.WriteState(conn, tx, name, value); // recorded together with the map that matches this guide
            }
        }, CancellationToken.None).ConfigureAwait(false);

        await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);"), CancellationToken.None)
            .ConfigureAwait(false);
        return outcome;
    }

    /// <summary>
    /// Review M4: the dropped guide's pages go back to the file, in short writes, but only for a database that was created with
    /// <c>auto_vacuum = INCREMENTAL</c>. Zapline never runs a full VACUUM on a user's database by itself.
    /// </summary>
    private async Task GiveBackFreePagesAsync()
    {
        if (await db.ReadAsync(conn => Pragma(conn, "auto_vacuum")).ConfigureAwait(false) != 2)
        {
            return;
        }

        for (var round = 0; round < 1000 && await db.ReadAsync(conn => Pragma(conn, "freelist_count")).ConfigureAwait(false) > 0; round++)
        {
            await db.WriteAsync(conn => ProfileDatabase.Execute(conn, "PRAGMA incremental_vacuum(4000)"), CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private static long Pragma(SqliteConnection conn, string name)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA " + name;
        return (long)cmd.ExecuteScalar()!;
    }

    public Task AbortAsync()
    {
        _channels.Clear();
        _programmes.Clear();
        _counts.Clear();
        return db.WriteAsync(conn => ProfileDatabase.Execute(conn, DropStaging), CancellationToken.None);
    }

    private const string DropStaging =
        "DROP TABLE IF EXISTS epg_channels_staging; DROP TABLE IF EXISTS epg_channel_names_staging; DROP TABLE IF EXISTS programmes_staging;\n";

    private const string KeepUnseenSql = """
        CREATE TEMP TABLE epg_keep AS
          SELECT o.xmltv_id FROM epg_channels o
          WHERE o.programme_count > 0
            AND NOT EXISTS (SELECT 1 FROM epg_channels_staging s WHERE s.xmltv_id = o.xmltv_id AND s.programme_count > 0);
        INSERT OR IGNORE INTO programmes_staging(xmltv_id, start_utc, end_utc, title, description)
          SELECT p.xmltv_id, p.start_utc, p.end_utc, p.title, p.description
          FROM programmes p JOIN temp.epg_keep k ON k.xmltv_id = p.xmltv_id WHERE p.end_utc > $from;
        INSERT OR REPLACE INTO epg_channels_staging(xmltv_id, display_name, normalized_name, programme_count)
          SELECT o.xmltv_id, o.display_name, o.normalized_name, o.programme_count
          FROM epg_channels o JOIN temp.epg_keep k ON k.xmltv_id = o.xmltv_id;
        INSERT OR IGNORE INTO epg_channel_names_staging(normalized_name, xmltv_id)
          SELECT n.normalized_name, n.xmltv_id FROM epg_channel_names n JOIN temp.epg_keep k ON k.xmltv_id = n.xmltv_id;
        UPDATE epg_channels_staging SET programme_count =
          (SELECT COUNT(*) FROM programmes_staging p WHERE p.xmltv_id = epg_channels_staging.xmltv_id)
          WHERE xmltv_id IN (SELECT xmltv_id FROM temp.epg_keep);
        """;

    /// <summary>Programme counts per guide channel; a programme whose channel had no &lt;channel&gt; element gets a bare row.</summary>
    private void WriteCounts(SqliteConnection conn, SqliteTransaction tx)
    {
        using var ensure = conn.CreateCommand();
        ensure.Transaction = tx;
        ensure.CommandText = "INSERT OR IGNORE INTO epg_channels_staging(xmltv_id, display_name, normalized_name) VALUES($id, $id, $n)";
        var eid = ensure.Parameters.Add("$id", SqliteType.Text);
        var en = ensure.Parameters.Add("$n", SqliteType.Text);
        using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE epg_channels_staging SET programme_count = $c WHERE xmltv_id = $id";
        var uid = update.Parameters.Add("$id", SqliteType.Text);
        var uc = update.Parameters.Add("$c", SqliteType.Integer);
        foreach (var (id, count) in _counts)
        {
            eid.Value = id;
            en.Value = EpgNames.Normalize(id);
            ensure.ExecuteNonQuery();
            uid.Value = id;
            uc.Value = count;
            update.ExecuteNonQuery();
        }
    }

    private async Task FlushChannelsAsync(CancellationToken ct)
    {
        if (_channels.Count == 0)
        {
            return;
        }

        var batch = _channels.ToArray();
        _channels.Clear();
        await db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var channel = conn.CreateCommand();
            channel.Transaction = tx;
            channel.CommandText = "INSERT OR IGNORE INTO epg_channels_staging(xmltv_id, display_name, normalized_name) VALUES($id, $d, $n)";
            var id = channel.Parameters.Add("$id", SqliteType.Text);
            var display = channel.Parameters.Add("$d", SqliteType.Text);
            var normalized = channel.Parameters.Add("$n", SqliteType.Text);
            using var name = conn.CreateCommand();
            name.Transaction = tx;
            name.CommandText = "INSERT OR IGNORE INTO epg_channel_names_staging(normalized_name, xmltv_id) VALUES($k, $id)";
            var key = name.Parameters.Add("$k", SqliteType.Text);
            var nameId = name.Parameters.Add("$id", SqliteType.Text);
            foreach (var c in batch)
            {
                var shown = c.DisplayNames.Count > 0 ? c.DisplayNames[0] : c.Id;
                id.Value = c.Id;
                display.Value = shown;
                normalized.Value = EpgNames.Normalize(shown);
                channel.ExecuteNonQuery();
                foreach (var k in c.DisplayNames.SelectMany(EpgNames.Keys).Distinct(StringComparer.Ordinal))
                {
                    key.Value = k;
                    nameId.Value = c.Id;
                    name.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }, ct).ConfigureAwait(false);
    }

    private async Task FlushProgrammesAsync(CancellationToken ct)
    {
        if (_programmes.Count == 0)
        {
            return;
        }

        var batch = _programmes.ToArray();
        _programmes.Clear();
        var inserted = await db.WriteAsync(conn =>
        {
            var added = new List<string>(batch.Length);
            using var tx = conn.BeginTransaction();
            // One prepared statement, bound with raw SQLite calls: no parameter binder, reader or boxed value per row.
            var handle = conn.Handle!;
            var rc = SQLitePCL.raw.sqlite3_prepare_v2(handle,
                "INSERT OR IGNORE INTO programmes_staging(xmltv_id, start_utc, end_utc, title, description) VALUES(?1, ?2, ?3, ?4, ?5)",
                out SQLitePCL.sqlite3_stmt stmt);
            SqliteException.ThrowExceptionForRC(rc, handle);
            using (stmt)
            {
                foreach (var p in batch)
                {
                    BindText(stmt, 1, p.ChannelId);
                    SQLitePCL.raw.sqlite3_bind_int64(stmt, 2, p.Start);
                    SQLitePCL.raw.sqlite3_bind_int64(stmt, 3, p.End);
                    BindText(stmt, 4, p.Title);
                    if (p.Description is null)
                    {
                        SQLitePCL.raw.sqlite3_bind_null(stmt, 5);
                    }
                    else
                    {
                        BindText(stmt, 5, p.Description);
                    }

                    rc = SQLitePCL.raw.sqlite3_step(stmt);
                    if (rc != SQLitePCL.raw.SQLITE_DONE)
                    {
                        SqliteException.ThrowExceptionForRC(rc, handle);
                    }

                    if (SQLitePCL.raw.sqlite3_changes(handle) == 1)
                    {
                        added.Add(p.ChannelId);
                    }

                    SQLitePCL.raw.sqlite3_reset(stmt);
                }
            }

            tx.Commit();
            return added;
        }, ct).ConfigureAwait(false);

        foreach (var id in inserted)
        {
            _counts[id] = _counts.GetValueOrDefault(id) + 1;
        }

        ProgrammesWritten += inserted.Count;
    }

    private static void BindText(SQLitePCL.sqlite3_stmt stmt, int index, string value)
    {
        var max = System.Text.Encoding.UTF8.GetMaxByteCount(value.Length);
        byte[]? rented = null;
        var buffer = max <= 1024 ? stackalloc byte[1024] : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(max));
        var n = System.Text.Encoding.UTF8.GetBytes(value, buffer);
        SQLitePCL.raw.sqlite3_bind_text(stmt, index, buffer[..n]); // SQLITE_TRANSIENT: SQLite copies the bytes
        if (rented is not null)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static long Scalar(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }
}
