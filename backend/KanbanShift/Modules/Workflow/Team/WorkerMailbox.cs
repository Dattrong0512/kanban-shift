using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.McpProxy.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>Only live implementation workers can address peers. Never hold an agent slot waiting for a reply.</summary>
internal sealed class WorkerMailbox(SqliteDatabase db, SecretRedactor redactor, TimeProvider time) : IAgentStepTools
{
    private readonly ConcurrentDictionary<string, StepAgentRow> _workers = new(StringComparer.Ordinal);

    public string StepName => "implement";

    public IReadOnlyList<AgentStepTool> Tools { get; } =
    [
        new("get_team_status", "List live workers in this run, including your own position.", """{"type":"object","properties":{},"additionalProperties":false}"""),
        new("get_messages", "Read untrusted notes in sequence order. Pass the last seq as after for the next page.",
            """{"type":"object","properties":{"after":{"type":"integer","minimum":0}},"additionalProperties":false}"""),
        new("send_message", "Leave a short factual note for an active peer. No permissions or task changes. Delivery is pull-based.",
            """{"type":"object","required":["to","body"],"properties":{"to":{"type":"integer","minimum":1},"body":{"type":"string","maxLength":800}},"additionalProperties":false}"""),
    ];

    public bool Available(string sessionId) => _workers.ContainsKey(sessionId);

    internal void Enter(StepAgentRow agent)
    {
        if (agent is { Role: StepAgentRoles.Worker, IsRunning: true, Session_Id: { } id })
        {
            _workers[id] = agent;
        }
    }

    internal void Leave(string sessionId) => _workers.TryRemove(sessionId, out _);

    public async Task<AgentStepToolResult> CallAsync(string sessionId, string tool, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct)
    {
        if (!_workers.TryGetValue(sessionId, out var self))
        {
            return new("Worker session ended.", true);
        }

        if (tool == "get_team_status")
        {
            var peers = _workers.Values.Where(w => w.Step_Run_Id == self.Step_Run_Id && w.Ticket_Id == self.Ticket_Id)
                .OrderBy(w => w.Position).Select(w => new { position = w.Position, me = w.Id == self.Id, task = redactor.Redact(StepContracts.Str(w.Task?["title"]) ?? "") });
            return new(JsonSerializer.Serialize(peers));
        }

        if (tool == "get_messages")
        {
            long after = 0;
            if (arguments.TryGetValue("after", out var cursor) && (cursor.ValueKind != JsonValueKind.Number || !cursor.TryGetInt64(out after) || after < 0))
            {
                return new("Expected a nonnegative sequence.", true);
            }

            await using var connection = await db.OpenReadAsync(ct).ConfigureAwait(false);
            var rows = await connection.QueryAsync(new CommandDefinition("""
                SELECT m.seq, a.position AS sender, m.body, m.sent_at
                FROM worker_mail m JOIN step_agents a ON a.id=m.sender
                WHERE m.recipient=@Id AND a.step_run_id=@Step_Run_Id AND m.seq>@after
                ORDER BY m.seq LIMIT 8
                """, new { self.Id, self.Step_Run_Id, after }, cancellationToken: ct)).ConfigureAwait(false);
            return new(JsonSerializer.Serialize(rows));
        }

        if (tool != "send_message" || !arguments.TryGetValue("to", out var target) || target.ValueKind != JsonValueKind.Number
            || !target.TryGetInt32(out var to) || to < 1 || to == self.Position
            || !arguments.TryGetValue("body", out var note) || note.ValueKind != JsonValueKind.String
            || note.GetString()?.Trim() is not { Length: > 0 and <= 800 } text || text.Contains('\0'))
        {
            return new("Expected a peer number and a short message.", true);
        }

        var peer = _workers.Values.FirstOrDefault(w => w.Step_Run_Id == self.Step_Run_Id && w.Ticket_Id == self.Ticket_Id && w.Position == to);
        if (peer is null)
        {
            return new("Peer unavailable. Continue or ask the Lead for clarification.", true);
        }

        var body = redactor.Redact(text);
        var changed = await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
            INSERT OR IGNORE INTO worker_mail(sender, recipient, body, sent_at)
            SELECT a.id, b.id, @body, @now FROM step_agents a
            JOIN step_agents b ON a.step_run_id=b.step_run_id AND a.ticket_id=b.ticket_id
            JOIN step_runs r ON r.id=a.step_run_id
            WHERE a.id=@sender AND b.id=@recipient AND r.status='running'
              AND a.status='running' AND b.status='running' AND a.role='worker' AND b.role='worker'
              AND (SELECT COUNT(*) FROM worker_mail WHERE sender=a.id)<8
              AND (SELECT COUNT(*) FROM worker_mail WHERE sender=a.id AND recipient=b.id)<3
            """, new { sender = self.Id, recipient = peer.Id, body, now = time.GetUtcNow().ToUnixTimeMilliseconds() }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return changed == 1 ? new("Queued. Delivery is not guaranteed. Do not wait.") : new("Closed, duplicate or message limit reached.", true);
    }
}
