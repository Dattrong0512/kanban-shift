using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>News from the steps of a ticket, and the steps that wait for the user.</summary>
internal sealed class WorkflowNews(SqliteDatabase db) : INewsSource
{
    // Classes, because SQLite does not know the type of a computed column.
    private sealed class MoveRow
    {
        public string Id { get; init; } = "";
        public long At { get; init; }
        public string Ticket_Id { get; init; } = "";
        public string? Provider { get; init; }
        public string From_Col { get; init; } = "";
        public string From_Substate { get; init; } = "";
        public string To_Col { get; init; } = "";
        public string To_Substate { get; init; } = "";
        public string? Reason { get; init; }
    }

    private sealed class DeliveryRow
    {
        public string Id { get; init; } = "";
        public long At { get; init; }
        public string Ticket_Id { get; init; } = "";
        public string? Delivery { get; init; }
    }

    private sealed record StateRow(string Ticket_Id, string Col, string Substate, string? Reason, long Revision, long Updated_At);

    private sealed record AskRow(string Id, string Ticket_Id, string Text, long Created_At);

    public async Task<IReadOnlyList<NewsItem>> NewsAsync(string projectId, long until, int limit, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var filter = new
        {
            projectId,
            until,
            limit,
        };
        // Several moves can have the same millisecond, and an ULID does not keep their order. The row number does.
        var moves = await c.QueryAsync<MoveRow>(new CommandDefinition(
            """
            SELECT printf('move:%016d', t.rowid) AS id, t.at, t.ticket_id, CASE WHEN t.to_col = 'codeReview' THEN w.review_provider WHEN t.to_col IN ('explain', 'plan', 'implement') THEN w.code_provider END AS provider,
                t.from_col, t.from_substate, t.to_col, t.to_substate, t.reason
            FROM workflow_transitions t JOIN ticket_workflow w ON w.ticket_id = t.ticket_id
            WHERE w.project_id = @projectId AND t.at <= @until
            ORDER BY t.at DESC, t.rowid DESC LIMIT @limit
            """, filter, cancellationToken: ct)).ConfigureAwait(false);
        var deliveries = await c.QueryAsync<DeliveryRow>(new CommandDefinition(
            $"""
            SELECT id, at, ticket_id, json_extract(payload_json, '$.delivery') AS delivery FROM events
            WHERE type = '{WorkflowEvents.DeliveryChanged}' AND project_id = @projectId AND ticket_id IS NOT NULL AND at <= @until
                AND json_extract(payload_json, '$.delivery') IN ('committed', 'pushed')
            ORDER BY at DESC, id DESC LIMIT @limit
            """, filter, cancellationToken: ct)).ConfigureAwait(false);
        return
        [
            .. moves.Select(Describe).OfType<NewsItem>(),
            .. deliveries.Select(d => new NewsItem(d.Id, d.At, d.Ticket_Id, null, null, NewsKind.Git, d.Delivery == "pushed" ? "Everything is pushed." : "Everything is committed.")),
        ];
    }

