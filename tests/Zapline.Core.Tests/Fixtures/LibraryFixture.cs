using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>Movies and series written through the real <see cref="LibraryWriter"/> (search_name folded like a sync does).</summary>
internal static class LibraryFixture
{
    public static MovieRecord Movie(string key, string category, long sort, string? name = null, int? year = null, double? rating = null,
        long? added = null, string? ext = "mkv", string? poster = null) =>
        new(key, category, name ?? "Movie " + key, poster, year, rating, ext, key, null, null, added, sort);

    public static SeriesRecord Series(string key, string category, long sort, string? name = null, int? year = null, double? rating = null,
        long? modified = null, string? poster = null) =>
        new(key, category, name ?? "Series " + key, poster, year, rating, modified, sort);

    public static async Task WriteMoviesAsync(ProfileDatabase db, IEnumerable<MovieRecord> movies, params (string Key, string Name)[] categories)
    {
        var writer = new LibraryWriter(db, ItemKind.Movie);
        await writer.BeginAsync(default);
        var sort = 0;
        foreach (var (key, name) in categories)
        {
            await writer.AddCategoryAsync(new CategoryRecord(key, name, sort++, Kind: ItemKind.Movie), default);
        }

        foreach (var movie in movies)
        {
            await writer.AddMovieAsync(movie, default);
        }

        await writer.CommitAsync(new LibraryWriter.CommitOptions(), default);
    }

    public static async Task WriteSeriesAsync(ProfileDatabase db, IEnumerable<SeriesRecord> series, params (string Key, string Name)[] categories)
    {
        var writer = new LibraryWriter(db, ItemKind.Series);
        await writer.BeginAsync(default);
        var sort = 0;
        foreach (var (key, name) in categories)
        {
            await writer.AddCategoryAsync(new CategoryRecord(key, name, sort++, Kind: ItemKind.Series), default);
        }

        foreach (var s in series)
        {
            await writer.AddSeriesAsync(s, default);
        }

        await writer.CommitAsync(new LibraryWriter.CommitOptions(), default);
    }

    public static Task<string?> StateAsync(ProfileDatabase db, string name) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM sync_state WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() as string;
    });

    public static Task<List<string>> IndexNamesAsync(ProfileDatabase db, string table) => db.ReadAsync(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = $t AND name NOT LIKE 'sqlite_autoindex%' ORDER BY name";
        cmd.Parameters.AddWithValue("$t", table);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
        {
            list.Add(r.GetString(0));
        }

        return list;
    });

    public static Task<long> CountAsync(ProfileDatabase db, string table) =>
        db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn, $"SELECT COUNT(*) FROM {table}"));

    /// <summary>
    /// A v5 profile database at the given size, as M3 left the user's: schema by <c>Migrations.Apply(conn, target: 5)</c>,
    /// rows from recursive CTEs inside one transaction (seconds, not minutes). Movies and series carry v5 index names.
    /// </summary>
    public static void CreateVersion5(string path, int channels, int movies, int series, int favorites)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        Migrations.Apply(conn, target: 5);
        using var tx = conn.BeginTransaction();
        ProfileDatabase.Execute(conn, $"""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 479)
            INSERT INTO categories(kind, key, name, sort, loaded) SELECT 'live', 'c' || i, 'Category ' || i, i, 1 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 899)
            INSERT INTO categories(kind, key, name, sort, loaded) SELECT 'movie', 'mc' || i, 'Movies ' || i, i, 1 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 299)
            INSERT INTO categories(kind, key, name, sort, loaded) SELECT 'series', 'sc' || i, 'Series ' || i, i, 1 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {channels - 1})
            INSERT INTO channels(key, category_key, number, name, search_name, stream_url_or_id, sort, is_separator)
              SELECT 'k' || i, 'c' || (i % 480), i + 1, 'Channel ' || i, 'channel ' || i, 'u' || i, i, 0 FROM n;
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {movies - 1})
            INSERT INTO movies(key, category_key, name, search_name, year, stream_url_or_id, sort)
              SELECT 'm' || i, 'mc' || (i % 900), 'Film ' || i, 'film ' || i, CASE WHEN i % 10 = 0 THEN NULL ELSE 1950 + i % 75 END, 'm' || i, i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {series - 1})
            INSERT INTO series(key, category_key, name, search_name, sort) SELECT 's' || i, 'sc' || (i % 300), 'Show ' || i, 'show ' || i, i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {favorites - 1})
            INSERT OR IGNORE INTO favorites(kind, key, added_at) SELECT 'live', 'k' || (i * 7 % {channels}), i FROM n;
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 99)
            INSERT INTO history SELECT 'live', 'k' || i, i FROM n;
            """, tx);
        tx.Commit();
    }

    /// <summary>The 120k-movie list a library sync writes (Task 15 benchmark); <paramref name="seed"/> varies the names per run.</summary>
    public static IEnumerable<MovieRecord> Movies(int count, int seed) =>
        Enumerable.Range(0, count).Select(i => Movie("m" + i, "mc" + (i % 900), i, $"Film {seed} {i}", year: i % 10 == 0 ? null : 1950 + i % 75));

    public static IEnumerable<CategoryRecord> MovieCategories(int count) =>
        Enumerable.Range(0, count).Select(i => new CategoryRecord("mc" + i, "Movies " + i, i, Kind: ItemKind.Movie));
}
