using Dapper;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

internal sealed partial class WorkflowEngine
{
    internal sealed record VersionView(RequirementDto Requirement, string? Plan, string? Tree);
    internal sealed record Comparison(VersionView Before, VersionView After, string? Patch, string? Warning);

    internal async Task<Comparison> CompareAsync(string ticketId, int from, int to, CancellationToken ct)
    {
        var before = await VersionAsync(ticketId, from, ct).ConfigureAwait(false);
        var after = await VersionAsync(ticketId, to, ct).ConfigureAwait(false);
        if (before.Tree is null || after.Tree is null)
        {
            return new(before, after, null, "Both versions need a completed code review to compare code.");
        }

        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row?.Workspace_Path is not { } path || !Directory.Exists(path))
        {
            return new(before, after, null, "The workspace is no longer available.");
        }

        try
        {
            var patch = await workspaces.CompareTreesAsync(path, before.Tree, after.Tree, ct).ConfigureAwait(false);
            return patch.Length > 1_000_000 || patch.Count(c => c == '\n') > 5000
                ? new(before, after, null, "Code diff exceeds 1 MB or 5,000 lines.")
                : new(before, after, redactor.Redact(patch), null);
        }
        catch (WorkspaceException)
        {
            return new(before, after, null, "The Git tree snapshots are no longer available.");
        }
    }

    private async Task<VersionView> VersionAsync(string ticketId, int number, CancellationToken ct)
    {
        var requirement = await tickets.VersionAsync(ticketId, number, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("not_found", "Ticket version not found.");
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var args = new { ticketId, number };
        var plan = await c.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT markdown FROM plans WHERE ticket_id=@ticketId AND ticket_version=@number ORDER BY version DESC LIMIT 1",
            args, cancellationToken: ct)).ConfigureAwait(false);
        var tree = await c.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT r.fingerprint_end FROM review_results r JOIN step_runs s ON s.id=r.step_run_id
            WHERE r.ticket_id=@ticketId AND r.ticket_version=@number AND r.kind='code' AND s.status='succeeded'
            ORDER BY r.rowid DESC LIMIT 1
            """, args, cancellationToken: ct)).ConfigureAwait(false);
        return new(requirement, plan, tree);
    }
}
