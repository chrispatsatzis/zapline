using System.Text;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.Core.Search;

/// <summary>
/// Spec §6.8 grouped search within one profile. Uses each kind's FTS index when it is current, otherwise a LIKE scan over
/// <c>search_name</c> (same tokens, same order rules). Hidden categories and separator rows are never returned.
/// Both paths match word starts (review M3); for scripts outside <see cref="WordChars"/> the fallback matches substrings.
/// </summary>
public sealed class SearchRepository(ProfileDatabase db)
{
    public const int CountCap = 1000;

    /// <summary>How many of the best FTS hits (and of the starts-with names) are ranked per kind (review I2).</summary>
    public const int RankWindow = 500;

    /// <summary>
    /// Above this many visible FTS matches a kind skips bm25: bm25 cost is linear in matches ('fi' over 80k movies spent
    /// 107 ms in rank), so broad queries order a cheap window by starts-with, then shorter name, then name.
    /// </summary>
    public const int DefaultBroadMatchThreshold = 2000;

    /// <summary>Settable for tests, so small data can take the broad path.</summary>
    internal int BroadMatchThreshold { get; init; } = DefaultBroadMatchThreshold;

    public Task<SearchResults> SearchAsync(string text, int perGroup, CancellationToken ct)
    {
        if (!SearchQuery.IsSearchable(text))
        {
            return Task.FromResult(SearchResults.Empty(text));
        }

        var tokens = SearchQuery.Tokens(text);
        var exact = string.Join(' ', tokens);
        return db.ReadAsync(conn =>
        {
            // One snapshot for the whole search (review I3): a swap that commits between the generation check and the FTS
            // query would otherwise join the old index's row ids to the new table's rows.
            using var tx = conn.BeginTransaction(deferred: true);
            var groups = new List<SearchGroup>(3);
            var usedIndex = true;
            foreach (var kind in SearchIndex.Kinds)
            {
                ct.ThrowIfCancellationRequested();
                var fts = SearchIndex.IsCurrent(conn, tx, kind);
                usedIndex &= fts;
                var group = Query(conn, tx, kind, tokens, exact, perGroup, fts);
                if (group.Hits.Count > 0)
                {
                    groups.Add(group);
                }
            }

            tx.Commit();
            return new SearchResults(text, groups, usedIndex);
        }, ct);
    }

    /// <summary>
    /// The letters and digits of the scripts the fallback knows (folded: lowercase, no diacritics). A token preceded by any
    /// other character starts a word, as in the index's unicode61 tokenizer (review M3). Scripts outside these ranges fall
    /// back to substring matching.
    /// </summary>
    private const string WordChars = "0-9a-z\u00DF-\u024F\u0370-\u03FF\u0400-\u052F\u0590-\u06FF\u0E00-\u0E7F\u3040-\u9FFF\uAC00-\uD7AF";

