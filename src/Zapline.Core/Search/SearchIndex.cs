using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.Core.Search;

/// <summary>
/// Deviation 1: one contentless FTS5 table per kind (rowid = the item's row id, one column = its folded name), rebuilt
/// after swaps without ever holding the single writer for long: a staging table filled in 5,000-row writes, then one short
/// write that renames it into place and records the generation it was built from. Builds of one kind on one database run
/// one at a time, each into a staging table of its own (review I2).
/// </summary>
public static class SearchIndex
{
    public const int BatchSize = 5000;
    public static readonly string[] Kinds = [ItemKind.Live, ItemKind.Movie, ItemKind.Series];

    /// <summary>One gate per database and kind: two builders of a kind never share (or drop, or publish) each other's stage.</summary>
    private static readonly ConditionalWeakTable<ProfileDatabase, SemaphoreSlim[]> Locks = new();

    /// <summary>Test seam (review I5): awaited after each batch write of a build, outside the writer, with the database and kind.</summary>
    internal static Func<ProfileDatabase, string, Task>? AfterBatchForTests;

    private const string Fts = "fts5(name, content='', tokenize='unicode61 remove_diacritics 2', prefix='2 3')";

    public static string TableName(string kind) => "search_" + kind;

    internal static string Source(string kind) => kind switch
    {
        ItemKind.Live => "channels",
        ItemKind.Movie => "movies",
        ItemKind.Series => "series",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    private static string SourceFilter(string kind) => kind == ItemKind.Live ? " AND is_separator = 0" : "";

    /// <summary>
    /// True when the kind's index exists and was built from the current generation. Read on the caller's connection; pass the
    /// caller's read transaction so the check and the queries that trust it see one snapshot (review I3).
    /// </summary>
    public static bool IsCurrent(SqliteConnection conn, SqliteTransaction? tx, string kind) =>
        TableExists(conn, tx, TableName(kind)) && State(conn, tx, SearchKeys.Built(kind)) == (State(conn, tx, SearchKeys.Generation(kind)) ?? "0");

    /// <summary>Builds the kind's index if it is missing or stale. Returns true when a new index was published.</summary>
    public static async Task<bool> EnsureAsync(ProfileDatabase db, string kind, CancellationToken ct)
    {
        var gate = Locks.GetValue(db, _ => [new(1, 1), new(1, 1), new(1, 1)])[Array.IndexOf(Kinds, kind)];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var (current, generation) = await db.ReadAsync(conn =>
                {
                    using var tx = conn.BeginTransaction(deferred: true);
                    var state = (IsCurrent(conn, tx, kind), State(conn, tx, SearchKeys.Generation(kind)) ?? "0");
                    tx.Commit();
                    return state;
                }, ct).ConfigureAwait(false);
                if (current)
                {
                    return false;
                }

                if (await BuildAsync(db, kind, generation, ct).ConfigureAwait(false))
                {
                    return true;
                }

                // A swap changed the generation mid-build: build again from the new rows.
            }

            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Runs under the kind's gate: the leftovers it drops can only be stages of builds that are no longer running.</summary>
    private static async Task<bool> BuildAsync(ProfileDatabase db, string kind, string generation, CancellationToken ct)
    {
        var table = TableName(kind);
        var stage = $"{table}_stage_{Guid.NewGuid().ToString("N")[..8]}";
        var source = Source(kind);
        var filter = SourceFilter(kind);
        await db.WriteAsync(conn =>
        {
            foreach (var leftover in Leftovers(conn, kind))
            {
                ProfileDatabase.Execute(conn, $"DROP TABLE IF EXISTS \"{leftover}\";");
            }

            ProfileDatabase.Execute(conn, $"CREATE VIRTUAL TABLE {stage} USING {Fts};");
        }, ct).ConfigureAwait(false);
        try
        {
            long after = 0;
            while (true)
            {
                var (inserted, last, stale) = await db.WriteAsync(conn =>
                {
                    using var tx = conn.BeginTransaction();
                    if ((State(conn, tx, SearchKeys.Generation(kind)) ?? "0") != generation)
                    {
                        return (0, after, true);
                    }

                    var ids = new List<long>(BatchSize);
                    using (var select = new SqliteCommand($"SELECT id FROM {source} WHERE id > $after{filter} ORDER BY id LIMIT {BatchSize}", conn, tx))
                    {
                        select.Parameters.AddWithValue("$after", after);
                        using var r = select.ExecuteReader();
                        while (r.Read())
                        {
                            ids.Add(r.GetInt64(0));
                        }
                    }

                    if (ids.Count > 0)
                    {
                        using var insert = new SqliteCommand(
                            $"INSERT INTO {stage}(rowid, name) SELECT id, search_name FROM {source} WHERE id > $after AND id <= $last{filter}", conn, tx);
                        insert.Parameters.AddWithValue("$after", after);
                        insert.Parameters.AddWithValue("$last", ids[^1]);
                        insert.ExecuteNonQuery();
                    }

                    tx.Commit();
                    return (ids.Count, ids.Count > 0 ? ids[^1] : after, false);
                }, ct).ConfigureAwait(false);

                if (stale)
                {
                    await DropAsync(db, stage).ConfigureAwait(false);
                    return false;
                }

                if (AfterBatchForTests is { } hook)
                {
                    await hook(db, kind).ConfigureAwait(false);
                }

                after = last;
                if (inserted < BatchSize)
                {
                    break;
                }
            }

            // Publish: one short write. Not cancellable once started; re-checks the generation so a swap that committed
            // during the last batch never gets an index of the rows it replaced.
            return await db.WriteAsync(conn =>
            {
                using var tx = conn.BeginTransaction();
                if ((State(conn, tx, SearchKeys.Generation(kind)) ?? "0") != generation)
                {
                    ProfileDatabase.Execute(conn, $"DROP TABLE IF EXISTS {stage};", tx);
                    tx.Commit();
                    return false;
                }

                ProfileDatabase.Execute(conn, $"DROP TABLE IF EXISTS {table}; ALTER TABLE {stage} RENAME TO {table};", tx);
                CatalogWriter.WriteState(conn, tx, SearchKeys.Built(kind), generation);
                tx.Commit();
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            await DropAsync(db, stage).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DropAsync(ProfileDatabase db, string stage)
    {
        try
        {
            await db.WriteAsync(conn => ProfileDatabase.Execute(conn, $"DROP TABLE IF EXISTS {stage};"), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or ObjectDisposedException)
        {
            // best effort: the next build drops it first anyway
        }
    }

    internal static string? State(SqliteConnection conn, SqliteTransaction? tx, string name)
    {
        using var cmd = new SqliteCommand("SELECT value FROM sync_state WHERE name = $n", conn, tx);
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() as string;
    }

    private static bool TableExists(SqliteConnection conn, SqliteTransaction? tx, string name)
    {
        using var cmd = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n)", conn, tx);
        cmd.Parameters.AddWithValue("$n", name);
        return (long)cmd.ExecuteScalar()! == 1;
    }

    /// <summary>Staging tables of this kind left by earlier builds (cancelled, crashed, or M4's fixed-name stage). FTS shadow tables go with them.</summary>
    private static List<string> Leftovers(SqliteConnection conn, string kind)
    {
        using var cmd = new SqliteCommand(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE $p ESCAPE '\\' AND sql LIKE 'CREATE VIRTUAL TABLE%'", conn);
        cmd.Parameters.AddWithValue("$p", $"search\\_{kind}\\_stage%");
        using var r = cmd.ExecuteReader();
        var names = new List<string>();
        while (r.Read())
        {
            names.Add(r.GetString(0));
        }

        return names;
    }
}
