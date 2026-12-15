using System.Text.Json;
using Dapper;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>Findings UI (D11): resolution ticks for tracking, and the diff of a finding's file in the ticket's workspace.</summary>
internal sealed partial class WorkflowEngine
{
    public async Task<WorkflowDto> MarkFindingAsync(string ticketId, string reviewId, string findingId, bool resolved, CancellationToken ct = default)
    {
        string? findings;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            findings = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT findings_json FROM review_results WHERE id = @reviewId AND ticket_id = @ticketId", new
                {
                    reviewId,
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        var known = findings is not null
                    && JsonSerializer.Deserialize<List<ReviewFindingDto>>(findings, Infrastructure.Events.EventEnvelope.Json)!.Any(f => f.Id == findingId);
        if (!known)
        {
            throw new WorkflowException("not_found", "Finding not found.");
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(resolved
            ? "INSERT INTO finding_marks(review_id, finding_id, resolved_at) VALUES (@reviewId, @findingId, @now) ON CONFLICT DO NOTHING"
            : "DELETE FROM finding_marks WHERE review_id = @reviewId AND finding_id = @findingId", new
            {
                reviewId,
                findingId,
                now = Now(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    public async Task<FileDiff> WorkspaceDiffAsync(string ticketId, string path, CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row?.Workspace_Path is not { } workspace || !Directory.Exists(workspace))
        {
            throw new WorkflowException("no_workspace", "The ticket has no workspace.");
        }

        try
        {
            return await workspaces.FileDiffAsync(workspace, path, ct).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            throw new WorkflowException(ex.Code == "invalid_path" ? "invalid" : ex.Code, ex.Message);
        }
    }
}
