using Microsoft.Data.Sqlite;
using Zapline.Core.Storage;

namespace Zapline.Core.Epg;

/// <summary>
/// A channel's guide match as the UI shows it. <paramref name="XmltvId"/> null: no guide. <paramref name="ChoiceMissing"/>: the
/// chosen guide channel is not in the guide now, so the match shown is the automatic one (D9).
/// </summary>
public sealed record GuideMatch(string ChannelKey, string? XmltvId, string? DisplayName, bool IsManual, bool HasProgrammes, bool ChoiceMissing = false);

/// <summary>A guide channel offered by the picker.</summary>
public sealed record GuideChannelChoice(string XmltvId, string DisplayName, bool HasProgrammes, string? NowTitle);

/// <summary>Spec §4.5 manual override per channel (Task 12). Every write is one short transaction on the single writer.</summary>
/// <param name="epg">The profile's guide reads: its <see cref="EpgRepository.Offset"/> shifts the picker's "now" like every other guide read.</param>
public sealed class EpgOverrides(ProfileDatabase db, EpgRepository? epg = null)
{
    public Task<GuideMatch> GetAsync(string channelKey, CancellationToken ct) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.channel_key IS NOT NULL, o.xmltv_id, m.xmltv_id, e.display_name, COALESCE(e.programme_count, 0)
            FROM (SELECT $k AS k) q
            LEFT JOIN epg_overrides o ON o.channel_key = q.k
            LEFT JOIN channel_epg_map m ON m.channel_key = q.k
            LEFT JOIN epg_channels e ON e.xmltv_id = m.xmltv_id
            """;
        cmd.Parameters.AddWithValue("$k", channelKey);
        using var r = cmd.ExecuteReader();
        r.Read();
        var manual = r.GetBoolean(0);
        var mapped = r.IsDBNull(2) ? null : r.GetString(2);
        var chosen = r.IsDBNull(1) ? null : r.GetString(1);
        return new GuideMatch(channelKey, mapped, r.IsDBNull(3) ? null : r.GetString(3), manual, r.GetInt64(4) > 0,
            ChoiceMissing: manual && chosen is not null && chosen != mapped);
    }, ct);

    /// <summary>Chooses a guide channel (null: "No guide") and updates the channel's map row in the same transaction.</summary>
    public Task SetAsync(string channelKey, string? xmltvId, DateTimeOffset now, CancellationToken ct) => db.WriteAsync(conn =>
    {
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO epg_overrides(channel_key, xmltv_id, set_at) VALUES($k, $x, $t);
                DELETE FROM channel_epg_map WHERE channel_key = $k;
                INSERT INTO channel_epg_map(channel_key, xmltv_id)
                  SELECT $k, $x WHERE $x IS NOT NULL
                    AND EXISTS (SELECT 1 FROM epg_channels WHERE xmltv_id = $x)
                    AND EXISTS (SELECT 1 FROM channels WHERE key = $k);
                """;
            cmd.Parameters.AddWithValue("$k", channelKey);
            cmd.Parameters.AddWithValue("$x", (object?)xmltvId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$t", now.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }, ct);

    /// <summary>Back to automatic matching: removes the override and recomputes the map (staged, short publish).</summary>
    public async Task ClearAsync(string channelKey, CancellationToken ct)
    {
        await db.WriteAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM epg_overrides WHERE channel_key = $k";
            cmd.Parameters.AddWithValue("$k", channelKey);
            cmd.ExecuteNonQuery();
        }, ct).ConfigureAwait(false);
        await EpgMap.RecomputeAsync(db, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The picker's list: folded, every token must match the display name; with programmes first, then the exact name, then
    /// shorter names, then by name.
    /// </summary>
    public Task<IReadOnlyList<GuideChannelChoice>> SearchGuideChannelsAsync(string text, DateTimeOffset now, int limit, CancellationToken ct) =>
        db.ReadAsync<IReadOnlyList<GuideChannelChoice>>(conn =>
        {
            // Stored times are source UTC: the shown "now" minus the guide offset is what to look up (like EpgRepository).
            var nowStored = now.ToUnixTimeSeconds() - (long)(epg?.Offset.TotalSeconds ?? 0);
            // The column holds EpgNames.Normalize(name) (no "hd", no punctuation), so the query is tokenised the same way. A token also
            // matches the lower-cased display name, so a half-typed "Two H" still finds "Two HD"; a query that is only noise ("HD")
            // is folded instead.
            var tokens = EpgNames.Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(8).ToList();
            if (tokens.Count == 0 && !string.IsNullOrWhiteSpace(text))
            {
                tokens = TextFold.Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(8).ToList();
            }

            using var cmd = conn.CreateCommand();
            var where = string.Join(" AND ", tokens.Select((_, i) => $"(e.normalized_name LIKE $t{i} ESCAPE '\\' OR lower(e.display_name) LIKE $t{i} ESCAPE '\\')"));
            cmd.CommandText = $"""
                SELECT e.xmltv_id, e.display_name, e.programme_count > 0,
                  (SELECT p.title FROM programmes p WHERE p.xmltv_id = e.xmltv_id AND p.start_utc <= $now AND p.end_utc > $now LIMIT 1)
                FROM epg_channels e
                {(tokens.Count > 0 ? "WHERE " + where : "")}
                ORDER BY e.programme_count > 0 DESC, e.normalized_name = $exact DESC, length(e.normalized_name), e.normalized_name, e.xmltv_id
                LIMIT $limit
                """;
            for (var i = 0; i < tokens.Count; i++)
            {
                cmd.Parameters.AddWithValue("$t" + i, CatalogRepository.LikePattern(tokens[i]));
            }

            // "Channel 7" must list Channel 7 before Channel 17 and 27: exact name first, then shorter names (review C13).
            cmd.Parameters.AddWithValue("$exact", EpgNames.Normalize(text));

            cmd.Parameters.AddWithValue("$now", nowStored);
            cmd.Parameters.AddWithValue("$limit", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<GuideChannelChoice>();
            while (r.Read())
            {
                list.Add(new GuideChannelChoice(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3)));
            }

            return list;
        }, ct);
}
