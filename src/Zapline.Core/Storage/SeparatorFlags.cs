using Microsoft.Data.Sqlite;
using Zapline.Core.Models;

namespace Zapline.Core.Storage;

/// <summary>
/// Sets <c>channels.is_separator</c> for a catalog imported before the column existed (schema v4 adds it as 0), once,
/// like <see cref="TextFold.EnsureCurrent"/>. New imports compute the flag as they stage each row. Bump
/// <see cref="Version"/> when <see cref="ChannelNames.IsSeparator"/> changes.
/// </summary>
internal static class SeparatorFlags
{
    public const string Version = "1";

    public static void EnsureCurrent(SqliteConnection conn)
    {
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT value FROM sync_state WHERE name='separator_version'";
            if (read.ExecuteScalar() as string == Version)
            {
                return;
            }
        }

        var changed = new List<(long Id, int Flag)>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT id, name, is_separator FROM channels";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                var flag = ChannelNames.IsSeparator(r.GetString(1)) ? 1 : 0;
                if (flag != r.GetInt32(2))
                {
                    changed.Add((r.GetInt64(0), flag));
                }
            }
        }

        if (changed.Count > 0)
        {
            TextFold.StampLiveSearchGeneration(conn); // separators are left out of the live index (review M2)
        }

        for (var offset = 0; offset < changed.Count; offset += 5000)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE channels SET is_separator = $f WHERE id = $id";
            var f = cmd.Parameters.Add("$f", SqliteType.Integer);
            var id = cmd.Parameters.Add("$id", SqliteType.Integer);
            cmd.Prepare();
            foreach (var (rowId, flag) in changed.Skip(offset).Take(5000))
            {
                f.Value = flag;
                id.Value = rowId;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        using var record = conn.CreateCommand();
        record.CommandText = "INSERT INTO sync_state(name, value) VALUES('separator_version', $v) ON CONFLICT(name) DO UPDATE SET value=excluded.value";
        record.Parameters.AddWithValue("$v", Version);
        record.ExecuteNonQuery();
    }
}
