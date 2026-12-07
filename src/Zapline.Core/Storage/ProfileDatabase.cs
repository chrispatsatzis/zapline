using Microsoft.Data.Sqlite;

namespace Zapline.Core.Storage;

/// <summary>
/// One profile's SQLite file (spec §4.6). Every write goes through <see cref="WriteAsync{T}"/>: one dedicated
/// connection behind a gate, so sync batches, the swap and user-data writes are serialized (spec §4.5).
/// Reads use short-lived pooled connections; WAL lets them run during writes. All work runs off the caller's
/// thread: the UI thread is the render thread and must never block on I/O.
/// </summary>
public sealed class ProfileDatabase : IDisposable
{
    private readonly string _connectionString;
    private readonly string _readerConnectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private SqliteConnection? _writer;
    private volatile bool _disposed;

    public ProfileDatabase(string path)
    {
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        }.ToString();

        // Readers never create the file: a read that runs after the profile was deleted fails instead of leaving a new empty
        // database behind (review I4). Only the writer (InitializeAsync) creates it.
        _readerConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = true,
        }.ToString();
    }

    public string Path { get; }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_writer is not null)
            {
                return;
            }

            await Task.Run(() =>
            {
                var conn = Open();
                try
                {
                    Execute(conn, "PRAGMA journal_mode=WAL; PRAGMA journal_size_limit=67108864;");
                    Migrations.Apply(conn);
                    TextFold.EnsureCurrent(conn);
                    SeparatorFlags.EnsureCurrent(conn);
                }
                catch
                {
                    conn.Dispose();
                    throw;
                }

                _writer = conn;
            }).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task WriteAsync(Action<SqliteConnection> work, CancellationToken ct = default) =>
        WriteAsync<object?>(conn =>
        {
            work(conn);
            return null;
        }, ct);

    public async Task<T> WriteAsync<T>(Func<SqliteConnection, T> work, CancellationToken ct = default)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var writer = _writer ?? throw new InvalidOperationException("InitializeAsync was not called.");
            return await Task.Run(() =>
            {
                try
                {
                    return work(writer);
                }
                catch
                {
                    // A callback that threw mid-transaction must not leave it open for the next write.
                    try
                    {
                        Execute(writer, "ROLLBACK");
                    }
                    catch (SqliteException)
                    {
                        // No transaction was active.
                    }

                    throw;
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Runs <paramref name="work"/> on a pooled reader. Throws <see cref="ObjectDisposedException"/> once disposed.</summary>
    public Task<T> ReadAsync<T>(Func<SqliteConnection, T> work, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var conn = Open(_readerConnectionString);
            return work(conn);
        }, ct);

    /// <summary>
    /// Closes the writer once the write in flight (if any) is done: closing a connection under a running statement
    /// crashes the process at exit. Waits up to 5 s for it; past that the process is going away anyway and the
    /// connection is left for it to reclaim.
    /// </summary>
    public void Dispose()
    {
        _disposed = true; // new writes throw from here on
        var gated = _writeGate.Wait(TimeSpan.FromSeconds(5));
        try
        {
            if (gated)
            {
                _writer?.Dispose();
                _writer = null;
            }
        }
        finally
        {
            if (gated)
            {
                _writeGate.Release();
            }
        }

        using var temp = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(temp);
        using var reader = new SqliteConnection(_readerConnectionString);
        SqliteConnection.ClearPool(reader);
    }

    private SqliteConnection Open() => Open(_connectionString);

    private static SqliteConnection Open(string connectionString)
    {
        var conn = new SqliteConnection(connectionString);
        conn.Open();
        Execute(conn, "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=OFF;");
        return conn;
    }

    /// <summary>True when the file holds a catalog whose sync finished (the <c>sync_state</c> row <c>last_success</c>).</summary>
    public static bool HasSuccessfulSync(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
            using var conn = new SqliteConnection(cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sync_state WHERE name='last_success'";
            return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Deletes the database file and its -wal/-shm companions. Best effort: a locked file is left in place.</summary>
    public static void DeleteFiles(string path)
    {
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // still open elsewhere: the next start's prune (or the next remove) gets it
            }
        }
    }

    internal static void Execute(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
