using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Zapline.Core.Storage;

/// <summary>
/// Case-, diacritic- and style-folded text for the channel filter's <c>search_name</c> column (and its input).
/// Compatibility decomposition (NFKD) turns the superscripts, full-width forms and ligatures that playlists use for
/// labels into plain letters (ᵁᴴᴰ to uhd, ³⁸⁴⁰ᴾ to 3840p, ʰᵉᵛᶜ to hevc); small capitals have no decomposition, so
/// they are mapped explicitly.
/// </summary>
public static class TextFold
{
    /// <summary>Bumped whenever <see cref="Fold"/> changes; a catalog folded by an older version is re-folded when it is opened.</summary>
    public const string Version = "2";

    private static readonly Dictionary<char, char> SmallCaps = new()
    {
        ['\u1D00'] = 'a', ['\u0299'] = 'b', ['\u1D04'] = 'c', ['\u1D05'] = 'd', ['\u1D07'] = 'e', ['\uA730'] = 'f',
        ['\u0262'] = 'g', ['\u029C'] = 'h', ['\u026A'] = 'i', ['\u1D0A'] = 'j', ['\u1D0B'] = 'k', ['\u029F'] = 'l',
        ['\u1D0D'] = 'm', ['\u0274'] = 'n', ['\u1D0F'] = 'o', ['\u1D18'] = 'p', ['\uA7AF'] = 'q', ['\u0280'] = 'r',
        ['\uA731'] = 's', ['\u1D1B'] = 't', ['\u1D1C'] = 'u', ['\u1D20'] = 'v', ['\u1D21'] = 'w', ['\u028F'] = 'y',
        ['\u1D22'] = 'z',
    };

    public static string Fold(string text)
    {
        var decomposed = text.Trim().Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                if (SmallCaps.TryGetValue(c, out var plain))
                {
                    sb.Append(plain);
                    continue;
                }

                var lower = char.ToLowerInvariant(c);
                sb.Append(lower == '\u03C2' ? '\u03C3' : lower); // final sigma folds to sigma
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormKC);
    }

    /// <summary>
    /// Re-folds <c>channels.search_name</c> when the stored fold version isn't the current one (a catalog imported
    /// before the fold changed), in batched transactions, and records the version. Runs when a profile database is
    /// opened, on the worker thread that opens it, never on the UI thread.
    /// </summary>
    internal static void EnsureCurrent(SqliteConnection conn)
    {
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT value FROM sync_state WHERE name='fold_version'";
            if (read.ExecuteScalar() as string == Version)
            {
                return;
            }
        }

        var changed = new List<(long Id, string Folded)>();
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT id, name, search_name FROM channels";
            using var r = read.ExecuteReader();
            while (r.Read())
            {
                var folded = Fold(r.GetString(1));
                if (folded != r.GetString(2))
                {
                    changed.Add((r.GetInt64(0), folded));
                }
            }
        }

        StampLiveSearchGeneration(conn); // the index stores search_name, so a re-fold makes it stale
        for (var offset = 0; offset < changed.Count; offset += 5000)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE channels SET search_name = $s WHERE id = $id";
            var s = cmd.Parameters.Add("$s", SqliteType.Text);
            var id = cmd.Parameters.Add("$id", SqliteType.Integer);
            cmd.Prepare();
            foreach (var (rowId, folded) in changed.Skip(offset).Take(5000))
            {
                s.Value = folded;
                id.Value = rowId;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }

        using var record = conn.CreateCommand();
        record.CommandText = "INSERT INTO sync_state(name, value) VALUES('fold_version', $v) ON CONFLICT(name) DO UPDATE SET value=excluded.value";
        record.Parameters.AddWithValue("$v", Version);
        record.ExecuteNonQuery();
    }

    /// <summary>
    /// A new live search generation, written before the first changed row (review M2): a crash part-way leaves the live
    /// index stale, never an index of the old values marked current.
    /// </summary>
    internal static void StampLiveSearchGeneration(SqliteConnection conn)
    {
        using var stamp = conn.CreateCommand();
        stamp.CommandText = "INSERT INTO sync_state(name, value) VALUES($n, $v) ON CONFLICT(name) DO UPDATE SET value = excluded.value";
        stamp.Parameters.AddWithValue("$n", Zapline.Core.Search.SearchKeys.Generation(Zapline.Core.Models.ItemKind.Live));
        stamp.Parameters.AddWithValue("$v", Zapline.Core.Search.SearchKeys.NewGeneration());
        stamp.ExecuteNonQuery();
    }
}
