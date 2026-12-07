using System.Text.Json;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.Core.Epg;

/// <summary>
/// Guide reads (spec §4.4: always through <c>channel_epg_map</c>). Stored times are source UTC; <see cref="Offset"/>
/// (the profile's guide offset, deviation 1) is subtracted from the query times and added to the results. A
/// programme is assumed to last at most a day, which bounds every range scan on the (xmltv_id, start_utc) key.
/// </summary>
public sealed class EpgRepository(ProfileDatabase db)
{
    private const long MaxLength = 24 * 3600;
    private long _offsetSeconds;

    public ProfileDatabase Database => db;

    /// <summary>The profile's guide offset; the shell sets it when the user changes it. Thread-safe.</summary>
    public TimeSpan Offset
    {
        get => TimeSpan.FromSeconds(Interlocked.Read(ref _offsetSeconds));
        set => Interlocked.Exchange(ref _offsetSeconds, (long)value.TotalSeconds);
    }

    public Task<bool> HasProgrammesAsync(CancellationToken ct) =>
        db.ReadAsync(conn => Rows(conn, "SELECT 1 FROM programmes LIMIT 1", _ => { }).Any(), ct);

    /// <summary>The programme on at <paramref name="now"/> for each of <paramref name="channelKeys"/> that has one.</summary>
    public Task<IReadOnlyDictionary<string, ProgrammeInfo>> GetNowAsync(IReadOnlyCollection<string> channelKeys, DateTimeOffset now,
        CancellationToken ct)
    {
        var offset = Interlocked.Read(ref _offsetSeconds);
        var t = now.ToUnixTimeSeconds() - offset;
        var keys = JsonSerializer.Serialize(channelKeys);
        return db.ReadAsync<IReadOnlyDictionary<string, ProgrammeInfo>>(conn =>
        {
            var result = new Dictionary<string, ProgrammeInfo>(StringComparer.Ordinal);
            foreach (var r in Rows(conn, """
                         SELECT m.channel_key, p.start_utc, p.end_utc, p.title
                         FROM channel_epg_map m
                         JOIN programmes p ON p.xmltv_id = m.xmltv_id AND p.start_utc <= $t AND p.start_utc > $t - $max AND p.end_utc > $t
                         WHERE m.channel_key IN (SELECT value FROM json_each($keys))
                         """, cmd =>
                     {
                         cmd.Parameters.AddWithValue("$t", t);
                         cmd.Parameters.AddWithValue("$max", MaxLength);
                         cmd.Parameters.AddWithValue("$keys", keys);
                     }))
            {
                var p = Info(r, 1, offset, withDescription: false);
                if (!result.TryGetValue(r.GetString(0), out var existing) || p.Start > existing.Start)
                {
                    result[r.GetString(0)] = p;
                }
            }

            return result;
        }, ct);
    }

    public Task<NowNext> GetNowNextAsync(string channelKey, DateTimeOffset now, CancellationToken ct)
    {
        var offset = Interlocked.Read(ref _offsetSeconds);
        var t = now.ToUnixTimeSeconds() - offset;
        return db.ReadAsync(conn =>
        {
            var list = Rows(conn, """
                SELECT p.start_utc, p.end_utc, p.title, p.description
                FROM channel_epg_map m JOIN programmes p ON p.xmltv_id = m.xmltv_id
                WHERE m.channel_key = $k AND p.start_utc > $t - $max AND p.end_utc > $t
                ORDER BY p.start_utc LIMIT 4
                """, cmd =>
            {
                cmd.Parameters.AddWithValue("$k", channelKey);
                cmd.Parameters.AddWithValue("$t", t);
                cmd.Parameters.AddWithValue("$max", MaxLength);
            }).Select(r => Info(r, 0, offset, withDescription: true)).ToList();
            var at = now;
            var current = list.LastOrDefault(p => p.IsOn(at));
            var next = list.FirstOrDefault(p => p.Start > at && (current is null || p.Start >= current.Start));
            return new NowNext(current, next);
        }, ct);
    }

    /// <summary>The channel's programmes overlapping [<paramref name="from"/>, <paramref name="to"/>), by start.</summary>
    public Task<IReadOnlyList<ProgrammeInfo>> GetScheduleAsync(string channelKey, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var offset = Interlocked.Read(ref _offsetSeconds);
        var (f, e) = (from.ToUnixTimeSeconds() - offset, to.ToUnixTimeSeconds() - offset);
        return db.ReadAsync<IReadOnlyList<ProgrammeInfo>>(conn => Rows(conn, """
            SELECT p.start_utc, p.end_utc, p.title, p.description
            FROM channel_epg_map m JOIN programmes p ON p.xmltv_id = m.xmltv_id
            WHERE m.channel_key = $k AND p.start_utc < $to AND p.start_utc > $from - $max AND p.end_utc > $from
            ORDER BY p.start_utc
            """, cmd =>
        {
            cmd.Parameters.AddWithValue("$k", channelKey);
            cmd.Parameters.AddWithValue("$from", f);
            cmd.Parameters.AddWithValue("$to", e);
            cmd.Parameters.AddWithValue("$max", MaxLength);
        }).Select(r => Info(r, 0, offset, withDescription: true)).ToList(), ct);
    }

    /// <summary>The Guide grid's chunk: programmes of <paramref name="channelKeys"/> overlapping the window, by start.</summary>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<ProgrammeInfo>>> GetWindowAsync(IReadOnlyCollection<string> channelKeys,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var offset = Interlocked.Read(ref _offsetSeconds);
        var (f, e) = (from.ToUnixTimeSeconds() - offset, to.ToUnixTimeSeconds() - offset);
        var keys = JsonSerializer.Serialize(channelKeys);
        return db.ReadAsync<IReadOnlyDictionary<string, IReadOnlyList<ProgrammeInfo>>>(conn =>
        {
            var result = new Dictionary<string, List<ProgrammeInfo>>(StringComparer.Ordinal);
            foreach (var r in Rows(conn, """
                         SELECT m.channel_key, p.start_utc, p.end_utc, p.title, p.description
                         FROM channel_epg_map m JOIN programmes p ON p.xmltv_id = m.xmltv_id
                         WHERE m.channel_key IN (SELECT value FROM json_each($keys))
                           AND p.start_utc < $to AND p.start_utc > $from - $max AND p.end_utc > $from
                         ORDER BY m.channel_key, p.start_utc
                         """, cmd =>
                     {
                         cmd.Parameters.AddWithValue("$keys", keys);
                         cmd.Parameters.AddWithValue("$from", f);
                         cmd.Parameters.AddWithValue("$to", e);
                         cmd.Parameters.AddWithValue("$max", MaxLength);
                     }))
            {
                var key = r.GetString(0);
                if (!result.TryGetValue(key, out var list))
                {
                    result[key] = list = [];
                }

                list.Add(Info(r, 1, offset, withDescription: true));
            }

            return result.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<ProgrammeInfo>)kv.Value, StringComparer.Ordinal);
        }, ct);
    }

    private static ProgrammeInfo Info(SqliteDataReader r, int first, long offset, bool withDescription) => new(
        DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(first) + offset),
        DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(first + 1) + offset),
        r.GetString(first + 2),
        withDescription && !r.IsDBNull(first + 3) ? r.GetString(first + 3) : null);

    private static IEnumerable<SqliteDataReader> Rows(SqliteConnection conn, string sql, Action<SqliteCommand> bind)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        bind(cmd);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            yield return r;
        }
    }
}
