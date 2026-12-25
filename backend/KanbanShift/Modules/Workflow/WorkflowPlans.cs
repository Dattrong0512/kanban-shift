using System.Text;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow;

/// <summary>D16: plan edits by the user (a new version that waits for approval) and the manual "Export plan to repo".</summary>
internal sealed partial class WorkflowEngine
{
    public const int MaxPlanChars = 100_000;

    /// <summary>
    /// Saves the user's plan as a new version (AC mapping kept from the current plan). It waits for the user's approval.
    /// <paramref name="baseVersion"/> is the version the user edited: a newer plan is never overwritten.
    /// </summary>
    public async Task<WorkflowDto> EditPlanAsync(string ticketId, string markdown, int? baseVersion = null, CancellationToken ct = default)
    {
        var text = (markdown ?? "").Trim();
        if (text.Length == 0 || text.Length > MaxPlanChars)
        {
            throw new WorkflowException("invalid", "The plan must not be empty (at most 100,000 characters).");
        }

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var current = await ReadPlanAsync(ticketId, null, ct).ConfigureAwait(false)
                      ?? throw new WorkflowException("no_plan", "There is no plan to edit yet.");
        if (current.Markdown.Trim() == text)
        {
            throw new WorkflowException("unchanged", "The plan did not change.");
        }

        var mapping = StepContracts.Json(current.AcMapping);
        await ExecuteAsync(ticketId, new PlanEditedCommand(), "planEdited", "user", async (c, tx, _) =>
        {
            var version = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COALESCE(MAX(version), 0) FROM plans WHERE ticket_id = @ticketId",
                new
                {
                    ticketId,
                }, tx, cancellationToken: ct)).ConfigureAwait(false) + 1;
            if (baseVersion is not null)
            {
                var latest = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COALESCE(MAX(version), 0) FROM plans WHERE ticket_id = @ticketId AND status <> 'superseded'", new
                    {
                        ticketId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (latest != baseVersion)
                {
                    throw new WorkflowException("plan_changed", $"The plan is now v{latest}, but you edited v{baseVersion}. Your changes were not saved.");
                }
            }

            // The approved plan stays immutable (trigger); the edit is a new version that replaces it.
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO plans(id, ticket_id, ticket_version, version, markdown, ac_mapping_json, hash, status, created_by, step_run_id, created_at, approved_at)
                VALUES (@id, @ticketId, @ticketVersion, @version, @markdown, @mapping, @hash, 'approved', 'user', NULL, @now, @now)
                """, new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    ticketId,
                    ticketVersion = ticket.Version,
                    version,
                    markdown = text,
                    mapping,
                    hash = StepContracts.Hash(text + "\n" + mapping),
                    now = Now(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await DeleteOlderPlansAsync(c, tx, ticketId, version, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    /// <summary>
    /// D16: only the current plan is stored. Call it in the transaction that inserted <paramref name="version"/>. Plan checks of the
    /// deleted plans go too, except what the review dialogue of this revision still reads: the last verdict (its open findings are
    /// re-checked) and the user's answers.
    /// </summary>
    private static async Task DeleteOlderPlansAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, long version, CancellationToken ct = default)
    {
        await c.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM plans WHERE ticket_id = @ticketId AND version < @version;
            DELETE FROM review_results
            WHERE ticket_id = @ticketId AND kind = 'plan' AND COALESCE(plan_version, 0) < @version
                AND NOT (revision = (SELECT revision FROM ticket_workflow WHERE ticket_id = @ticketId)
                    AND (answers_json IS NOT NULL
                        OR id = (SELECT id FROM review_results
                            WHERE ticket_id = @ticketId AND kind = 'plan' AND effective IN ('passed', 'rejected')
                            ORDER BY created_at DESC, rowid DESC LIMIT 1)));
            """, new
            {
                ticketId,
                version,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
    }

    /// <summary>Writes the current plan into the workspace (a manual act: the file counts in the fingerprint like any edit, D16).</summary>
    public async Task<string> ExportPlanAsync(string ticketId, CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_started", "This ticket has not been started.");
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var plan = await ReadPlanAsync(ticketId, null, ct).ConfigureAwait(false) ?? throw new WorkflowException("no_plan", "There is no plan yet.");
        if (row.Workspace_Path is null || !Directory.Exists(row.Workspace_Path))
        {
            throw new WorkflowException("no_workspace", "The ticket's workspace no longer exists.");
        }

        var safeKey = string.Concat(ticket.IssueKey.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' ? ch : '_'));
        var relative = Path.Combine("docs", "plans", safeKey + ".md");
        if (!PathContainment.TryResolveInsideRoot(row.Workspace_Path, relative, out var full, allowRoot: false))
        {
            throw new WorkflowException("invalid_path", "The plan export path must stay inside the workspace.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (!PathContainment.TryResolveInsideRoot(row.Workspace_Path, relative, out full, allowRoot: false))
        {
            throw new WorkflowException("invalid_path", "The plan export path must stay inside the workspace.");
        }
        var b = new StringBuilder();
        b.Append("# ").Append(ticket.IssueKey).Append(" — ").AppendLine(ticket.Title).AppendLine();
        b.Append("Plan v").Append(plan.Version).Append(" (").Append(plan.Status).Append("), exported by KanbanShift.").AppendLine().AppendLine();
        b.AppendLine(plan.Markdown.Trim());
        if (plan.AcMapping.Count > 0)
        {
            b.AppendLine().AppendLine("## Acceptance criteria");
            foreach (var m in plan.AcMapping)
            {
                b.Append("- ").Append(m.CriterionId).Append(": ").AppendLine(m.Approach);
            }
        }

        await File.WriteAllTextAsync(full, b.ToString().ReplaceLineEndings("\n"), new UTF8Encoding(false), ct).ConfigureAwait(false);
        return relative.Replace('\\', '/');
    }
}
