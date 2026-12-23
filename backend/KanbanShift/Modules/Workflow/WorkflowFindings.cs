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
        ReadWorkspaceAsync(ticketId, async (row, path) =>
        {
            var diffMode = DiffModeOf(mode);
            var resolvedBase = await ResolveEffectiveBaseRefAsync(row, path, diffMode, baseRef, ct).ConfigureAwait(false);
            return await workspaces.DiffSummaryAsync(path, diffMode, resolvedBase, ct).ConfigureAwait(false);
        }, ct);

    public Task<WorkspaceChangesDto> WorkspaceChangesAsync(
        string ticketId,
        string? mode,
        string? baseRef,
        bool includeContent = true,
        IReadOnlyList<string>? paths = null,
        bool force = false,
        CancellationToken ct = default) =>
        ReadWorkspaceAsync(ticketId, async (row, path) =>
        {
            var diffMode = DiffModeOf(mode);
            var resolvedBase = await ResolveEffectiveBaseRefAsync(row, path, diffMode, baseRef, ct).ConfigureAwait(false);
            return await workspaces.ChangesAsync(path, diffMode, resolvedBase, includeContent, paths, force, ct).ConfigureAwait(false);
        }, ct, readCurrentFolder: DiffModeOf(mode) == DiffMode.Current);

    public Task<FileDiff> WorkspaceDiffAsync(string ticketId, string path, string? mode, string? baseRef, bool force = false,
        CancellationToken ct = default) =>
        ReadWorkspaceAsync(ticketId, async (row, root) =>
        {
            var diffMode = DiffModeOf(mode);
            var resolvedBase = await ResolveEffectiveBaseRefAsync(row, root, diffMode, baseRef, ct).ConfigureAwait(false);
            return await workspaces.FileDiffAsync(root, path, diffMode, resolvedBase, force, ct).ConfigureAwait(false);
        }, ct);

    private Task<T> ReadWorkspaceAsync<T>(string ticketId, Func<string, Task<T>> action, CancellationToken ct) =>
        ReadWorkspaceAsync(ticketId, (_, path) => action(path), ct);

    private async Task<T> ReadWorkspaceAsync<T>(string ticketId, Func<Row, string, Task<T>> action, CancellationToken ct,
        bool readCurrentFolder = false)
    {
        var (row, path) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        // Local Branch shares Visual Studio's working folder. Current changes follow its actual checkout.
        if (!readCurrentFolder || row.Workspace_Mode != "localBranch")
        {
            await EnsureTicketBranchAsync(row, path, ct).ConfigureAwait(false);
        }

        return await DeliveryGitAsync(() => action(row, path)).ConfigureAwait(false);
    }

    private async Task<string?> ResolveEffectiveBaseRefAsync(Row row, string workspacePath, DiffMode diffMode, string? baseRef, CancellationToken ct)
    {
        if (diffMode != DiffMode.Base || !string.IsNullOrWhiteSpace(baseRef))
        {
            return baseRef;
        }

        if (!string.IsNullOrWhiteSpace(row.Base_Branch))
        {
            return row.Base_Branch;
        }

        var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(project?.DefaultBaseBranch))
        {
            return await workspaces.DetectDefaultBaseAsync(workspacePath, project.DefaultBaseBranch, ct).ConfigureAwait(false);
        }

        return null;
    }

    private static DiffMode DiffModeOf(string? mode)
    {
        if (string.IsNullOrEmpty(mode) || mode.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            return DiffMode.Current;
        }

        if (mode.Equals("base", StringComparison.OrdinalIgnoreCase))
        {
            return DiffMode.Base;
        }

        throw new WorkflowException("invalid", "Choose working tree or base diff.");
    }
}
