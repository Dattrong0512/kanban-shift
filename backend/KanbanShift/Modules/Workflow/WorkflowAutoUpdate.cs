using Dapper;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow;

/// <summary>D23: plans a waiting ticket version on the user's standing choice (Auto plan or Auto change code), or says why it waits.</summary>
internal sealed partial class WorkflowEngine
{
    private sealed record UpdateHistory(string Cause, long Question);

    /// <summary>Starts planning the newest ticket version. Returns why it waits, or null when it started or nothing waits any more.</summary>
    internal async Task<string?> StartUpdateAsync(string ticketId, WatchStatus watch, CancellationToken ct)
    {
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
        if (row is null || ticket is null || !WorkflowDecider.HasUpdate(row.State))
        {
            return null;
        }

        if (await UpdateProblemAsync(row, ticket, watch, ct).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        var now = Now();
        var ac = ticket.AcceptanceCriteria.Where(a => a.State != "removed").Select(a => new AcItemDto(a.Key, a.Text)).ToList();
        try
        {
            await ExecuteAsync(ticketId, new AutoPlanCommand(ticket.Version, watch.AutoWrite), "watch", "system", async (c, tx, current) =>
            {
                // The setting, the daily limit and the version are checked again in the transaction that starts the plan.
                var allowed = await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE ticket_watch SET runs=CASE WHEN day=@day THEN runs+1 ELSE 1 END,day=@day
                    WHERE ticket_id=@ticketId AND mode='auto' AND auto_write=@AutoWrite AND (day<>@day OR runs<daily_limit)
                      AND (auto_write=1 OR (pending_version=@Version AND ready_at<=@now))
                    """, new { ticketId, watch.AutoWrite, ticket.Version, day = now / 86400000, now }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (allowed != 1 || current.Revision != row.Revision || current.Pending_Ticket_Version != row.Pending_Ticket_Version)
                {
                    throw new WorkflowException("watch_deferred", "Waiting for the next check.");
                }

                await UpsertAcAsync(c, tx, ticketId, ticket.Version, "jira", "confirmed", ac, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            return null;
        }
        catch (WorkflowException ex) when (ex.Code == "watch_deferred")
        {
            return ex.Message;
        }
        catch (WorkflowException ex) when (ex.Code == "not_awaiting_change")
        {
            return null; // Someone else applied it first.
        }
    }

    /// <summary>The first reason an automatic update waits for this ticket, in words for the user; null when it may start.</summary>
    internal async Task<string?> UpdateProblemAsync(Row row, TicketDetailDto ticket, WatchStatus watch, CancellationToken ct)
    {
        if (row.Substate == "running")
        {
            return "It starts after the running step.";
        }

        if (row.Pending_Ticket_Version is { } pending && pending != ticket.Version)
        {
            return "A newer version is arriving.";
        }

        if (row.Col == "explain")
        {
            return "This ticket is still in Explain, so it waits for you.";
        }

        if (ticket.AcceptanceCriteria.All(a => a.State == "removed"))
        {
            return "This version has no acceptance criteria in Jira to work from.";
        }

        if (watch.RunsToday >= watch.DailyLimit)
        {
            return $"Today's limit of {watch.DailyLimit} automatic plans is reached.";
        }

        UpdateHistory history;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            // A question raised after this version arrived came from outdated work, and was never shown.
            history = await c.QuerySingleAsync<UpdateHistory>(new CommandDefinition(
                """
                SELECT COALESCE((SELECT cause FROM workflow_transitions WHERE ticket_id = @Id AND cause <> 'ticketChanged'
                        ORDER BY rowid DESC LIMIT 1), '') AS cause,
                    COALESCE((SELECT questions_json <> '[]' AND answers_json IS NULL AND created_at <= @arrived FROM review_results
                        WHERE ticket_id = @Id AND revision = @Revision ORDER BY rowid DESC LIMIT 1), 0) AS question
                """, new
                {
                    ticket.Id,
                    row.Revision,
                    arrived = ticket.Versions.FirstOrDefault(v => v.Number == ticket.Version)?.CreatedAt ?? long.MaxValue,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (history.Question == 1)
        {
            return "The last review still has an open question for you.";
        }

        if (history.Cause == "cancel")
        {
            return "You stopped the last run.";
        }

        if ((await sessions.ListForTicketAsync(ticket.Id, ct).ConfigureAwait(false)).Any(s =>
            s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval))
        {
            return "A chat is still running on this ticket.";
        }

        return await AgentAccessProblemAsync(row, ct).ConfigureAwait(false) ?? await WorkspaceProblemAsync(row, ct).ConfigureAwait(false);
    }

    private async Task<string?> AgentAccessProblemAsync(Row row, CancellationToken ct)
    {
        IReadOnlyList<ProviderStatusDto> all;
        try
        {
            all = await providerRegistry.ListAsync(ct).ConfigureAwait(false);
        }
        catch (ProviderException)
        {
            return null; // The step itself reports a provider that cannot start.
        }

        var workers = new[] { row.Team.Implementation, row.Team.CodeReview }
            .Where(t => t is { Mode: TeamModes.MultiAgent, Selection: WorkerSelections.Manual })
            .SelectMany(t => t.Workers)
            .Select(w => ((ProviderKind?)w.Provider, w.ProfileId));
        foreach (var (kind, profileId) in workers.Prepend((KindOf(row.Review_Provider), row.Review_Profile_Id))
                     .Prepend((KindOf(row.Code_Provider), row.Code_Profile_Id)).Distinct())
        {
            if (kind is not { } provider || all.FirstOrDefault(p => p.Kind == provider) is not { } status)
            {
                continue;
            }

            var profile = status.Profiles.FirstOrDefault(p => profileId is null ? p.IsDefault : p.Id == profileId);
            if (profile?.AuthMode != ProfileAuthMode.ApiKey && status.Auth.State is AuthState.LoggedOut or AuthState.Expired)
            {
                return $"{status.DisplayName} needs you to sign in.";
            }

            if (await QuotaLimitAsync(provider, profileId).ConfigureAwait(false) is not null)
            {
                return $"The {status.DisplayName} usage limit is reached. It starts after the limit resets.";
            }
        }

        return null;
    }

    /// <summary>
    /// D23: why an automatic update must not write in this workspace; null when it may. The files must be committed, or, in the ticket's own
    /// worktree, be exactly what this ticket's last test run or code review saw. Nothing is ever stashed or discarded.
    /// </summary>
    private async Task<string?> WorkspaceProblemAsync(Row row, CancellationToken ct)
    {
        if (row.Workspace_Path is not { } path || !Directory.Exists(path))
        {
            return "The ticket's workspace folder is missing.";
        }

        if (await VerifyWorkspaceBranchAsync(row, ct).ConfigureAwait(false) is { } branch)
        {
            return branch.Detail;
        }

        if (await leases.HolderAsync(path, ct).ConfigureAwait(false) is not null)
        {
            return "A terminal or another agent is writing in the workspace.";
        }

        WorkingTreeStatus tree;
        try
        {
            tree = await workspaces.StatusAsync(path, ct).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            return ex.Message;
        }

        if (tree.IsClean)
        {
            return null;
        }

        if (tree.Files.Any(f => f.Kind == FileChangeKind.Conflicted))
        {
            return "The workspace has a merge conflict. Resolve it first.";
        }

        if (row.Workspace_Mode != "worktree")
        {
            return "The local branch has uncommitted changes. Commit or undo them first.";
        }

        var last = await LastCheckedContentAsync(row.Ticket_Id, ct).ConfigureAwait(false);
        var known = last is not null && last.Fingerprint_Start == last.Fingerprint_End && tree.Files.All(f => f.Kind != FileChangeKind.Staged)
            && last.Fingerprint_End == await TryFingerprintAsync(path, ct).ConfigureAwait(false);
        return known ? null : "The worktree has edits that KanbanShift did not test. Commit or undo them first.";
    }

    /// <summary>Checked again right before an automatic update may write: the user can edit files while the plan is written and reviewed.</summary>
    private async Task<string?> AutoWriteProblemAsync(string ticketId, CancellationToken ct) =>
        await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is { Implement_Source: ImplementPermission.AutoUpdate } row
            ? await WorkspaceProblemAsync(row, ct).ConfigureAwait(false)
            : null;

    private static Task<bool> AutoWriteAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, CancellationToken ct) =>
        c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS(SELECT 1 FROM ticket_watch WHERE ticket_id = @ticketId AND mode = 'auto' AND auto_write = 1)", new
            {
                ticketId,
            }, tx, cancellationToken: ct));

    /// <summary>The ticket version the latest Explain or Plan run worked from. Later steps follow the plan, so their own version says nothing.</summary>
    private static Task<int?> WorkVersionAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, CancellationToken ct) =>
        c.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT ticket_version FROM step_runs WHERE ticket_id = @ticketId AND step IN ('explain', 'plan') ORDER BY rowid DESC LIMIT 1", new
            {
                ticketId,
            }, tx, cancellationToken: ct));
}
