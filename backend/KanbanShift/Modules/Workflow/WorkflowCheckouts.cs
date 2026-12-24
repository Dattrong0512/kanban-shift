using KanbanShift.Infrastructure;
using Dapper;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;

namespace KanbanShift.Modules.Workflow;

internal sealed partial class WorkflowEngine : ICheckoutTickets
{
    private async Task<Row[]> CheckoutRowsAsync(string projectId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return (await c.QueryAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM ticket_workflow WHERE project_id=@projectId AND workspace_path IS NOT NULL AND col <> 'backlog' ORDER BY updated_at DESC",
            new { projectId }, cancellationToken: ct)).ConfigureAwait(false)).ToArray();
    }

    private static bool MatchesCheckout(Row row, string path) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(row.Workspace_Path!)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase);

    async Task<IReadOnlyList<CheckoutUse>> ICheckoutTickets.DescribeAsync(string projectId, IReadOnlyList<CheckoutPlace> places, CancellationToken ct)
    {
        var rows = await CheckoutRowsAsync(projectId, ct).ConfigureAwait(false);
        var result = new List<CheckoutUse>();
        foreach (var place in places)
        {
            var bound = rows.Where(r => MatchesCheckout(r, place.Path)).ToList();
            var row = bound.FirstOrDefault(r => r.Branch == place.Branch || r.Workspace_Mode == "worktree");
            var ticket = row is null ? null : await tickets.GetAsync(row.Ticket_Id, ct).ConfigureAwait(false);
            var busy = bound.Any(r => r.Substate == "running") || await leases.HolderAsync(place.Path, ct).ConfigureAwait(false) is not null
                ? "A session is working here." : null;
            string? tree = null;
            if (row is { Col: "done" } && ticket is not null && !row.State.Skipped.Has(SkippedSteps.Testing | SkippedSteps.CodeReview))
            {
                await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
                tree = await c.ExecuteScalarAsync<string>(new CommandDefinition("""
                    SELECT fingerprint_end FROM review_results WHERE ticket_id=@Id AND revision=@Revision AND ticket_version=@Version
                      AND kind='code' AND effective='passed' ORDER BY created_at DESC LIMIT 1
                    """, new { ticket.Id, ticket.Version, row.Revision }, cancellationToken: ct)).ConfigureAwait(false);
            }

            result.Add(new CheckoutUse(ticket?.Id, ticket?.IssueKey, row?.Branch, row?.Base_Branch, row?.Base_Sha, busy, busy, tree));
        }

        return result;
    }

    private sealed class CheckoutLease(IWorkspaceLeases service) : IAsyncDisposable
    {
        internal List<KeyedResources<SemaphoreSlim>.Lease> Gates { get; } = [];
        internal List<string> Ids { get; } = [];

        public async ValueTask DisposeAsync()
        {
            try
            {
                foreach (var id in Ids)
                {
                    await service.ReleaseAsync(id).ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (var gate in Gates.AsEnumerable().Reverse())
                {
                    gate.Value.Release();
                    gate.Dispose();
                }
            }
        }
    }

    async Task<IAsyncDisposable> ICheckoutTickets.HoldAsync(string projectId, IReadOnlyList<CheckoutHold> folders, CancellationToken ct)
    {
        var hold = new CheckoutLease(leases);
        async Task LockAsync(string key)
        {
            var lease = _locks.Rent(key);
            try
            {
                await lease.Value.WaitAsync(ct).ConfigureAwait(false);
                hold.Gates.Add(lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        try
        {
            await LockAsync("repo:" + projectId).ConfigureAwait(false);
            var rows = await CheckoutRowsAsync(projectId, ct).ConfigureAwait(false);
            var terminals = services?.GetService(typeof(ITerminalsModule)) as ITerminalsModule;
            foreach (var folder in folders.DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
            {
                if (folder.Work == CheckoutWork.EditFiles)
                {
                    continue;
                }

                foreach (var row in rows.Where(r => MatchesCheckout(r, folder.Path)))
                {
                    await LockAsync(row.Ticket_Id).ConfigureAwait(false);
                    if ((await ReadRowAsync(row.Ticket_Id, ct).ConfigureAwait(false))?.Substate == "running"
                        || (folder.Work != CheckoutWork.Commit && terminals?.ListForTicket(row.Ticket_Id, includeEnded: false).Count > 0)
                        || (folder.Work == CheckoutWork.Remove && (await sessions.ListForTicketAsync(row.Ticket_Id, ct).ConfigureAwait(false))
                            .Any(s => s.Status is SessionStatus.Running or SessionStatus.Idle or SessionStatus.Starting or SessionStatus.Queued or SessionStatus.AwaitingApproval)))
                    {
                        throw new WorkspaceException("busy", "Finish or close the active session first.");
                    }
                }

                var id = "git-" + Guid.NewGuid().ToString("N");
                if (await leases.TryAcquireAsync(folder.Path, "session", id, null, ct).ConfigureAwait(false) is not null)
                {
                    throw new WorkspaceException("busy", "The workspace is busy.");
                }

                hold.Ids.Add(id);
            }

            return hold;
        }
        catch
        {
            await hold.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    Task ICheckoutTickets.DeliveryChangedAsync(string ticketId, bool? merged, CancellationToken ct) => RefreshDeliveryAsync(ticketId, ct);

    async Task ICheckoutTickets.WorktreeRemovedAsync(string ticketId, bool branchDeleted, CancellationToken ct)
    {
        if (await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is { } row)
        {
            await SaveCleanupAsync(row, new CleanupResult(row.Workspace_Path, branchDeleted ? row.Branch : null, true, branchDeleted), ct).ConfigureAwait(false);
        }
    }
}
