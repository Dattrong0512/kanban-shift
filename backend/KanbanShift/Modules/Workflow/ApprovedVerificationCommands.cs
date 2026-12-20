using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D15: the agent may run a project's approved verification commands (D10) without asking.</summary>
internal sealed class ApprovedVerificationCommands(VerificationCommands commands) : IApprovedCommandSource
{
    public async Task<IReadOnlyList<string>> ApprovedCommandsAsync(string projectId, CancellationToken ct = default) =>
        (await commands.ListAsync(projectId, approvedOnly: true, ct).ConfigureAwait(false)).Select(c => c.Command).ToList();
}
