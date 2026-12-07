using System.Globalization;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Search;
using Zapline.Core.Sources;

namespace Zapline.Core.Storage;

/// <summary>
/// Movies or series (one kind per writer), staged in 5k batches and swapped atomically (deviation 5). Only this kind's
/// categories and table are replaced; the live catalog, the other kind and user data are never touched. A duplicate
/// key keeps the copy with the lowest sort key, as channels do.
/// </summary>
public sealed class LibraryWriter : ISyncSink
{
    /// <param name="FailedCategories">Categories the run could not fetch: their previous rows are kept.</param>
    /// <param name="KeepUnlisted">The category list broke off: every previous category the run did not list is kept too.</param>
    public sealed record CommitOptions(
        IReadOnlyCollection<string>? FailedCategories = null,
        bool KeepUnlisted = false,
        Func<Outcome, IEnumerable<KeyValuePair<string, string>>>? State = null,
        string? CategoryCountsKey = null);

    public readonly record struct Outcome(int Items, int Categories, int KeptCategories);

    /// <summary>Rows per write when the sorted copy is filled from staging (review I1).</summary>
    private const int CopyBatch = 5000;

    /// <summary>Rows per write when a replaced table is emptied before its drop (review I1).</summary>
    private const int DeleteBatch = 20000;

    private readonly ProfileDatabase _db;
    private readonly int _batchSize;
    private readonly string _kind;
    private readonly string _table;
    private readonly string _columns;
    private readonly List<CategoryRecord> _categories = [];
    private readonly List<object?[]> _items = [];