    public async Task<IReadOnlyList<NeedItem>> NeedsAsync(string projectId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var states = await c.QueryAsync<StateRow>(new CommandDefinition(
            """
            SELECT ticket_id, col, substate, reason, revision, updated_at FROM ticket_workflow
            WHERE project_id = @projectId AND substate IN ('awaitingUser', 'blocked', 'interrupted') AND col <> 'done'
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        var asks = await c.QueryAsync<AskRow>(new CommandDefinition(
            """
            SELECT r.id, r.ticket_id, r.text, r.created_at FROM chat_requests r JOIN ticket_workflow w ON w.ticket_id = r.ticket_id
            WHERE w.project_id = @projectId AND r.state = 'asking'
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return
        [
            // A step that the user paused or stopped waits too, but the user knows that.
            .. states.Where(s => s.Reason is not (WorkflowReasons.PausedForChat or WorkflowReasons.Cancelled or WorkflowReasons.FormalRunning))
                .Select(s => new NeedItem($"{s.Ticket_Id}:{s.Col}:{s.Reason}:{s.Revision}", s.Updated_At, s.Ticket_Id, KindOf(s), NeedText(s.Col, s.Reason))),
            .. asks.Select(a => new NeedItem(a.Id, a.Created_At, a.Ticket_Id, NeedKind.Decision, "A chat message wants to change code. Choose when it runs.")),
        ];
    }

    private static NewsItem? Describe(MoveRow m)
    {
        var agent = ProviderWireNames.TryParse(m.Provider, out var provider) ? provider : (ProviderKind?)null;
        NewsItem Item(NewsKind kind, string text, ProviderKind? by = null) => new(m.Id, m.At, m.Ticket_Id, by, null, kind, text);
        if (m.Reason == WorkflowReasons.PausedForChat)
        {
            return Item(NewsKind.Paused, $"{StepName(m.To_Col)} is paused. The chat works now.");
        }

        if (m.To_Substate == "blocked" || m.To_Substate == "interrupted" || IsTestFailure(m.Reason))
        {
            var kind = m.To_Col == "testing" ? NewsKind.Test : NewsKind.Failed;
            return Item(kind, NeedText(m.To_Col, m.Reason), agent);
        }

        if (m.To_Col == "done")
        {
            return m.From_Col == "done" ? null : Item(NewsKind.Finished, "The ticket is done.");
        }

        // Testing and review send the ticket back to Implement when they fail.
        if (m.From_Substate == "running" && m.From_Col is "testing" or "codeReview" && m.To_Col != m.From_Col)
        {
            var passed = m.To_Col != "implement";
            return m.From_Col == "testing"
                ? Item(NewsKind.Test, passed ? "Tests passed." : "Tests failed. The agent fixes the code.")
                : Item(NewsKind.Review, passed ? "Code review passed." : "Code review asked for changes.");
        }

        return m.To_Substate switch
        {
            "running" => Item(NewsKind.Started, $"{StepName(m.To_Col)} started.", agent),
            "awaitingUser" => Item(m.To_Col == "codeReview" ? NewsKind.Review : NewsKind.Finished, NeedText(m.To_Col, m.Reason), agent),
            _ => null,
        };
    }

    private static bool IsTestFailure(string? reason) => reason is WorkflowReasons.TestsFailed or WorkflowReasons.VerificationError
        or WorkflowReasons.TestCauseUnknown or WorkflowReasons.TestEnvironment or WorkflowReasons.TestOutdated;

    private static NeedKind KindOf(StateRow s) => s.Reason switch
    {
        WorkflowReasons.RateLimited => NeedKind.Quota,
        WorkflowReasons.ReviewQuestion => NeedKind.Question,
        _ when IsTestFailure(s.Reason) => NeedKind.TestsFailed,
        _ when s.Substate == "awaitingUser" => NeedKind.Decision,
        _ => NeedKind.Failed,
    };

    private static string NeedText(string column, string? reason) => reason switch
    {
        WorkflowReasons.ConfirmAc => "Confirm the acceptance criteria.",
        WorkflowReasons.ApproveImplementation => "The plan is ready. Approve it or ask for changes.",
        WorkflowReasons.ManualChanges => "Files changed outside a step. Choose what to do.",
        WorkflowReasons.TicketChanged => "The ticket changed in Jira. Read the changes.",
        WorkflowReasons.ReviewQuestion => "The review has a question for you.",
        WorkflowReasons.FormalDecision => "Formal verification needs your decision.",
        WorkflowReasons.TestProtection => "Existing tests changed. Read the changes.",
        WorkflowReasons.TestOutdated => "A test expects the old behavior. Choose: change the test or the code.",
        WorkflowReasons.TestCauseUnknown => "It is not clear why the tests failed.",
        WorkflowReasons.TestEnvironment => "This computer is not ready for the tests.",
        WorkflowReasons.TestsFailed => "Tests failed.",
        WorkflowReasons.VerificationError => "A test command did not start or took too long.",
        WorkflowReasons.NoVerificationCommands => "There is no approved test command.",
        WorkflowReasons.RateLimited => "The usage limit is reached. Try again after the reset.",
        WorkflowReasons.AuthExpired => "The sign-in expired. Sign in again.",
        WorkflowReasons.RetryBudgetExhausted => "The agent tried too many times. Change the request.",
        WorkflowReasons.AppRestarted => $"{StepName(column)} stopped because KanbanShift closed.",
        WorkflowReasons.Cancelled => $"{StepName(column)} was stopped.",
        WorkflowReasons.TicketBusy => "Another agent uses this workspace.",
        WorkflowReasons.BranchChanged => "Another branch is checked out in this workspace.",
        _ when reason is null => $"{StepName(column)} waits for you.",
        _ => $"{StepName(column)} failed.",
    };

    private static string StepName(string column) => column switch
    {
        "explain" => "Explain",
        "plan" => "Plan",
        "planReview" => "Plan review",
        "implement" => "Implement",
        "testing" => "Testing",
        "codeReview" => "Code review",
        "backlog" => "The ticket",
        _ => "The step",
    };
}
