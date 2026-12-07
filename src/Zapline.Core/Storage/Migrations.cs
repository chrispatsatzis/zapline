using Microsoft.Data.Sqlite;
using Zapline.Core.Models;

namespace Zapline.Core.Storage;

/// <summary>
/// Schema upgrades keyed by <c>PRAGMA user_version</c>. Each step runs in its own transaction. Never edit a shipped
/// step; add a new one. The catalog DDL lives in <see cref="ChannelsTableSql"/> / <see cref="CategoriesTableSql"/>
/// because the sync swap recreates those tables from the same text.
/// </summary>
internal static class Migrations
{
    public const int Latest = 6;

    /// <summary>The v1 shape, kept for the shipped step 1.</summary>
    private static string CategoriesTableV1Sql(string table) => $"""
        CREATE TABLE {table}(
          id INTEGER PRIMARY KEY,
          kind TEXT NOT NULL,
          key TEXT NOT NULL,
          name TEXT NOT NULL,
          sort INTEGER NOT NULL,
          UNIQUE(kind, key))
        """;

    /// <summary>Current shape: v1 plus <c>loaded</c> (0 while a slow sync has not yet delivered the category's channels).</summary>
    public static string CategoriesTableSql(string table) => $"""
        CREATE TABLE {table}(
          id INTEGER PRIMARY KEY,
          kind TEXT NOT NULL,
          key TEXT NOT NULL,
          name TEXT NOT NULL,
          sort INTEGER NOT NULL,
          loaded INTEGER NOT NULL DEFAULT 1,
          UNIQUE(kind, key))
        """;

    /// <summary>The shape up to schema v3, kept for the shipped step 1 (step 4 adds <c>is_separator</c>).</summary>
    internal static string ChannelsTableV3Sql(string table) => $"""
        CREATE TABLE {table}(
          id INTEGER PRIMARY KEY,
          key TEXT NOT NULL UNIQUE,
          category_key TEXT NOT NULL,
          number INTEGER NOT NULL,
          name TEXT NOT NULL,
          search_name TEXT NOT NULL,
          logo TEXT,
          stream_url_or_id TEXT NOT NULL,
          epg_id TEXT,
          ua TEXT,
          referrer TEXT,
          sort INTEGER NOT NULL)
        """;

    /// <summary>Current shape: v3 plus <c>is_separator</c> (provider "## HEADING ##" rows: kept for numbering, hidden from every list).</summary>
    public static string ChannelsTableSql(string table) => $"""
        CREATE TABLE {table}(
          id INTEGER PRIMARY KEY,
          key TEXT NOT NULL UNIQUE,
          category_key TEXT NOT NULL,
          number INTEGER NOT NULL,
          name TEXT NOT NULL,
          search_name TEXT NOT NULL,
          logo TEXT,
          stream_url_or_id TEXT NOT NULL,
          epg_id TEXT,
          ua TEXT,
          referrer TEXT,
          sort INTEGER NOT NULL,
          is_separator INTEGER NOT NULL DEFAULT 0)
        """;

    /// <summary>Recreated by the swap after the staging table is renamed (index names are schema-global).</summary>
    public const string ChannelIndexesSql = """
        CREATE INDEX IF NOT EXISTS ix_channels_category ON channels(category_key, sort);
        CREATE INDEX IF NOT EXISTS ix_channels_number ON channels(number);
        CREATE INDEX IF NOT EXISTS ix_channels_sort ON channels(sort);
        """;

    /// <summary>Spec §4.6 movies (plus <c>search_name</c>, deviation 3). Recreated by the library swap.</summary>
    public static string MoviesTableSql(string table) => $"""
        CREATE TABLE {table}(
          id INTEGER PRIMARY KEY,
          key TEXT NOT NULL UNIQUE,
          category_key TEXT NOT NULL,
          name TEXT NOT NULL,
          search_name TEXT NOT NULL,
          poster TEXT,
          year INTEGER,
          rating REAL,
          container_ext TEXT,
          stream_url_or_id TEXT NOT NULL,
          ua TEXT,
          referrer TEXT,
          added_at INTEGER,
          sort INTEGER NOT NULL)
        """;

    public const string MovieColumns =
        "key, category_key, name, search_name, poster, year, rating, container_ext, stream_url_or_id, ua, referrer, added_at, sort";

    /// <summary>Spec §4.6 series (plus <c>search_name</c>).</summary>
    public static string SeriesTableSql(string table) => $"""
        CREATE TABLE {table}(
          id INTEGER PRIMARY KEY,
          key TEXT NOT NULL UNIQUE,
          category_key TEXT NOT NULL,
          name TEXT NOT NULL,
          search_name TEXT NOT NULL,
          poster TEXT,
          year INTEGER,
          rating REAL,
          last_modified INTEGER,
          sort INTEGER NOT NULL)
        """;