    private SearchGroup Query(SqliteConnection conn, SqliteTransaction tx, string kind, IReadOnlyList<string> tokens, string exact, int limit,
        bool fts)
    {
        var source = SearchIndex.Source(kind);
        var (columns, where) = kind switch
        {
            ItemKind.Live => ("c.key, c.name, c.logo, c.category_key, g.name, c.number, NULL",
                "c.is_separator = 0 AND c.category_key NOT IN (SELECT key FROM hidden_categories WHERE kind='live')"),
            _ => ("c.key, c.name, c.poster, c.category_key, g.name, NULL, c.year",
                $"c.category_key NOT IN (SELECT key FROM hidden_categories WHERE kind='{kind}')"),
        };
        var table = SearchIndex.TableName(kind);
        var countLimit = Math.Max(CountCap, BroadMatchThreshold) + 1;
        int? counted = null;
        string from;
        string match;
        string rank;
        string countFrom;
        string countMatch;
        if (fts)
        {
            countFrom = $"{table} JOIN {source} c ON c.id = {table}.rowid";
            countMatch = $"{table} MATCH $match";

            // The capped count runs first (well under a millisecond): it decides whether bm25 is affordable.
            counted = Count(conn, tx, countFrom, countMatch, where, countLimit, tokens, exact, fts);
            var broad = counted > BroadMatchThreshold;

            // Broad prefixes ("fi", "th") match most of a 120k library: ranking and sorting every hit misses the budget.
            // Rank only a bounded window of the best FTS hits, and add the names that start with the query (exact first)
            // through the search_name range, so an exact or starts-with name is never lost behind the window.
            // Above the threshold the window skips bm25: it takes the first RankWindow matches in index (provider) order,
            // which costs no per-match work; the starts-with union below still brings the exact and starts-with names, and
            // the final order puts them first, then shorter names, then by name.
            var window = broad
                ? $"SELECT rowid AS id, 0 AS r FROM {table} WHERE {table} MATCH $match LIMIT {RankWindow}"
                : $"SELECT rowid AS id, rank AS r FROM {table} WHERE {table} MATCH $match ORDER BY rank LIMIT {RankWindow}";
            from = $"""
                (SELECT id, MIN(r) AS r FROM (
                   SELECT id, r FROM ({window})
                   UNION ALL
                   SELECT id, -1e9 FROM (SELECT id FROM {source} WHERE search_name >= $exact AND search_name < $exact || char(1114111)
                                         ORDER BY search_name LIMIT {RankWindow}))
                 GROUP BY id) f
                JOIN {source} c ON c.id = f.id
                """;
            match = "1 = 1";
            rank = broad ? "length(c.search_name), c.search_name" : "f.r";
        }
        else
        {
            from = countFrom = $"{source} c";
            // The plain substring LIKE is the cheap filter; only its candidates pay for the word-start GLOBs.
            match = countMatch = string.Join(" AND ", tokens.Select((_, i) =>
                $"c.search_name LIKE $t{i} ESCAPE '\\' AND (c.search_name GLOB $s{i} OR c.search_name GLOB $w{i})"));
            rank = "c.search_name";
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT {columns} FROM {from} LEFT JOIN categories g ON g.kind = '{kind}' AND g.key = c.category_key
            WHERE {match} AND {where}
            ORDER BY (c.search_name = $exact) DESC, (c.search_name LIKE $prefix ESCAPE '\') DESC, {rank}, c.id
            LIMIT $limit;
            """;
        Bind(cmd, tokens, exact, fts);
        cmd.Parameters.AddWithValue("$limit", limit);
        var hits = new List<SearchHit>(limit);
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                hits.Add(new SearchHit(kind, r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? null : r.GetInt32(6)));
            }
        }

        if (hits.Count == 0)
        {
            return new SearchGroup(kind, hits, 0, false);
        }

        var total = counted ?? Count(conn, tx, countFrom, countMatch, where, CountCap + 1, tokens, exact, fts);
        return new SearchGroup(kind, hits, Math.Min(total, CountCap), total > CountCap);
    }

    private static int Count(SqliteConnection conn, SqliteTransaction tx, string countFrom, string countMatch, string where, int cap,
        IReadOnlyList<string> tokens, string exact, bool fts)
    {
        using var count = conn.CreateCommand();
        count.Transaction = tx;
        count.CommandText = $"SELECT COUNT(*) FROM (SELECT 1 FROM {countFrom} WHERE {countMatch} AND {where} LIMIT {cap})";
        Bind(count, tokens, exact, fts);
        return Convert.ToInt32(count.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Bind(SqliteCommand cmd, IReadOnlyList<string> tokens, string exact, bool fts)
    {
        cmd.Parameters.AddWithValue("$exact", exact);
        cmd.Parameters.AddWithValue("$prefix", Escape(exact) + "%");
        if (fts)
        {
            cmd.Parameters.AddWithValue("$match", SearchQuery.Match(tokens));
            return;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            // Tokens hold letters and digits only, so they need no GLOB escaping.
            cmd.Parameters.AddWithValue("$t" + i, "%" + Escape(tokens[i]) + "%");
            cmd.Parameters.AddWithValue("$s" + i, tokens[i] + "*"); // the name starts with it
            cmd.Parameters.AddWithValue("$w" + i, "*[^" + WordChars + "]" + tokens[i] + "*"); // a later word starts with it
        }
    }

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '%' or '_' or '\\')
            {
                sb.Append('\\');
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }
}