    public LibraryWriter(ProfileDatabase db, string kind, int batchSize = 5000)
    {
        (_table, _columns) = kind switch
        {
            ItemKind.Movie => ("movies", Migrations.MovieColumns),
            ItemKind.Series => ("series", Migrations.SeriesColumns),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "A library writer takes movies or series."),
        };
        _db = db;
        _kind = kind;
        _batchSize = batchSize;
    }

    private string Staging => _table + "_staging";

    private string SortedCopy => _table + "_sorted";

    private string CategoriesStaging => "categories_" + _kind + "_staging";

    /// <summary>
    /// Spec §4.5: lazy cache rows whose title is gone are deleted with the swap (the cache tables only hold titles someone
    /// opened, so this is quick). User progress (resume, watched) is never touched by a sync.
    /// </summary>
    private string PruneSql => _kind == ItemKind.Movie
        ? "DELETE FROM movie_details WHERE key NOT IN (SELECT key FROM movies);"
        : "DELETE FROM series_details WHERE series_key NOT IN (SELECT key FROM series);\n"
          + "DELETE FROM episodes WHERE series_key NOT IN (SELECT key FROM series);";

    private string TableSql(string name) => _kind == ItemKind.Movie ? Migrations.MoviesTableSql(name) : Migrations.SeriesTableSql(name);

    public int ItemsWritten { get; private set; }

    private string OldTable => _table + "_old";

    /// <summary>How long the last commit's step 2 (the swap transaction) held the writer (benchmarks).</summary>
    internal TimeSpan LastSwapDuration { get; private set; }

    public async Task BeginAsync(CancellationToken ct)
    {
        // A previous generation left behind by a crash between the swap and its cleanup (review I1).
        await DropInShortWritesAsync(OldTable, ct).ConfigureAwait(false);
        await _db.WriteAsync(conn => ProfileDatabase.Execute(conn,
            $"DROP TABLE IF EXISTS {Staging}; DROP TABLE IF EXISTS {CategoriesStaging}; DROP TABLE IF EXISTS {SortedCopy};\n"
            + TableSql(Staging) + ";\n" + Migrations.CategoriesTableSql(CategoriesStaging) + ";"), ct).ConfigureAwait(false);
    }

    public async ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct)
    {
        _categories.Add(category);
        if (_categories.Count >= _batchSize)
        {
            await FlushCategoriesAsync(ct).ConfigureAwait(false);
        }
    }

    public ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct) =>
        throw new NotSupportedException("A library writer takes no live channels.");

    public ValueTask AddMovieAsync(MovieRecord m, CancellationToken ct) => _kind == ItemKind.Movie
        ? AddAsync([m.Key, m.CategoryKey, m.Name, TextFold.Fold(m.Name), m.Poster, m.Year, m.Rating, m.ContainerExt, m.Stream,
            m.UserAgent, m.Referrer, m.AddedAt, m.Sort], ct)
        : throw new NotSupportedException("This writer takes series.");

    public ValueTask AddSeriesAsync(SeriesRecord s, CancellationToken ct) => _kind == ItemKind.Series
        ? AddAsync([s.Key, s.CategoryKey, s.Name, TextFold.Fold(s.Name), s.Poster, s.Year, s.Rating, s.LastModified, s.Sort], ct)
        : throw new NotSupportedException("This writer takes movies.");

    private async ValueTask AddAsync(object?[] row, CancellationToken ct)
    {
        _items.Add(row);
        if (_items.Count >= _batchSize)
        {
            await FlushItemsAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<Outcome> CommitAsync(CommitOptions options, CancellationToken ct)
    {
        await FlushCategoriesAsync(ct).ConfigureAwait(false);
        await FlushItemsAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Step 1: carry the previous rows of failed categories over, then build the sorted copy in short writes (review I1).
        // Both touch only private tables (staging, the sorted copy; the library gate keeps other writers of this kind out),
        // so favorites and settings write in between. Cancellable: nothing is live yet.
        var kept = await _db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            var count = Keep(conn, tx, options);
            ProfileDatabase.Execute(conn,
                $"DROP TABLE IF EXISTS {SortedCopy};\n"
                + TableSql(SortedCopy) + ";\n"
                + $"CREATE INDEX ix_{Staging}_sort ON {Staging}(sort);", tx);
            tx.Commit();
            return count;
        }, ct).ConfigureAwait(false);

        // Keyset batches in (sort, id) order: sort is not unique (kept rows bring their old sort keys), the staging id is.
        // The sorted copy assigns its ids in that order, as the single INSERT … ORDER BY sort did.
        (long Sort, long Id)? last = null;
        while (true)
        {
            var from = last;
            var next = await _db.WriteAsync<(long Sort, long Id)?>(conn =>
            {
                using var tx = conn.BeginTransaction();
                var where = from is null ? "" : "WHERE (sort, id) > ($sort, $id) ";
                using var copy = conn.CreateCommand();
                copy.Transaction = tx;
                copy.CommandText = $"INSERT INTO {SortedCopy}({_columns}) SELECT {_columns} FROM {Staging} {where}ORDER BY sort, id LIMIT {CopyBatch}";
                using var edge = conn.CreateCommand();
                edge.Transaction = tx;
                edge.CommandText = $"SELECT sort, id FROM {Staging} {where}ORDER BY sort, id LIMIT 1 OFFSET {CopyBatch - 1}";
                if (from is { } f)
                {
                    foreach (var cmd in new[] { copy, edge })
                    {
                        cmd.Parameters.AddWithValue("$sort", f.Sort);
                        cmd.Parameters.AddWithValue("$id", f.Id);
                    }
                }

                copy.ExecuteNonQuery();
                (long, long)? end = null;
                using (var r = edge.ExecuteReader())
                {
                    if (r.Read())
                    {
                        end = (r.GetInt64(0), r.GetInt64(1));
                    }
                }

                tx.Commit();
                return end;
            }, ct).ConfigureAwait(false);
            if (next is null)
            {
                break; // the batch was short: nothing is left past it
            }

            last = next;
        }

        await DropInShortWritesAsync(Staging, ct).ConfigureAwait(false);

        // Step 1b: the list indexes, built on the sorted copy one per short write (deviation 4): they travel with the table
        // through the rename, so the swap below never builds an index while holding the writer.
        var generation = await _db.ReadAsync(conn => Migrations.NextLibraryIndexGeneration(conn, _kind), ct).ConfigureAwait(false);
        foreach (var statement in Migrations.LibraryIndexStatements(_kind, SortedCopy, generation))
        {
            await _db.WriteAsync(conn => ProfileDatabase.Execute(conn, statement), ct).ConfigureAwait(false);
        }

        // Step 2: the swap proper (renames, categories, state) as one short transaction. Not cancellable: it finishes or
        // rolls back as a unit.
        // The old table is renamed aside, not dropped: freeing a 120k-row table and its five indexes held the writer for
        // ~400 ms (review I1). It is dropped after the commit in short writes.
        var outcome = await _db.WriteAsync(conn =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var tx = conn.BeginTransaction();
            ProfileDatabase.Execute(conn,
                $"DROP TABLE IF EXISTS {OldTable};\nALTER TABLE {_table} RENAME TO {OldTable};\n"
                + $"ALTER TABLE {SortedCopy} RENAME TO {_table};\n" + PruneSql, tx);
            CatalogWriter.WriteState(conn, tx, SearchKeys.Generation(_kind), SearchKeys.NewGeneration());
            using (var cats = conn.CreateCommand())
            {
                cats.Transaction = tx;
                cats.CommandText = $"""
                    DELETE FROM categories WHERE kind = $kind;
                    INSERT INTO categories(kind, key, name, sort, loaded)
                    SELECT $kind, key, name, sort, loaded FROM {CategoriesStaging} ORDER BY sort;
                    DROP TABLE {CategoriesStaging};
                    """;
                cats.Parameters.AddWithValue("$kind", _kind);
                cats.ExecuteNonQuery();
            }

            var result = new Outcome(Count(conn, tx, $"SELECT COUNT(*) FROM {_table}"),
                Count(conn, tx, $"SELECT COUNT(*) FROM categories WHERE kind = '{_kind}'"), kept);
            if (options.CategoryCountsKey is { } countsKey)
            {
                CatalogWriter.WriteState(conn, tx, countsKey, CategoryCounts(conn, tx));
            }

            foreach (var (name, value) in options.State?.Invoke(result) ?? [])
            {
                CatalogWriter.WriteState(conn, tx, name, value);
            }

            tx.Commit();
            LastSwapDuration = watch.Elapsed;
            return result;
        }, CancellationToken.None).ConfigureAwait(false);

        // Step 2b: the previous generation goes in short writes (indexes one by one, rows in batches, then the empty table).
        await DropInShortWritesAsync(OldTable, CancellationToken.None).ConfigureAwait(false);

        // Step 3: the checkpoint is a long write of its own, like the guide's.
        await _db.WriteAsync(conn => ProfileDatabase.Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);"), CancellationToken.None)
            .ConfigureAwait(false);
        return outcome;
    }

    /// <summary>
    /// Carries the previous rows of failed (and, with KeepUnlisted, unlisted) categories into staging. A failed category is
    /// as loaded as the copy it was filled from; one with no old copy stays not loaded. With KeepUnlisted the staged
    /// "Other (x)" stand-ins get their real names back (the category list broke off, so a movie's category arrived without its name).
    /// </summary>
    private int Keep(SqliteConnection conn, SqliteTransaction tx, CommitOptions options)
    {
        if (options.FailedCategories is not { Count: > 0 } && !options.KeepUnlisted)
        {
            return 0;
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            DROP TABLE IF EXISTS temp.library_keep;
            CREATE TEMP TABLE library_keep(key TEXT PRIMARY KEY) WITHOUT ROWID;
            UPDATE {CategoriesStaging}
              SET name = (SELECT o.name FROM categories o WHERE o.kind = $kind AND o.key = {CategoriesStaging}.key),
                  sort = (SELECT COALESCE(MAX(sort), -1) + 1 FROM {CategoriesStaging})
                         + (SELECT o.sort FROM categories o WHERE o.kind = $kind AND o.key = {CategoriesStaging}.key)
              WHERE $unlisted = 1 AND name = 'Other (' || key || ')'
                AND EXISTS (SELECT 1 FROM categories o WHERE o.kind = $kind AND o.key = {CategoriesStaging}.key AND o.name <> {CategoriesStaging}.name);
            INSERT OR IGNORE INTO library_keep(key)
              SELECT c.key FROM categories c, json_each($failed) f WHERE c.kind = $kind AND c.key = f.value;
            INSERT OR IGNORE INTO library_keep(key)
              SELECT key FROM categories WHERE kind = $kind AND $unlisted = 1 AND key NOT IN (SELECT key FROM {CategoriesStaging});
            DELETE FROM {CategoriesStaging} WHERE key IN (SELECT key FROM library_keep);
            INSERT INTO {CategoriesStaging}(kind, key, name, sort, loaded)
              SELECT kind, key, name, sort, loaded FROM categories WHERE kind = $kind AND key IN (SELECT key FROM library_keep);
            UPDATE {CategoriesStaging} SET loaded = 0
              WHERE key IN (SELECT value FROM json_each($failed)) AND key NOT IN (SELECT key FROM library_keep);
            DELETE FROM {Staging} WHERE category_key IN (SELECT key FROM library_keep);
            INSERT OR IGNORE INTO {Staging}({_columns})
              SELECT {_columns} FROM {_table} WHERE category_key IN (SELECT key FROM library_keep);
            """;
        cmd.Parameters.AddWithValue("$failed", System.Text.Json.JsonSerializer.Serialize(options.FailedCategories ?? []));
        cmd.Parameters.AddWithValue("$kind", _kind);
        cmd.Parameters.AddWithValue("$unlisted", options.KeepUnlisted ? 1 : 0);
        cmd.ExecuteNonQuery();
        var kept = Count(conn, tx, "SELECT COUNT(*) FROM temp.library_keep");
        ProfileDatabase.Execute(conn, "DROP TABLE temp.library_keep;", tx);
        return kept;
    }

    public async Task AbortAsync()
    {
        _categories.Clear();
        _items.Clear();
        await _db.WriteAsync(conn => ProfileDatabase.Execute(conn,
            $"DROP TABLE IF EXISTS {Staging}; DROP TABLE IF EXISTS {CategoriesStaging}; DROP TABLE IF EXISTS {SortedCopy};"),
            CancellationToken.None).ConfigureAwait(false);
        await DropInShortWritesAsync(OldTable, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops a private table without one long write: DROP frees every page of the table and its indexes under the writer
    /// (~230 ms for a bare 120k-row table). Explicit indexes go one per write, rows in <see cref="DeleteBatch"/> batches,
    /// then the empty table.
    /// </summary>
    private async Task DropInShortWritesAsync(string table, CancellationToken ct)
    {
        var indexes = await _db.ReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = $t AND sql IS NOT NULL";
            cmd.Parameters.AddWithValue("$t", table);
            using var r = cmd.ExecuteReader();
            var names = new List<string>();
            while (r.Read())
            {
                names.Add(r.GetString(0));
            }

            return names;
        }, ct).ConfigureAwait(false);
        foreach (var name in indexes)
        {
            await _db.WriteAsync(conn => ProfileDatabase.Execute(conn, $"DROP INDEX IF EXISTS \"{name}\""), ct).ConfigureAwait(false);
        }

        while (await _db.WriteAsync(conn =>
               {
                   if (!Exists(conn, table))
                   {
                       return 0;
                   }

                   using var cmd = conn.CreateCommand();
                   cmd.CommandText = $"DELETE FROM {table} WHERE id IN (SELECT id FROM {table} LIMIT {DeleteBatch})";
                   return cmd.ExecuteNonQuery();
               }, ct).ConfigureAwait(false) > 0)
        {
        }

        await _db.WriteAsync(conn => ProfileDatabase.Execute(conn, $"DROP TABLE IF EXISTS {table}"), ct).ConfigureAwait(false);
    }

    private static bool Exists(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $t)";
        cmd.Parameters.AddWithValue("$t", table);
        return (long)cmd.ExecuteScalar()! == 1;
    }

    private async Task FlushCategoriesAsync(CancellationToken ct)
    {
        if (_categories.Count == 0)
        {
            return;
        }

        var batch = _categories.ToArray();
        _categories.Clear();
        await _db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT OR IGNORE INTO {CategoriesStaging}(kind, key, name, sort, loaded) VALUES($kind, $key, $name, $sort, 1)";
            cmd.Parameters.AddWithValue("$kind", _kind);
            var key = cmd.Parameters.Add("$key", SqliteType.Text);
            var name = cmd.Parameters.Add("$name", SqliteType.Text);
            var sort = cmd.Parameters.Add("$sort", SqliteType.Integer);
            cmd.Prepare();
            foreach (var c in batch)
            {
                key.Value = c.Key;
                name.Value = c.Name;
                sort.Value = c.Sort;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }, ct).ConfigureAwait(false);
    }

    private async Task FlushItemsAsync(CancellationToken ct)
    {
        if (_items.Count == 0)
        {
            return;
        }

        var batch = _items.ToArray();
        _items.Clear();
        var columns = _columns.Split(", ");
        var updates = string.Join(", ", columns.Skip(1).Select(c => $"{c} = excluded.{c}"));
        ItemsWritten = await _db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO {Staging}({_columns}) VALUES({string.Join(", ", columns.Select((_, i) => "$p" + i))})"
                              + $" ON CONFLICT(key) DO UPDATE SET {updates} WHERE excluded.sort < {Staging}.sort";
            var parameters = columns.Select((_, i) =>
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "$p" + i.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.Add(p);
                return p;
            }).ToArray();
            cmd.Prepare();
            foreach (var row in batch)
            {
                for (var i = 0; i < row.Length; i++)
                {
                    parameters[i].Value = row[i] ?? DBNull.Value;
                }

                cmd.ExecuteNonQuery();
            }

            var written = Count(conn, tx, $"SELECT COUNT(*) FROM {Staging}");
            tx.Commit();
            return written;
        }, ct).ConfigureAwait(false);
    }

    private static int Count(SqliteConnection conn, SqliteTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private string CategoryCounts(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT category_key, COUNT(*) FROM {_table} GROUP BY category_key";
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            map[r.GetString(0)] = r.GetInt32(1);
        }

        return System.Text.Json.JsonSerializer.Serialize(map);
    }
}
