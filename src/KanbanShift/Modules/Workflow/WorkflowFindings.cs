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

    public async Task<WorkingTreeStatus> WorkspaceStatusAsync(string ticketId, CancellationToken ct)
    {
        var (row, path) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        return await TicketTreeAsync(row, path, ct).ConfigureAwait(false);
    }

    public Task<PublishPreview> WorkspacePublishAsync(string ticketId, CancellationToken ct) =>
        ReadWorkspaceAsync(ticketId, path => workspaces.PublishPreviewAsync(path, ct), ct);

    public Task<DiffSummary> WorkspaceSummaryAsync(string ticketId, string? mode, string? baseRef, CancellationToken ct) =>
        ReadWorkspaceAsync(ticketId, path => workspaces.DiffSummaryAsync(path, DiffModeOf(mode), baseRef, ct), ct);

    public Task<FileDiff> WorkspaceDiffAsync(string ticketId, string path, string? mode, string? baseRef, bool force = false,
        CancellationToken ct = default) =>
        ReadWorkspaceAsync(ticketId, root => workspaces.FileDiffAsync(root, path, DiffModeOf(mode), baseRef, force, ct), ct);

    private async Task<T> ReadWorkspaceAsync<T>(string ticketId, Func<string, Task<T>> action, CancellationToken ct)
    {
        var (row, path) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        await EnsureTicketBranchAsync(row, path, ct).ConfigureAwait(false);
        return await DeliveryGitAsync(() => action(path)).ConfigureAwait(false);
    }

    private static DiffMode DiffModeOf(string? mode) => mode switch
    {
        null or "current" => DiffMode.Current,
        "base" => DiffMode.Base,
        _ => throw new WorkflowException("invalid", "Choose working tree or base diff."),
    };
}
