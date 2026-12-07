using System.Text;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;

namespace Zapline.Core.Storage;

/// <summary>
/// Spec §3.3 ICatalogRepository + IUserDataRepository (live subset). Every query is paged or bounded; hidden
/// categories are filtered in SQL (spec §4.1). All methods run off the caller's thread.
/// </summary>
public sealed class CatalogRepository(ProfileDatabase db)
{
    private const string HiddenLive = "SELECT key FROM hidden_categories WHERE kind='live'";

    public ProfileDatabase Database => db;

    public Task<IReadOnlyList<CategorySummary>> GetCategoriesAsync(CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT g.key, g.name, COUNT(c.id), g.loaded
            FROM categories g LEFT JOIN channels c ON c.category_key = g.key AND c.is_separator = 0
            WHERE g.kind='live' AND g.key NOT IN ({HiddenLive})
            GROUP BY g.id ORDER BY g.sort
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<CategorySummary>();
        while (r.Read())
        {
            list.Add(new CategorySummary(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3) != 0));
        }

        return (IReadOnlyList<CategorySummary>)list;
    }, ct);

    /// <summary>Channels per category key (hidden or not): what a refresh uses to schedule the biggest categories first.</summary>
    public Task<IReadOnlyDictionary<string, int>> GetCategoryCountsAsync(CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT category_key, COUNT(*) FROM channels GROUP BY category_key";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        while (r.Read())
        {
            map[r.GetString(0)] = r.GetInt32(1);
        }

        return (IReadOnlyDictionary<string, int>)map;
    }, ct);

    public Task<int> CountAsync(ChannelQuery query, CancellationToken ct) => db.ReadAsync(conn =>
    {
        var (from, where, _, limit) = Parts(query);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = limit is null
            ? $"SELECT COUNT(*) FROM {from} WHERE {where}"
            : $"SELECT MIN(COUNT(*), {limit}) FROM {from} WHERE {where}";
        Bind(cmd, query);
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }, ct);

    public Task<IReadOnlyList<ChannelSummary>> GetPageAsync(ChannelQuery query, int offset, int limit, CancellationToken ct) =>
        db.ReadAsync(conn =>
        {
            offset = Math.Max(0, offset);
            limit = Math.Max(0, limit);
            var (from, where, order, cap) = Parts(query);
            if (cap is int max)
            {
                limit = Math.Max(0, Math.Min(limit, max - offset));
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT c.key, c.number, c.name, c.logo, c.category_key,
                       EXISTS(SELECT 1 FROM favorites f WHERE f.kind='live' AND f.key=c.key)
                FROM {from} WHERE {where} ORDER BY {order} LIMIT $limit OFFSET $offset
                """;
            Bind(cmd, query);
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$offset", offset);
            using var r = cmd.ExecuteReader();
            var list = new List<ChannelSummary>(limit);
            while (r.Read())
            {
                list.Add(new ChannelSummary(r.GetString(0), r.GetInt32(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.GetString(4), r.GetBoolean(5)));
            }

            return (IReadOnlyList<ChannelSummary>)list;
        }, ct);

    /// <summary>Position of <paramref name="key"/> in the list, or -1.</summary>
    public Task<int> IndexOfAsync(ChannelQuery query, string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        var (from, where, order, cap) = Parts(query);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT rn FROM (SELECT c.key AS k, ROW_NUMBER() OVER (ORDER BY {order}) - 1 AS rn FROM {from} WHERE {where})
            WHERE k = $key
            """;
        Bind(cmd, query);
        cmd.Parameters.AddWithValue("$key", key);
        var result = cmd.ExecuteScalar();
        var index = result is null or DBNull ? -1 : Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
        return cap is int max && index >= max ? -1 : index;
    }, ct);

    public Task<ChannelPlayInfo?> GetChannelAsync(string key, CancellationToken ct) =>
        GetPlayInfo("c.key = $v AND c.is_separator = 0", key, ct);

    /// <summary>Number entry (spec §5.7): the first visible channel with that number.</summary>
    public Task<ChannelPlayInfo?> GetChannelByNumberAsync(int number, CancellationToken ct) =>
        GetPlayInfo($"c.number = $v AND c.is_separator = 0 AND c.category_key NOT IN ({HiddenLive})", number, ct);

    public Task<bool> IsFavoriteAsync(string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM favorites WHERE kind='live' AND key=$key)";
        cmd.Parameters.AddWithValue("$key", key);
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
    }, ct);

    public Task SetFavoriteAsync(string key, bool favorite, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = favorite
            ? "INSERT OR IGNORE INTO favorites(kind, key, added_at) VALUES('live', $key, $now)"
            : "DELETE FROM favorites WHERE kind='live' AND key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }, ct);

    /// <summary>
    /// A channel's remembered playback prefs live in one <c>channel_prefs</c> row: the aspect override ('auto' while only film
    /// mode is remembered) and film mode. A row that holds neither is deleted.
    /// </summary>
    private const string AutoAspect = "auto";

    /// <summary>The remembered aspect-ratio override of a live channel (<c>null</c> when none: Auto).</summary>
    public Task<string?> GetAspectAsync(string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT aspect FROM channel_prefs WHERE kind='live' AND key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() is string aspect && aspect != AutoAspect ? aspect : null;
    }, ct);

    /// <summary>Remembers a channel's aspect override; <c>null</c> (Auto) forgets it (the row stays while film mode is remembered).</summary>
    public Task SetAspectAsync(string key, string? aspect, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO channel_prefs(kind, key, aspect) VALUES('live', $key, $aspect)
            ON CONFLICT(kind, key) DO UPDATE SET aspect = excluded.aspect
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$aspect", aspect ?? AutoAspect);
        cmd.ExecuteNonQuery();
        DeleteEmptyPrefs(conn, key);
    }, ct);

    /// <summary>Whether film mode (repeated-frame removal) is remembered for a live channel.</summary>
    public Task<bool> GetFilmModeAsync(string key, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT film FROM channel_prefs WHERE kind='live' AND key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() is long film && film != 0;
    }, ct);

    public Task SetFilmModeAsync(string key, bool on, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO channel_prefs(kind, key, aspect, film) VALUES('live', $key, 'auto', $film)
            ON CONFLICT(kind, key) DO UPDATE SET film = excluded.film
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$film", on ? 1 : 0);
        cmd.ExecuteNonQuery();
        DeleteEmptyPrefs(conn, key);
    }, ct);

    private static void DeleteEmptyPrefs(SqliteConnection conn, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM channel_prefs WHERE kind='live' AND key=$key AND aspect='auto' AND film=0";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }

    public Task RecordHistoryAsync(string key, DateTimeOffset at, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO history(kind, key, watched_at) VALUES('live', $key, $at)
            ON CONFLICT(kind, key) DO UPDATE SET watched_at = excluded.watched_at
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$at", at.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
    }, ct);

    public Task SetCategoryHiddenAsync(string key, bool hidden, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = hidden
            ? "INSERT OR IGNORE INTO hidden_categories(kind, key) VALUES('live', $key)"
            : "DELETE FROM hidden_categories WHERE kind='live' AND key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.ExecuteNonQuery();
    }, ct);

    public Task<string?> GetStateAsync(string name, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM sync_state WHERE name=$n";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() as string;
    }, ct);

    public Task SetStateAsync(string name, string value, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO sync_state(name, value) VALUES($n, $v) ON CONFLICT(name) DO UPDATE SET value=excluded.value";
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }, ct);

    /// <summary>Escapes LIKE wildcards; the pattern is used with ESCAPE '\'.</summary>
    internal static string LikePattern(string filter)
    {
        var folded = TextFold.Fold(filter);
        var sb = new StringBuilder(folded.Length + 2).Append('%');
        foreach (var ch in folded)
        {
            if (ch is '%' or '_' or '\\')
            {
                sb.Append('\\');
            }

            sb.Append(ch);
        }

        return sb.Append('%').ToString();
    }

    private Task<ChannelPlayInfo?> GetPlayInfo(string predicate, object value, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT c.key, c.number, c.name, c.logo, c.category_key, c.stream_url_or_id, c.ua, c.referrer
            FROM channels c WHERE {predicate} ORDER BY c.sort, c.id LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$v", value);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new ChannelPlayInfo(r.GetString(0), r.GetInt32(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7))
            : null;
    }, ct);

    private static (string From, string Where, string Order, int? Limit) Parts(ChannelQuery q)
    {
        var filter = " AND c.is_separator = 0" + (q.Filter is null ? "" : " AND c.search_name LIKE $filter ESCAPE '\\'");
        return q.Kind switch
        {
            ChannelListKind.Category => ("channels c", "c.category_key = $cat" + filter, "c.sort, c.id", null),
            ChannelListKind.All => ("channels c", $"c.category_key NOT IN ({HiddenLive})" + filter, "c.sort, c.id", null),
            ChannelListKind.Favorites => ("channels c JOIN favorites fv ON fv.kind='live' AND fv.key=c.key", "1=1" + filter,
                "fv.added_at, c.sort, c.id", null),
            ChannelListKind.Recent => ("channels c JOIN history h ON h.kind='live' AND h.key=c.key", "1=1" + filter,
                "h.watched_at DESC, c.id", ChannelQuery.RecentLimit),
            _ => throw new ArgumentOutOfRangeException(nameof(q)),
        };
    }

    private static void Bind(SqliteCommand cmd, ChannelQuery q)
    {
        if (q.Kind == ChannelListKind.Category)
        {
            cmd.Parameters.AddWithValue("$cat", q.CategoryKey ?? "");
        }

        if (q.Filter is not null)
        {
            cmd.Parameters.AddWithValue("$filter", LikePattern(q.Filter));
        }
    }
}
