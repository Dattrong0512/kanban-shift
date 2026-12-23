using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D23: ticket history compares stored text only (requirement and acceptance criteria). Only the current plan is kept, so plans are not compared (D16).</summary>
internal sealed partial class WorkflowEngine
{
    internal sealed record VersionView(RequirementDto Requirement);
    internal sealed record Comparison(VersionView Before, VersionView After);

    internal async Task<Comparison> CompareAsync(string ticketId, int from, int to, CancellationToken ct) =>
        new(await VersionAsync(ticketId, from, ct).ConfigureAwait(false), await VersionAsync(ticketId, to, ct).ConfigureAwait(false));

    private async Task<VersionView> VersionAsync(string ticketId, int number, CancellationToken ct)
    {
        var requirement = await tickets.VersionAsync(ticketId, number, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("not_found", "Ticket version not found.");
        return new(requirement);
    }
}
