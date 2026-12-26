using Dapper;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D35: the user's own check of each acceptance criterion. Information only: it never blocks Done.</summary>
internal sealed partial class WorkflowEngine
{
    private sealed record ConfirmationRow(string Criterion_Id, long Ticket_Version, string Fingerprint, long Confirmed_At);

    public async Task<AcceptanceStateDto> GetAcceptanceAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        var fingerprint = row?.Workspace_Path is { } path && row.Reason != "ticketRemoved" ? await TryFingerprintAsync(path, ct).ConfigureAwait(false) : null;
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<ConfirmationRow>(new CommandDefinition(
            "SELECT criterion_id, ticket_version, fingerprint, confirmed_at FROM criterion_confirmations WHERE ticket_id = @ticketId ORDER BY criterion_id", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return new AcceptanceStateDto(fingerprint, ticket.Version, [.. rows.Select(r => new CriterionConfirmationDto(r.Criterion_Id, (int)r.Ticket_Version,
            r.Confirmed_At, r.Ticket_Version == ticket.Version && r.Fingerprint == fingerprint))]);
    }

    public async Task<AcceptanceStateDto> ConfirmCriterionAsync(string ticketId, string criterionId, ConfirmCriterionRequest request, CancellationToken ct = default)
    {
        if (!request.Confirmed)
        {
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM criterion_confirmations WHERE ticket_id = @ticketId AND criterion_id = @criterionId", new
                {
                    ticketId,
                    criterionId,
                }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
            return await GetAcceptanceAsync(ticketId, ct).ConfigureAwait(false);
        }

        var state = await GetAcceptanceAsync(ticketId, ct).ConfigureAwait(false);
        var ac = await ReadAcAsync(ticketId, confirmedOnly: false, ticketVersion: state.TicketVersion, ct: ct).ConfigureAwait(false);
        if (ac?.Items.Any(i => i.Key == criterionId) != true)
        {
            throw new WorkflowException("not_found", "That acceptance criterion is not part of the current ticket version.");
        }

        if (state.Fingerprint is null || request.Fingerprint != state.Fingerprint || request.TicketVersion != state.TicketVersion)
        {
            throw new WorkflowException("stale_confirmation", "The code or the ticket changed since you opened this. Check the criterion again.");
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO criterion_confirmations(ticket_id, criterion_id, ticket_version, fingerprint, confirmed_at)
            VALUES (@ticketId, @criterionId, @version, @fingerprint, @now)
            ON CONFLICT(ticket_id, criterion_id) DO UPDATE SET ticket_version = excluded.ticket_version, fingerprint = excluded.fingerprint,
                confirmed_at = excluded.confirmed_at
            """, new
            {
                ticketId,
                criterionId,
                version = state.TicketVersion,
                fingerprint = state.Fingerprint,
                now = Now(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return await GetAcceptanceAsync(ticketId, ct).ConfigureAwait(false);
    }
}