    public const string SeriesColumns = "key, category_key, name, search_name, poster, year, rating, last_modified, sort";

    /// <summary>The shipped step 5's library indexes. Frozen: never change it (step 6 replaces these indexes).</summary>
    private const string LibraryIndexesV5Sql = """
        CREATE INDEX IF NOT EXISTS ix_movies_category ON movies(category_key, sort);
        CREATE INDEX IF NOT EXISTS ix_series_category ON series(category_key, sort);
        """;

    /// <summary>
    /// The library's list indexes (category paging, All in provider order, A–Z, Year, Added/Updated) for one generation.
    /// Built on the sorted copy before the swap, one statement per short write (deviation 4). Index names are
    /// schema-global and follow a renamed table, so consecutive swaps alternate between the suffixes 'a' and 'b'.
    /// </summary>
    public static IReadOnlyList<string> LibraryIndexStatements(string kind, string table, char generation)
    {
        var (prefix, newestColumn, newestName) = kind switch
        {
            ItemKind.Movie => ("ix_movies", "added_at", "added"),
            ItemKind.Series => ("ix_series", "last_modified", "modified"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
        return
        [
            $"CREATE INDEX {prefix}_category_{generation} ON {table}(category_key, sort)",
            $"CREATE INDEX {prefix}_sort_{generation} ON {table}(sort)",
            $"CREATE INDEX {prefix}_name_{generation} ON {table}(search_name)",
            $"CREATE INDEX {prefix}_year_{generation} ON {table}(year)",
            $"CREATE INDEX {prefix}_{newestName}_{generation} ON {table}({newestColumn})",
        ];
    }

    /// <summary>
    /// The generation the next swap of <paramref name="kind"/> builds: the one the live table does not have. Only the live
    /// table counts: a replaced table still waiting for its drop (<c>movies_old</c>) can hold the other suffix (review I1).
    /// </summary>
    public static char NextLibraryIndexGeneration(SqliteConnection conn, string kind)
    {
        var table = kind == ItemKind.Movie ? "movies" : "series";
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'index' AND tbl_name = $t AND name = $n)";
        cmd.Parameters.AddWithValue("$t", table);
        cmd.Parameters.AddWithValue("$n", $"ix_{table}_category_a");
        return (long)cmd.ExecuteScalar()! == 1 ? 'b' : 'a';
    }

    /// <summary>Spec §4.6 epg_channels, plus how many programmes the import kept for it (deviation 3).</summary>
    public static string EpgChannelsTableSql(string table) => $"""
        CREATE TABLE {table}(
          xmltv_id TEXT PRIMARY KEY,
          display_name TEXT NOT NULL,
          normalized_name TEXT NOT NULL,
          programme_count INTEGER NOT NULL DEFAULT 0)
        """;

    /// <summary>Every match key of every display-name of a guide channel (deviation 3).</summary>
    public static string EpgChannelNamesTableSql(string table) => $"""
        CREATE TABLE {table}(
          normalized_name TEXT NOT NULL,
          xmltv_id TEXT NOT NULL,
          PRIMARY KEY(normalized_name, xmltv_id)) WITHOUT ROWID
        """;

    /// <summary>Spec §4.6 programmes; times are unix seconds in the source's UTC (offset applied when read, deviation 1).</summary>
    public static string ProgrammesTableSql(string table) => $"""
        CREATE TABLE {table}(
          xmltv_id TEXT NOT NULL,
          start_utc INTEGER NOT NULL,
          end_utc INTEGER NOT NULL,
          title TEXT NOT NULL,
          description TEXT,
          PRIMARY KEY(xmltv_id, start_utc)) WITHOUT ROWID
        """;

    private static readonly string[] Steps =
    [
        // 1: M2 live catalog + user data + sync state.
        CategoriesTableV1Sql("categories") + ";\n"
        + ChannelsTableV3Sql("channels") + ";\n"
        + ChannelIndexesSql + "\n"
        + """
          CREATE TABLE favorites(kind TEXT NOT NULL, key TEXT NOT NULL, added_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
          CREATE TABLE history(kind TEXT NOT NULL, key TEXT NOT NULL, watched_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
          CREATE TABLE hidden_categories(kind TEXT NOT NULL, key TEXT NOT NULL, PRIMARY KEY(kind, key));
          CREATE TABLE sync_state(name TEXT PRIMARY KEY, value TEXT NOT NULL);
          """,

        // 2: categories know whether their channels have arrived yet (partial first-sync catalogs).
        "ALTER TABLE categories ADD COLUMN loaded INTEGER NOT NULL DEFAULT 1",

        // 3: per-channel playback preferences (aspect-ratio override), keyed by the stable item key like favorites.
        "CREATE TABLE channel_prefs(kind TEXT NOT NULL, key TEXT NOT NULL, aspect TEXT NOT NULL, PRIMARY KEY(kind, key))",

        // 4: provider separator rows are flagged (the one-time backfill of existing catalogs is SeparatorFlags), and a
        // channel can remember "film mode" (repeated-frame removal) next to its aspect override.
        "ALTER TABLE channels ADD COLUMN is_separator INTEGER NOT NULL DEFAULT 0;\n"
        + "ALTER TABLE channel_prefs ADD COLUMN film INTEGER NOT NULL DEFAULT 0",

        // 5 (M3): movies and series (synced for M4), and the TV guide: guide channels, their match keys, programmes
        // and the channel → guide channel map recomputed after every catalog and guide swap.
        MoviesTableSql("movies") + ";\n"
        + SeriesTableSql("series") + ";\n"
        + LibraryIndexesV5Sql + "\n"
        + EpgChannelsTableSql("epg_channels") + ";\n"
        + EpgChannelNamesTableSql("epg_channel_names") + ";\n"
        + ProgrammesTableSql("programmes") + ";\n"
        + "CREATE TABLE channel_epg_map(channel_key TEXT PRIMARY KEY, xmltv_id TEXT NOT NULL)",

        // 6 (M4): user progress (resume, watched), the lazy detail caches (spec §4.5/§4.6, deviation 5), manual guide
        // matches, and the library list indexes under generation names (built before each swap from now on, deviation 4).
        """
        DROP INDEX IF EXISTS ix_movies_category;
        DROP INDEX IF EXISTS ix_series_category;
        CREATE INDEX ix_movies_category_a ON movies(category_key, sort);
        CREATE INDEX ix_movies_sort_a ON movies(sort);
        CREATE INDEX ix_movies_name_a ON movies(search_name);
        CREATE INDEX ix_movies_year_a ON movies(year);
        CREATE INDEX ix_movies_added_a ON movies(added_at);
        CREATE INDEX ix_series_category_a ON series(category_key, sort);
        CREATE INDEX ix_series_sort_a ON series(sort);
        CREATE INDEX ix_series_name_a ON series(search_name);
        CREATE INDEX ix_series_year_a ON series(year);
        CREATE INDEX ix_series_modified_a ON series(last_modified);
        CREATE TABLE resume(kind TEXT NOT NULL, key TEXT NOT NULL, parent_key TEXT, position_s REAL NOT NULL, duration_s REAL,
          updated_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
        CREATE INDEX ix_resume_recent ON resume(kind, updated_at);
        CREATE INDEX ix_resume_parent ON resume(parent_key);
        CREATE TABLE watched(kind TEXT NOT NULL, key TEXT NOT NULL, parent_key TEXT, watched_at INTEGER NOT NULL, PRIMARY KEY(kind, key));
        CREATE INDEX ix_watched_parent ON watched(parent_key);
        CREATE TABLE movie_details(key TEXT PRIMARY KEY, plot TEXT, cast_names TEXT, director TEXT, genre TEXT, duration_s INTEGER,
          backdrop TEXT, release_date TEXT, fetched_at INTEGER NOT NULL);
        CREATE TABLE series_details(series_key TEXT PRIMARY KEY, plot TEXT, cast_names TEXT, director TEXT, genre TEXT, backdrop TEXT,
          last_modified INTEGER, fetched_at INTEGER NOT NULL);
        CREATE TABLE episodes(key TEXT PRIMARY KEY, series_key TEXT NOT NULL, season INTEGER NOT NULL, episode INTEGER NOT NULL,
          title TEXT NOT NULL, container_ext TEXT, duration_s INTEGER, plot TEXT, image TEXT, sort INTEGER NOT NULL);
        CREATE INDEX ix_episodes_series ON episodes(series_key, season, episode);
        CREATE TABLE epg_overrides(channel_key TEXT PRIMARY KEY, xmltv_id TEXT, set_at INTEGER NOT NULL)
        """,
    ];

    public static void Apply(SqliteConnection conn) => Apply(conn, Latest);

    /// <summary>Upgrades to <paramref name="target"/> (tests build older shapes with it; the app always passes Latest).</summary>
    internal static void Apply(SqliteConnection conn, int target)
    {
        var current = UserVersion(conn);
        if (current > Latest)
        {
            throw new SchemaTooNewException(
                $"Profile database schema {current} is newer than this version of Zapline supports ({Latest}).");
        }

        for (var version = current; version < Math.Min(target, Latest); version++)
        {
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = Steps[version] + $";\nPRAGMA user_version = {version + 1};";
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private static long UserVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return (long)cmd.ExecuteScalar()!;
    }
}

/// <summary>A profile database was written by a newer Zapline; this version won't open or change it.</summary>
public sealed class SchemaTooNewException(string message) : InvalidOperationException(message);
