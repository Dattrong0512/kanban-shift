using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;

namespace KanbanShift.Infrastructure.Sqlite;

public sealed class MigrationChecksumException(string message) : Exception(message);

public sealed record Migration(int Version, string Name, string Sql, string Checksum);

/// <summary>
/// Embedded NNNN_name.sql migrations (D21), each applied in its own transaction and recorded in
/// schema_migrations(version, name, checksum, applied_at). An applied migration whose checksum changed
/// stops startup with a clear error. Re-running is a no-op (idempotent).
/// </summary>
public sealed partial class MigrationRunner(SqliteDatabase db)
{
    public static IReadOnlyList<Migration> LoadEmbedded(Assembly? assembly = null)
    {
        assembly ??= typeof(MigrationRunner).Assembly;
        var list = new List<Migration>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var m = FileName().Match(name);
            if (!m.Success)
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sql = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
            list.Add(new Migration(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups[2].Value, sql, Checksum(sql)));
        }
        list.Sort((a, b) => a.Version.CompareTo(b.Version));
        for (var i = 1; i < list.Count; i++)
        {
            if (list[i].Version == list[i - 1].Version)
            {
                throw new InvalidOperationException($"Duplicate migration version {list[i].Version}.");
            }
        }

        return list;
    }

    public static string Checksum(string sql) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));

    /// <returns>Versions applied in this run.</returns>
    public async Task<IReadOnlyList<int>> MigrateAsync(IReadOnlyList<Migration>? migrations = null, CancellationToken ct = default)
    {
        migrations ??= LoadEmbedded();
        await db.WriteAsync(async (c, tx) =>
            await c.ExecuteAsync(new CommandDefinition(
                """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version    INTEGER PRIMARY KEY,
                    name       TEXT    NOT NULL,
                    checksum   TEXT    NOT NULL,
                    applied_at INTEGER NOT NULL
                ) STRICT;
                """, transaction: tx, cancellationToken: ct)).ConfigureAwait(false), ct).ConfigureAwait(false);

        Dictionary<long, string> applied;
        await using (var r = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            applied = (await r.QueryAsync<(long Version, string Checksum)>("SELECT version, checksum FROM schema_migrations").ConfigureAwait(false))
                .ToDictionary(x => x.Version, x => x.Checksum);
        }

        var ran = new List<int>();
        foreach (var m in migrations)
        {
            if (applied.TryGetValue(m.Version, out var existing))
            {
                if (!string.Equals(existing, m.Checksum, StringComparison.Ordinal))
                {
                    throw new MigrationChecksumException(
                        $"Migration {m.Version:D4}_{m.Name} was modified after it was applied (checksum {existing[..12]}… ≠ {m.Checksum[..12]}…). " +
                        "Applied migrations are immutable: add a new migration instead.");
                }

                continue;
            }
            await db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(new CommandDefinition(m.Sql, transaction: tx, cancellationToken: ct)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO schema_migrations(version, name, checksum, applied_at) VALUES (@v, @n, @c, @t)",
                    new
                    {
                        v = m.Version,
                        n = m.Name,
                        c = m.Checksum,
                        t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    },
                    tx, cancellationToken: ct)).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            ran.Add(m.Version);
        }
        return ran;
    }

    [GeneratedRegex(@"(?:^|[/.])(\d{4})_([A-Za-z0-9_]+)\.sql$")]
    private static partial Regex FileName();
}
