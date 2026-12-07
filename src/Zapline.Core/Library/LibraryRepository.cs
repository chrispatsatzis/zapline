using System.Globalization;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.Core.Library;

/// <summary>
/// Movies and series for the M4 pages (spec §6.5–§6.7). Every call goes through the profile database's pooled readers or
/// its single writer, never the UI thread. User rows (favorites, hidden categories, resume, watched) are keyed by
/// (kind, key) and never touched by sync; the detail caches are keyed by the stable title key (spec §4.5).
/// </summary>
public sealed class LibraryRepository(ProfileDatabase db, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public ProfileDatabase Database => db;

    private static string Table(string kind) => kind switch
    {
        ItemKind.Movie => "movies",
        ItemKind.Series => "series",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Movies or series."),
    };

    /// <summary>The hidden categories of <paramref name="kind"/>; the kind is checked against the known kinds before it reaches SQL (review M9).</summary>
    private static string Hidden(string kind) => kind is ItemKind.Live or ItemKind.Movie or ItemKind.Series
        ? $"SELECT key FROM hidden_categories WHERE kind='{kind}'"
        : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Live, movies or series.");

    public Task<IReadOnlyList<CategorySummary>> GetCategoriesAsync(string kind, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT g.key, g.name, (SELECT COUNT(*) FROM {Table(kind)} m WHERE m.category_key = g.key), g.loaded
            FROM categories g WHERE g.kind = $kind AND g.key NOT IN ({Hidden(kind)}) ORDER BY g.sort
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        using var r = cmd.ExecuteReader();
        var list = new List<CategorySummary>();
        while (r.Read())
        {
            list.Add(new CategorySummary(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3) != 0));
        }

        return (IReadOnlyList<CategorySummary>)list;
    }, ct);

    /// <summary>Every category of <paramref name="kind"/> (live too) with its hidden flag, for the Settings manager.</summary>
    public Task<IReadOnlyList<HiddenCategoryRow>> GetHiddenCategoryRowsAsync(string kind, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT g.key, g.name, g.key IN ({Hidden(kind)}) FROM categories g WHERE g.kind = $kind ORDER BY g.sort
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        using var r = cmd.ExecuteReader();
        var list = new List<HiddenCategoryRow>();
        while (r.Read())
        {
            list.Add(new HiddenCategoryRow(kind, r.GetString(0), r.GetString(1), r.GetInt64(2) != 0));
        }

        return (IReadOnlyList<HiddenCategoryRow>)list;
    }, ct);

    public Task<int> CountAsync(LibraryQuery query, CancellationToken ct) => db.ReadAsync(conn =>
    {
        var (from, where, _, cap) = Parts(query);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = cap is null
            ? $"SELECT COUNT(*) FROM {from} WHERE {where}"
            : $"SELECT MIN(COUNT(*), {cap}) FROM {from} WHERE {where}";
        Bind(cmd, query);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }, ct);

    public Task<IReadOnlyList<LibrarySummary>> GetPageAsync(LibraryQuery query, int offset, int limit, CancellationToken ct) =>
        db.ReadAsync(conn =>
        {
            offset = Math.Max(0, offset);
            limit = Math.Max(0, limit);
            var (from, where, order, cap) = Parts(query);
            if (cap is int max)
            {
                limit = Math.Max(0, Math.Min(limit, max - offset));
            }

            var movie = query.Kind == ItemKind.Movie;
            var progress = movie
                ? "(SELECT rp.position_s / rp.duration_s FROM resume rp WHERE rp.kind='movie' AND rp.key=m.key AND rp.duration_s > 0)"
                : "NULL";
            var watched = movie ? "EXISTS(SELECT 1 FROM watched w WHERE w.kind='movie' AND w.key=m.key)" : "0";
            var note = !movie && query.List == LibraryListKind.ContinueWatching
                ? """
                  (SELECT 'S' || e.season || ' · E' || e.episode FROM resume rn JOIN episodes e ON e.key = rn.key
                   WHERE rn.kind='episode' AND rn.parent_key = m.key ORDER BY rn.updated_at DESC LIMIT 1)
                  """
                : "NULL";
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT m.key, m.name, m.poster, m.year, m.rating, m.category_key,
                       EXISTS(SELECT 1 FROM favorites f WHERE f.kind=$kind AND f.key=m.key), {progress}, {watched}, {note}
                FROM {from} WHERE {where} ORDER BY {order} LIMIT $limit OFFSET $offset
                """;
            Bind(cmd, query);
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$offset", offset);
            using var r = cmd.ExecuteReader();
            var list = new List<LibrarySummary>(limit);
            while (r.Read())
            {
                list.Add(new LibrarySummary(query.Kind, r.GetString(0), r.GetString(1), NullableString(r, 2),
                    r.IsDBNull(3) ? null : r.GetInt32(3), r.IsDBNull(4) ? null : r.GetDouble(4), r.GetString(5), r.GetInt64(6) != 0,
                    r.IsDBNull(7) ? null : Math.Clamp(r.GetDouble(7), 0, 1), r.GetInt64(8) != 0, NullableString(r, 9)));
            }

            return (IReadOnlyList<LibrarySummary>)list;
        }, ct);

    /// <summary>Position of <paramref name="key"/> in the list, or -1.</summary>
    /// <summary>
    /// The row's position in <paramref name="query"/>'s order, or -1. Review I4: no window function over the whole list
    /// (a full scan plus a sort at 120k rows); instead the row's own sort values are read by key, then the rows that sort
    /// before it are counted with the same ORDER BY semantics (NULLs first ascending, last descending, id breaks ties).
    /// Continue watching (at most 50 rows) keeps the simple ROW_NUMBER form.
    /// </summary>
    public Task<int> IndexOfAsync(LibraryQuery query, string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        // One snapshot for the row read and the count (review I3): a swap in between would count another table.
        using var tx = conn.BeginTransaction(deferred: true);
        var (from, where, order, cap) = Parts(query);
        if (cap is int max)
        {
            using var small = conn.CreateCommand();
            small.Transaction = tx;
            small.CommandText = $"""
                SELECT rn FROM (SELECT m.key AS k, ROW_NUMBER() OVER (ORDER BY {order}) - 1 AS rn FROM {from} WHERE {where})
                WHERE k = $key AND rn < {max}
                """;
            Bind(small, query);
            small.Parameters.AddWithValue("$key", key);
            var found = small.ExecuteScalar();
            return found is null or DBNull ? -1 : Convert.ToInt32(found, CultureInfo.InvariantCulture);
        }

        var keys = SortKeys(query);
        var values = new object?[keys.Count];
        using (var row = conn.CreateCommand())
        {
            row.Transaction = tx;
            row.CommandText = $"SELECT {string.Join(", ", keys.Select(k => k.Expr))} FROM {from} WHERE {where} AND m.key = $key LIMIT 1";
            Bind(row, query);
            row.Parameters.AddWithValue("$key", key);
            using var r = row.ExecuteReader();
            if (!r.Read())
            {
                return -1; // not in this list (other category, hidden, filtered out)
            }

            for (var i = 0; i < keys.Count; i++)
            {
                values[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            }
        }

        using var count = conn.CreateCommand();
        count.Transaction = tx;
        count.CommandText = $"SELECT COUNT(*) FROM {from} WHERE {where} AND {Before(keys, 0)}";
        Bind(count, query);
        for (var i = 0; i < keys.Count; i++)
        {
            count.Parameters.AddWithValue("$v" + i, values[i] ?? DBNull.Value);
        }

        return Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
    }, ct);

    /// <summary>"Sorts before ($v0, $v1, …)" for the keys, matching SQLite's ORDER BY (NULL is the smallest value).</summary>
    private static string Before(IReadOnlyList<(string Expr, bool Desc)> keys, int i)
    {
        var (e, desc) = keys[i];
        var v = "$v" + i.ToString(CultureInfo.InvariantCulture);
        var before = desc
            ? $"({e} IS NOT NULL AND ({v} IS NULL OR {e} > {v}))"
            : $"({v} IS NOT NULL AND ({e} IS NULL OR {e} < {v}))";
        return i == keys.Count - 1 ? before : $"({before} OR ({e} IS {v} AND {Before(keys, i + 1)}))";
    }

    public Task<MoviePlayInfo?> GetMovieAsync(string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT key, name, category_key, poster, year, rating, container_ext, stream_url_or_id, ua, referrer
            FROM movies WHERE key = $key
            """;
        cmd.Parameters.AddWithValue("$key", key);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new MoviePlayInfo(r.GetString(0), r.GetString(1), r.GetString(2), NullableString(r, 3), r.IsDBNull(4) ? null : r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetDouble(5), NullableString(r, 6), r.GetString(7), NullableString(r, 8), NullableString(r, 9))
            : null;
    }, ct);

    public Task<SeriesInfo?> GetSeriesAsync(string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, name, category_key, poster, year, rating, last_modified FROM series WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new SeriesInfo(r.GetString(0), r.GetString(1), r.GetString(2), NullableString(r, 3), r.IsDBNull(4) ? null : r.GetInt32(4),
                r.IsDBNull(5) ? null : r.GetDouble(5), r.IsDBNull(6) ? null : r.GetInt64(6))
            : null;
    }, ct);

    public Task<string?> GetCategoryNameAsync(string kind, string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM categories WHERE kind = $kind AND key = $key";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }, ct);

    public Task<bool> IsFavoriteAsync(string kind, string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM favorites WHERE kind=$kind AND key=$key)";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", key);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }, ct);

    public Task SetFavoriteAsync(string kind, string key, bool favorite, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = favorite
            ? "INSERT OR IGNORE INTO favorites(kind, key, added_at) VALUES($kind, $key, $now)"
            : "DELETE FROM favorites WHERE kind=$kind AND key=$key";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$now", _time.GetUtcNow().ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }, ct);

    /// <param name="kind">live, movie or series (Settings manages all three).</param>
    public Task SetCategoryHiddenAsync(string kind, string key, bool hidden, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = hidden
            ? "INSERT OR IGNORE INTO hidden_categories(kind, key) VALUES($kind, $key)"
            : "DELETE FROM hidden_categories WHERE kind=$kind AND key=$key";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }, ct);

    public Task<ResumePoint?> GetResumeAsync(string kind, string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT parent_key, position_s, duration_s, updated_at FROM resume WHERE kind=$kind AND key=$key";
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", key);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new ResumePoint(kind, key, NullableString(r, 0), r.GetDouble(1), r.IsDBNull(2) ? null : r.GetDouble(2),
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)))
            : null;
    }, ct);

    /// <summary>
    /// Spec §5.6: at ≥ 90 % of a known duration the title is watched and its resume row deleted; past 30 s the position is
    /// remembered; otherwise any resume row is deleted (someone scrubbed back to the start). One short write.
    /// </summary>
    /// <param name="kind">movie or episode.</param>
    /// <param name="parentKey">The series key of an episode.</param>
    public Task<ProgressOutcome> SaveProgressAsync(string kind, string key, string? parentKey, double position, double? duration,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        return db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            ProgressOutcome outcome;
            if (ResumeRules.IsWatched(position, duration))
            {
                Exec(conn, tx, """
                    INSERT INTO watched(kind, key, parent_key, watched_at) VALUES($kind, $key, $parent, $now)
                    ON CONFLICT(kind, key) DO UPDATE SET watched_at = excluded.watched_at;
                    DELETE FROM resume WHERE kind=$kind AND key=$key;
                    """, kind, key, parentKey, now);
                outcome = ProgressOutcome.Watched;
            }
            else if (position > ResumeRules.MinSeconds)
            {
                Exec(conn, tx, """
                    INSERT INTO resume(kind, key, parent_key, position_s, duration_s, updated_at) VALUES($kind, $key, $parent, $pos, $dur, $now)
                    ON CONFLICT(kind, key) DO UPDATE SET position_s = excluded.position_s, duration_s = excluded.duration_s,
                      parent_key = excluded.parent_key, updated_at = excluded.updated_at;
                    """, kind, key, parentKey, now, position, duration);
                outcome = ProgressOutcome.Saved;
            }
            else
            {
                Exec(conn, tx, "DELETE FROM resume WHERE kind=$kind AND key=$key;", kind, key, parentKey, now);
                outcome = ProgressOutcome.Cleared;
            }

            tx.Commit();
            return outcome;
        }, ct);
    }

    /// <summary>"Mark as watched" / "Mark as unwatched" from a row's menu. Watching also drops the resume row.</summary>
    public Task MarkWatchedAsync(string kind, string key, string? parentKey, bool watched, CancellationToken ct)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        return db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            Exec(conn, tx, watched
                ? """
                  INSERT INTO watched(kind, key, parent_key, watched_at) VALUES($kind, $key, $parent, $now)
                  ON CONFLICT(kind, key) DO UPDATE SET watched_at = excluded.watched_at;
                  DELETE FROM resume WHERE kind=$kind AND key=$key;
                  """
                : "DELETE FROM watched WHERE kind=$kind AND key=$key;", kind, key, parentKey, now);
            tx.Commit();
        }, ct);
    }

    /// <summary>"Mark season as watched/unwatched": every key in one write transaction (a season is a few hundred rows at most).</summary>
    public Task MarkWatchedManyAsync(string kind, IReadOnlyList<string> keys, string? parentKey, bool watched, CancellationToken ct)
    {
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        return db.WriteAsync(conn =>
        {
            using var tx = conn.BeginTransaction();
            foreach (var key in keys)
            {
                Exec(conn, tx, watched
                    ? """
                      INSERT INTO watched(kind, key, parent_key, watched_at) VALUES($kind, $key, $parent, $now)
                      ON CONFLICT(kind, key) DO UPDATE SET watched_at = excluded.watched_at;
                      DELETE FROM resume WHERE kind=$kind AND key=$key;
                      """
                    : "DELETE FROM watched WHERE kind=$kind AND key=$key;", kind, key, parentKey, now);
            }

            tx.Commit();
        }, ct);
    }

    public Task<EpisodeProgress> GetEpisodeProgressAsync(string seriesKey, CancellationToken ct) => db.ReadAsync(conn =>
    {
        var resume = new Dictionary<string, ResumePoint>(StringComparer.Ordinal);
        var watched = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT key, position_s, duration_s, updated_at FROM resume WHERE kind='episode' AND parent_key=$s";
            cmd.Parameters.AddWithValue("$s", seriesKey);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                resume[r.GetString(0)] = new ResumePoint(ItemKind.Episode, r.GetString(0), seriesKey, r.GetDouble(1),
                    r.IsDBNull(2) ? null : r.GetDouble(2), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)));
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT key FROM watched WHERE kind='episode' AND parent_key=$s";
            cmd.Parameters.AddWithValue("$s", seriesKey);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                watched.Add(r.GetString(0));
            }
        }

        return new EpisodeProgress(resume, watched);
    }, ct);

    public Task<MovieDetails?> GetMovieDetailsAsync(string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT plot, cast_names, director, genre, duration_s, backdrop, release_date, fetched_at FROM movie_details WHERE key = $key
            """;
        cmd.Parameters.AddWithValue("$key", key);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new MovieDetails(key, NullableString(r, 0), NullableString(r, 1), NullableString(r, 2), NullableString(r, 3),
                r.IsDBNull(4) ? null : r.GetInt32(4), NullableString(r, 5), NullableString(r, 6), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)))
            : null;
    }, ct);

    public Task SaveMovieDetailsAsync(MovieDetails d, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO movie_details(key, plot, cast_names, director, genre, duration_s, backdrop, release_date, fetched_at)
            VALUES($key, $plot, $cast, $director, $genre, $duration, $backdrop, $release, $fetched)
            """;
        cmd.Parameters.AddWithValue("$key", d.Key);
        cmd.Parameters.AddWithValue("$plot", (object?)d.Plot ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cast", (object?)d.Cast ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$director", (object?)d.Director ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$genre", (object?)d.Genre ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$duration", (object?)d.DurationSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$backdrop", (object?)d.Backdrop ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$release", (object?)d.ReleaseDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fetched", d.FetchedAt.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }, ct);

    public Task<SeriesDetails?> GetSeriesDetailsAsync(string seriesKey, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var head = conn.CreateCommand();
        head.CommandText = """
            SELECT plot, cast_names, director, genre, backdrop, last_modified, fetched_at FROM series_details WHERE series_key = $s
            """;
        head.Parameters.AddWithValue("$s", seriesKey);
        using var h = head.ExecuteReader();
        if (!h.Read())
        {
            return null;
        }

        var episodes = new List<EpisodeInfo>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT key, season, episode, title, container_ext, duration_s, plot, image, sort FROM episodes
                WHERE series_key = $s ORDER BY season, episode, sort
                """;
            cmd.Parameters.AddWithValue("$s", seriesKey);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                episodes.Add(new EpisodeInfo(r.GetString(0), seriesKey, r.GetInt32(1), r.GetInt32(2), r.GetString(3), NullableString(r, 4),
                    r.IsDBNull(5) ? null : r.GetInt32(5), NullableString(r, 6), NullableString(r, 7), r.GetInt64(8)));
            }
        }

        return new SeriesDetails(seriesKey, NullableString(h, 0), NullableString(h, 1), NullableString(h, 2), NullableString(h, 3),
            NullableString(h, 4), h.IsDBNull(5) ? null : h.GetInt64(5), DateTimeOffset.FromUnixTimeMilliseconds(h.GetInt64(6)), episodes);
    }, ct);

    /// <summary>Replaces the series' cached header and episodes in one short transaction (a few hundred rows at most).</summary>
    public Task SaveSeriesDetailsAsync(SeriesDetails d, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO series_details(series_key, plot, cast_names, director, genre, backdrop, last_modified, fetched_at)
                VALUES($s, $plot, $cast, $director, $genre, $backdrop, $modified, $fetched);
                DELETE FROM episodes WHERE series_key = $s;
                """;
            cmd.Parameters.AddWithValue("$s", d.SeriesKey);
            cmd.Parameters.AddWithValue("$plot", (object?)d.Plot ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cast", (object?)d.Cast ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$director", (object?)d.Director ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$genre", (object?)d.Genre ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$backdrop", (object?)d.Backdrop ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$modified", (object?)d.LastModified ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$fetched", d.FetchedAt.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }

        using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT OR REPLACE INTO episodes(key, series_key, season, episode, title, container_ext, duration_s, plot, image, sort)
                VALUES($k, $s, $season, $episode, $title, $ext, $duration, $plot, $image, $sort)
                """;
            var k = insert.Parameters.Add("$k", SqliteType.Text);
            insert.Parameters.AddWithValue("$s", d.SeriesKey);
            var season = insert.Parameters.Add("$season", SqliteType.Integer);
            var episode = insert.Parameters.Add("$episode", SqliteType.Integer);
            var title = insert.Parameters.Add("$title", SqliteType.Text);
            var ext = insert.Parameters.Add("$ext", SqliteType.Text);
            var duration = insert.Parameters.Add("$duration", SqliteType.Integer);
            var plot = insert.Parameters.Add("$plot", SqliteType.Text);
            var image = insert.Parameters.Add("$image", SqliteType.Text);
            var sort = insert.Parameters.Add("$sort", SqliteType.Integer);
            foreach (var e in d.Episodes)
            {
                k.Value = e.Key;
                season.Value = e.Season;
                episode.Value = e.Episode;
                title.Value = e.Title;
                ext.Value = (object?)e.ContainerExt ?? DBNull.Value;
                duration.Value = (object?)e.DurationSeconds ?? DBNull.Value;
                plot.Value = (object?)e.Plot ?? DBNull.Value;
                image.Value = (object?)e.Image ?? DBNull.Value;
                sort.Value = e.Sort;
                insert.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }, ct);

    private static (string From, string Where, string Order, int? Cap) Parts(LibraryQuery q)
    {
        var table = Table(q.Kind);
        var filter = q.Filter is null ? "" : " AND m.search_name LIKE $filter ESCAPE '\\'";
        // DESC puts NULL last in SQLite; the rowid tie-break lets the single-column indexes serve the whole ORDER BY.
        var order = string.Join(", ", SortKeys(q).Select(k => k.Desc ? k.Expr + " DESC" : k.Expr));
        return q.List switch
        {
            LibraryListKind.Category => ($"{table} m", "m.category_key = $cat" + filter, order, null),
            LibraryListKind.All => ($"{table} m", $"m.category_key NOT IN ({Hidden(q.Kind)})" + filter, order, null),
            LibraryListKind.Favorites => ($"{table} m JOIN favorites fv ON fv.kind=$kind AND fv.key=m.key", "1=1" + filter, order, null),
            LibraryListKind.ContinueWatching when q.Kind == ItemKind.Movie => (
                $"{table} m JOIN resume r ON r.kind='movie' AND r.key=m.key", "1=1" + filter, "r.updated_at DESC, m.id",
                LibraryQuery.ContinueLimit),
            LibraryListKind.ContinueWatching => (
                $"""
                 {table} m JOIN (SELECT parent_key AS sk, MAX(updated_at) AS ts FROM resume
                                 WHERE kind='episode' AND parent_key IS NOT NULL GROUP BY parent_key) r ON r.sk = m.key
                 """, "1=1" + filter, "r.ts DESC, m.id", LibraryQuery.ContinueLimit),
            _ => throw new ArgumentOutOfRangeException(nameof(q)),
        };
    }

    /// <summary>The ORDER BY of every list except Continue watching, as (expression, descending) keys ending with the unique id.</summary>
    private static IReadOnlyList<(string Expr, bool Desc)> SortKeys(LibraryQuery q) =>
        q.List == LibraryListKind.Favorites && q.Sort == LibrarySort.Default
            ? [("fv.added_at", false), ("m.id", false)]
            : q.Sort switch
            {
                LibrarySort.Name => [("m.search_name", false), ("m.id", false)],
                LibrarySort.Year => [("m.year", true), ("m.id", true)],
                LibrarySort.Added => [(q.Kind == ItemKind.Movie ? "m.added_at" : "m.last_modified", true), ("m.id", true)],
                _ => [("m.sort", false), ("m.id", false)],
            };

    private static void Bind(SqliteCommand cmd, LibraryQuery q)
    {
        cmd.Parameters.AddWithValue("$kind", q.Kind);
        if (q.List == LibraryListKind.Category)
        {
            cmd.Parameters.AddWithValue("$cat", q.CategoryKey ?? "");
        }

        if (q.Filter is not null)
        {
            cmd.Parameters.AddWithValue("$filter", CatalogRepository.LikePattern(q.Filter));
        }
    }

    private static void Exec(SqliteConnection conn, SqliteTransaction tx, string sql, string kind, string key, string? parent, long now,
        double? position = null, double? duration = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$parent", (object?)parent ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$pos", (object?)position ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dur", (object?)duration ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static string? NullableString(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
