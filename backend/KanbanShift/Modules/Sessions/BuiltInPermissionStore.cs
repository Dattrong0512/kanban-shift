using Dapper;
using KanbanShift.Infrastructure.Sqlite;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// Per-project storage for switchable built-in D15 permission rules (<c>project_builtin_permissions</c>, owned by Sessions).
/// Missing rows mean the rule is enabled (all ON by default).
/// </summary>
internal sealed class BuiltInPermissionStore(SqliteDatabase db, TimeProvider time)
{
    public async Task<IReadOnlySet<string>> GetDisabledRuleIdsAsync(string projectId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var ids = await c.QueryAsync<string>(new CommandDefinition(
            "SELECT rule_id FROM project_builtin_permissions WHERE project_id = @projectId AND enabled = 0",
            new
            {
                projectId,
            },
            cancellationToken: ct)).ConfigureAwait(false);

        return new HashSet<string>(ids, StringComparer.Ordinal);
    }

    public async Task SetEnabledAsync(string projectId, string ruleId, bool enabled, CancellationToken ct = default)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO project_builtin_permissions(project_id, rule_id, enabled, updated_at)
            VALUES (@projectId, @ruleId, @enabled, @now)
            ON CONFLICT(project_id, rule_id) DO UPDATE SET enabled = excluded.enabled, updated_at = excluded.updated_at
            """,
            new
            {
                projectId,
                ruleId,
                enabled = enabled ? 1 : 0,
                now,
            },
            tx,
            cancellationToken: ct)), ct).ConfigureAwait(false);
    }
}
