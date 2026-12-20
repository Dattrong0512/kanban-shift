using KanbanShift.Infrastructure.Diagnostics;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Infrastructure.Sqlite;

/// <summary>
/// P-2: one long-lived writer connection, writes serialized through a gate; readers use pooled connections.
/// WAL, busy_timeout=5000, foreign_keys=ON, synchronous=NORMAL.
/// </summary>
public sealed class SqliteDatabase : IAsyncDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private SqliteConnection? _writer;
    private bool _disposed;
    private volatile bool _everOpened;

    public SqliteDatabase(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public string DatabasePath { get; }

    /// <summary>Open a pooled connection for reads. Caller disposes.</summary>
    public async Task<SqliteConnection> OpenReadAsync(CancellationToken ct = default)
    {
        using var wait = RequestTiming.Database();
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        _everOpened = true;
        await ApplyPragmasAsync(c, ct).ConfigureAwait(false);
        return c;
    }

    /// <summary>Run <paramref name="work"/> inside one IMMEDIATE transaction on the single writer connection.</summary>
    public async Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> work, CancellationToken ct = default)
    {
        using (RequestTiming.Database())
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        }
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SqliteConnection c;
            SqliteTransaction transaction;
            using (RequestTiming.Database())
            {
                c = await GetWriterAsync(ct).ConfigureAwait(false);
                transaction = c.BeginTransaction(deferred: false); // BEGIN IMMEDIATE
            }

            using var tx = transaction;
            var result = await work(c, tx).ConfigureAwait(false);
            using (RequestTiming.Database())
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }

            return result;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task WriteAsync(Func<SqliteConnection, SqliteTransaction, Task> work, CancellationToken ct = default) =>
        WriteAsync<bool>(async (c, tx) => { await work(c, tx).ConfigureAwait(false); return true; }, ct);

    private async Task<SqliteConnection> GetWriterAsync(CancellationToken ct)
    {
        if (_writer is not null)
        {
            return _writer;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        var c = new SqliteConnection(_connectionString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        _everOpened = true;
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL;";
            var mode = (string?)await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"SQLite refused WAL mode (got '{mode}').");
            }
        }
        await ApplyPragmasAsync(c, ct).ConfigureAwait(false);
        _writer = c;
        return c;
    }

    private static async Task ApplyPragmasAsync(SqliteConnection c, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Waits (bounded) for an in-flight write so a background task never loses its transaction mid-way; later writes throw.</summary>
    public async ValueTask DisposeAsync()
    {
        var acquired = await _writeGate.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        try
        {
            _disposed = true;
            if (_writer is not null)
            {
                await _writer.DisposeAsync().ConfigureAwait(false);
                _writer = null;
            }
        }
        finally
        {
            if (acquired)
            {
                _writeGate.Release();
            }
        }

        // Touching SqliteConnection when the native library never loaded would throw again (failed start, D31).
        if (_everOpened)
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
