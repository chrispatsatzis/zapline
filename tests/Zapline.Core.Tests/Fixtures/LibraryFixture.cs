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
}
