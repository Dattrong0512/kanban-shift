using Microsoft.Data.Sqlite;

namespace KanbanShift.Infrastructure.Sqlite;

public sealed record SqliteProbeResult(bool Ok, string? Version, bool Fts5, string? Error);

/// <summary>Loads the bundled native SQLite and checks FTS5 on an in-memory database (`doctor`, smoke test).</summary>
public static class SqliteProbe
{
    public static SqliteProbeResult Run()
    {
        try
        {
            using var c = new SqliteConnection("Data Source=:memory:");
            c.Open();
            using var version = c.CreateCommand();
            version.CommandText = "SELECT sqlite_version()";
            var v = version.ExecuteScalar() as string;
            var fts5 = true;
            try
            {
                using var fts = c.CreateCommand();
                fts.CommandText = "CREATE VIRTUAL TABLE probe USING fts5(body); INSERT INTO probe(body) VALUES ('kanban shift'); SELECT count(*) FROM probe WHERE probe MATCH 'shift'";
                fts5 = Convert.ToInt64(fts.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
            }
            catch (SqliteException)
            {
                fts5 = false;
            }

            return new SqliteProbeResult(true, v, fts5, null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or TypeInitializationException or SqliteException)
        {
            return new SqliteProbeResult(false, null, false, (ex.InnerException ?? ex).Message);
        }
    }
}
