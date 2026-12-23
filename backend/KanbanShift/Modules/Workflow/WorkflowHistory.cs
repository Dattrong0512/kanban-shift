using Dapper;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D23: ticket history compares stored text only (requirement, acceptance criteria, plan). Code is always the current workspace.</summary>
internal sealed partial class WorkflowEngine
{
    internal sealed record VersionView(RequirementDto Requirement, string? Plan);
    internal sealed record Comparison(VersionView Before, VersionView After);

    internal async Task<Comparison> CompareAsync(string ticketId, int from, int to, CancellationToken ct) =>
        new(await VersionAsync(ticketId, from, ct).ConfigureAwait(false), await VersionAsync(ticketId, to, ct).ConfigureAwait(false));

    private async Task<VersionView> VersionAsync(string ticketId, int number, CancellationToken ct)
    {
        var requirement = await tickets.VersionAsync(ticketId, number, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("not_found", "Ticket version not found.");
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var plan = await c.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT markdown FROM plans WHERE ticket_id=@ticketId AND ticket_version=@number ORDER BY version DESC LIMIT 1",
            new { ticketId, number }, cancellationToken: ct)).ConfigureAwait(false);
        return new(requirement, plan);
    }
}
