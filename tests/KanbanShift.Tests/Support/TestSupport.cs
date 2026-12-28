using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;

namespace KanbanShift.Tests;

/// <summary>Temporary directory deleted on dispose (outside OneDrive, under %TEMP%).</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        // Short: the terminal daemon puts its socket below it, and macOS allows 103 bytes, of which its private temporary folder takes 57.
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ks-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(Path);
    }
    public string Path { get; }
    public AppPaths AppPaths => new(Path);
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Migrated database in a temp dir.</summary>
public sealed class TestDb : IAsyncDisposable
{
    private readonly TempDir _dir = new();
    public SqliteDatabase Db { get; }
    public TestDb()
    {
        Db = new SqliteDatabase(System.IO.Path.Combine(_dir.Path, "test.db"));
    }
    public static async Task<TestDb> CreateAsync()
    {
        var t = new TestDb();
        await new MigrationRunner(t.Db).MigrateAsync();
        return t;
    }
    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        _dir.Dispose();
    }
}
