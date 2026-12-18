using System.Text.Json;
using Dapper;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

internal sealed partial class SessionManager : ISessionUsageQuery
{
    private const int UsageEventBatchSize = 200;

    private sealed record UsageSessionRow(
        string Id,
        string Project_Id,
        string? Ticket_Id,
        string Provider_Kind,
        string? Model,
        string? Cli_Session_Id,
        string Workspace_Path,
        string Status,
        string? Usage_Json,
        long Created_At,
        long? Started_At,
        long? Ended_At);

    private sealed record UsageEventRow(string Session_Id, string Payload_Json, long At);

    private sealed record ActivityCountRow(long Running, long Waiting);

    public async Task<IReadOnlyList<SessionUsageRecord>> ListUsageSinceAsync(long sinceUnixMs, CancellationToken ct = default)
    {
        List<UsageSessionRow> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = [.. await c.QueryAsync<UsageSessionRow>(new CommandDefinition(
                """
                SELECT id, project_id, ticket_id, provider_kind, model, cli_session_id, workspace_path, status, usage_json,
                       created_at, started_at, ended_at
                FROM agent_sessions
                WHERE COALESCE(ended_at, started_at, created_at) >= @since
                   OR status IN ('queued', 'starting', 'running', 'awaitingApproval', 'idle')
                ORDER BY created_at, id
                """,
                new
                {
                    since = sinceUnixMs,
                },
                cancellationToken: ct)).ConfigureAwait(false)];

            if (rows.Count == 0)
            {
                return [];
            }

            var turnsBySession = new Dictionary<string, List<SessionTurnUsageRecord>>(StringComparer.Ordinal);
            for (var i = 0; i < rows.Count; i += UsageEventBatchSize)
            {
                var batchIds = rows.Skip(i).Take(UsageEventBatchSize).Select(r => r.Id).ToArray();
                var events = await c.QueryAsync<UsageEventRow>(new CommandDefinition(
                    """
                    SELECT session_id, payload_json, at
                    FROM session_events
                    WHERE session_id IN @ids AND type = 'turnCompleted'
                    ORDER BY session_id, seq
                    """,
                    new
                    {
                        ids = batchIds,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);

                foreach (var evt in events)
                {
                    if (!turnsBySession.TryGetValue(evt.Session_Id, out var list))
                    {
                        list = [];
                        turnsBySession[evt.Session_Id] = list;
                    }

                    list.Add(new SessionTurnUsageRecord(evt.At, ExtractEventUsage(evt.Payload_Json)));
                }
            }

            var results = new List<SessionUsageRecord>(rows.Count);
            foreach (var row in rows)
            {
                var turns = turnsBySession.TryGetValue(row.Id, out var sessionTurns)
                    ? (IReadOnlyList<SessionTurnUsageRecord>)sessionTurns
                    : [];

                results.Add(new SessionUsageRecord(
                    row.Id,
                    row.Project_Id,
                    row.Ticket_Id,
                    KindOf(row.Provider_Kind),
                    row.Model,
                    row.Cli_Session_Id,
                    row.Workspace_Path,
                    StatusOf(row.Status),
                    ParseUsageJson(row.Usage_Json),
                    row.Created_At,
                    row.Started_At,
                    row.Ended_At,
                    turns));
            }

            return results;
        }
    }

    private sealed record ConversationSessionRow(
        string Id,
        string Project_Id,
        string? Ticket_Id,
        string Provider_Kind,
        string? Cli_Session_Id,
        string? Workflow_Step,
        string Workspace_Path,
        string Status,
        long Created_At,
        long? Started_At,
        long? Ended_At);

    public async Task<IReadOnlyList<SessionConversationRecord>> ListRecentConversationsAsync(int limit = 100, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 500);
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<ConversationSessionRow>(new CommandDefinition(
            """
            SELECT id, project_id, ticket_id, provider_kind, cli_session_id, workflow_step, workspace_path, status,
                   created_at, started_at, ended_at
            FROM agent_sessions
            ORDER BY COALESCE(ended_at, started_at, created_at) DESC, id DESC
            LIMIT @limit
            """,
            new
            {
                limit = clamped,
            },
            cancellationToken: ct)).ConfigureAwait(false);
        return
        [
            .. rows.Select(r => new SessionConversationRecord(
                r.Id,
                r.Project_Id,
                r.Ticket_Id,
                KindOf(r.Provider_Kind),
                r.Cli_Session_Id,
                r.Workflow_Step,
                r.Workspace_Path,
                StatusOf(r.Status),
                r.Created_At,
                r.Started_At,
                r.Ended_At)),
        ];
    }

    public async Task<SessionActivityCounts> GetActivityCountsAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<ActivityCountRow>(new CommandDefinition(
            """
            SELECT
                COALESCE(SUM(CASE WHEN status IN ('starting', 'running') THEN 1 ELSE 0 END), 0) AS Running,
                COALESCE(SUM(CASE WHEN status IN ('queued', 'awaitingApproval') THEN 1 ELSE 0 END), 0) AS Waiting
            FROM agent_sessions
            WHERE status IN ('queued', 'starting', 'running', 'awaitingApproval')
            """,
            cancellationToken: ct)).ConfigureAwait(false);

        if (row is null)
        {
            return new SessionActivityCounts(0, 0);
        }

        return new SessionActivityCounts((int)row.Running, (int)row.Waiting);
    }

    private static JsonElement? ParseUsageJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonElement.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement? ExtractEventUsage(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind != JsonValueKind.Null && usage.ValueKind != JsonValueKind.Undefined)
            {
                return usage.Clone();
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
