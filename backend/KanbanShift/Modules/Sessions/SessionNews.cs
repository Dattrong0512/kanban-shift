using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

/// <summary>News from the chats: what the agent answered, that it failed or fell asleep, and what it asks to do.</summary>
internal sealed class SessionNews(SqliteDatabase db) : INewsSource
{
    private const int MaxText = 200;

    // A class, because SQLite does not know the type of a computed column.
    private sealed class Row
    {
        public string Id { get; init; } = "";
        public long At { get; init; }
        public string Ticket_Id { get; init; } = "";
        public string Provider_Kind { get; init; } = "";
        public string? Agent_Label { get; init; }
        public string Kind { get; init; } = "";
        public string Text { get; init; } = "";
    }

    private sealed record ApprovalRow(string Id, long Created_At, string Ticket_Id, string? Tool_Name, string Payload_Json);

    public async Task<IReadOnlyList<NewsItem>> NewsAsync(string projectId, long until, int limit, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            $"""
            SELECT * FROM (
                SELECT m.id AS id, m.completed_at AS at, s.ticket_id, s.provider_kind, s.agent_label, 'message' AS kind, substr(m.content, 1, 1000) AS text
                FROM session_messages m JOIN agent_sessions s ON s.id = m.session_id
                WHERE s.project_id = @projectId AND s.ticket_id IS NOT NULL AND s.workflow_step IS NULL
                    AND m.role = 'assistant' AND m.status = 'complete' AND m.completed_at <= @until AND trim(m.content) <> ''
                ORDER BY m.completed_at DESC, m.id DESC LIMIT @limit)
            UNION ALL SELECT * FROM (
                SELECT s.id || ':end' AS id, s.ended_at AS at, s.ticket_id, s.provider_kind, s.agent_label,
                    CASE WHEN s.status = 'failed' THEN 'failed' ELSE 'asleep' END AS kind, COALESCE(s.status_detail, '') AS text
                FROM agent_sessions s
                WHERE s.project_id = @projectId AND s.ticket_id IS NOT NULL AND s.workflow_step IS NULL AND s.ended_at <= @until
                    AND (s.status = 'failed' OR s.status_code = '{SessionStopCodes.Asleep}')
                ORDER BY s.ended_at DESC, s.id DESC LIMIT @limit)
            """, new
            {
                projectId,
                until,
                limit,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => new NewsItem(r.Id, r.At, r.Ticket_Id, SessionManager.KindOf(r.Provider_Kind), r.Agent_Label,
            r.Kind switch
            {
                "message" => NewsKind.Message,
                "failed" => NewsKind.Failed,
                _ => NewsKind.Asleep,
            },
            r.Kind switch
            {
                "message" => FirstLine(r.Text),
                "failed" => r.Text.Length > 0 ? FirstLine(r.Text) : "The chat failed.",
                _ => "The chat sleeps to free memory. The next message wakes it up.",
            }))];
    }

    public async Task<IReadOnlyList<NeedItem>> NeedsAsync(string projectId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<ApprovalRow>(new CommandDefinition(
            """
            SELECT a.id, a.created_at, s.ticket_id, a.tool_name, a.payload_json
            FROM approval_requests a JOIN agent_sessions s ON s.id = a.session_id
            WHERE a.status = 'pending' AND s.project_id = @projectId AND s.ticket_id IS NOT NULL
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => new NeedItem(r.Id, r.Created_At, r.Ticket_Id, NeedKind.Approval,
            "Allow this? " + SessionManager.ToolLabel(r.Tool_Name, r.Payload_Json)))];
    }

    internal static string FirstLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim().TrimStart('#', '*', '-', '>', ' ')).FirstOrDefault(l => l.Length > 0) ?? "";
        return line.Length <= MaxText ? line : line[..(MaxText - 1)].TrimEnd() + "…";
    }
}
