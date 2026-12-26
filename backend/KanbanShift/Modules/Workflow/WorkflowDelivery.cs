using System.Globalization;
using System.Text;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D26 Git delivery from the ticket's own workspace (worktree or Local Branch): Commit the selected files with a deterministic
/// message, Push without force, Copy PR description. Done means Verified, never committed or pushed; the delivery status on the
/// card is information only and never moves the workflow.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private const int SummaryLimit = 300;

    private sealed record DeliveryState(string? Status, WorkingTreeStatus Tree, PublishPreview? Push, string? PushProblem);

    public async Task<DeliveryDto> GetDeliveryAsync(string ticketId, CancellationToken ct = default)
    {
        var (row, path) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        return await BuildDeliveryAsync(row, path, ct).ConfigureAwait(false);
    }

    public Task<DeliveryResultDto> CommitDeliveryAsync(string ticketId, DeliveryCommitRequest body, CancellationToken ct = default) =>
        RunDeliveryAsync(ticketId, "committing", async path =>
        {
            var result = body.StagedOnly || body.Paths is null
                ? await workspaces.CommitStagedAsync(path, body.Message ?? "", ct).ConfigureAwait(false)
                : await workspaces.CommitAsync(path, body.Message ?? "", body.Paths, ct).ConfigureAwait(false);
            return (result.Sha, result.HookOutput);
        }, ct);

    public Task<WorkingTreeStatus> StageDeliveryAsync(string ticketId, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        RunWorkspaceMutationAsync(ticketId, "staging files", (_, path) => workspaces.StageAsync(path, paths, ct), ct);

    public Task<WorkingTreeStatus> UnstageDeliveryAsync(string ticketId, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        RunWorkspaceMutationAsync(ticketId, "unstaging files", (_, path) => workspaces.UnstageAsync(path, paths, ct), ct);

    public async Task<CommitMessageSuggestion> GenerateDeliveryCommitMessageAsync(string ticketId, CancellationToken ct = default)
    {
        var (row, path) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        await TicketTreeAsync(row, path, ct).ConfigureAwait(false);
        var ticket = await tickets.GetAsync(row.Ticket_Id, ct).ConfigureAwait(false)
                     ?? throw new WorkflowException("not_found", "Ticket not found.");
        var workflow = await GetAsync(row.Ticket_Id, ct).ConfigureAwait(false)
                       ?? throw new WorkflowException("not_found", "Ticket not found.");
        var planSummary = PlanSummary(workflow.Plan?.Markdown);
        return await DeliveryGitAsync(() => workspaces.GenerateCommitMessageAsync(path, ticket.IssueKey, ticket.Title, planSummary, ct))
            .ConfigureAwait(false);
    }

    public async Task<BranchList> WorkspaceBranchesAsync(string ticketId, CancellationToken ct = default)
    {
        var (row, _) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false)
                      ?? throw new WorkflowException("not_found", "Project not found.");
        var preferredBase = !string.IsNullOrWhiteSpace(row.Base_Branch) ? row.Base_Branch : project.DefaultBaseBranch;
        return await DeliveryGitAsync(() => workspaces.BranchesAsync(project.RepoPath, preferredBase, ct)).ConfigureAwait(false);
    }

    public async Task<MergePreview> PreviewMergeDeliveryAsync(string ticketId, string? source, CancellationToken ct = default)
    {
        var (row, _) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(row.Branch))
        {
            throw new WorkflowException("no_branch", "This ticket has no branch to merge.");
        }

        var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false)
                      ?? throw new WorkflowException("not_found", "Project not found.");
        return await DeliveryGitAsync(() => workspaces.PreviewMergeAsync(project.RepoPath, source ?? row.Branch, row.Base_Branch ?? project.DefaultBaseBranch, ct)).ConfigureAwait(false);
    }

    public async Task<MergeResult> MergeDeliveryAsync(
        string ticketId,
        bool cleanupAfterMerge,
        string? source,
        string? previewToken,
        bool deleteBranch = true,
        CancellationToken ct = default)
    {
        var (initial, _) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        using var repoReference = _locks.Rent("repo:" + initial.Project_Id);
        var repo = repoReference.Value;
        await repo.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            using var gateReference = _locks.Rent(ticketId);
            var gate = gateReference.Value;
            await gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                var (row, _) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
                RequireNoRunningStep(row, "merging");

                if (string.IsNullOrWhiteSpace(row.Branch))
                {
                    throw new WorkflowException("no_branch", "This ticket has no branch to merge.");
                }

                var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false)
                              ?? throw new WorkflowException("not_found", "Project not found.");
                if (cleanupAfterMerge && source is not null && source != row.Branch)
                {
                    throw new WorkflowException("wrong_branch", "Only merging the ticket branch allows worktree cleanup.");
                }

                var leaseId = "git-" + Guid.NewGuid().ToString("N");
                if (await leases.TryAcquireAsync(project.RepoPath, "session", leaseId, null, ct).ConfigureAwait(false) is not null)
                {
                    throw new WorkflowException("busy", "The target workspace is busy.");
                }

                MergeResult mergeResult;
                try
                {
                    mergeResult = await DeliveryGitAsync(() => workspaces.MergeAsync(project.RepoPath, source ?? row.Branch,
                        row.Base_Branch ?? project.DefaultBaseBranch, previewToken, CancellationToken.None)).ConfigureAwait(false);
                }
                finally
                {
                    await leases.ReleaseAsync(leaseId, CancellationToken.None).ConfigureAwait(false);
                }

                if (!cleanupAfterMerge)
                {
                    return mergeResult;
                }

                var cleanup = await CleanupTicketWorkspaceLockedAsync(row, project, deleteBranch, ct).ConfigureAwait(false);
                return mergeResult with { Cleanup = cleanup };
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            repo.Release();
        }
    }

    public async Task<CleanupResult> CleanupTicketWorkspaceAsync(string ticketId, bool deleteBranch = true, CancellationToken ct = default)
    {
        var initial = await StartedTicketRowAsync(ticketId, ct).ConfigureAwait(false);
        using var repoReference = _locks.Rent("repo:" + initial.Project_Id);
        var repo = repoReference.Value;
        await repo.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            using var gateReference = _locks.Rent(ticketId);
            var gate = gateReference.Value;
            await gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                var row = await StartedTicketRowAsync(ticketId, ct).ConfigureAwait(false);
                RequireNoRunningStep(row, "cleaning up the workspace");
                var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false)
                              ?? throw new WorkflowException("not_found", "Project not found.");
                return await CleanupTicketWorkspaceLockedAsync(row, project, deleteBranch, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            repo.Release();
        }
    }

    public Task<SyncResult> SyncDeliveryAsync(
        string ticketId,
        string? baseBranch = null,
        string? strategy = null,
        bool fetchFirst = false,
        CancellationToken ct = default) =>
        RunWorkspaceMutationAsync(ticketId, "syncing", async (row, path) =>
        {
            var resolvedBase = !string.IsNullOrWhiteSpace(baseBranch)
                ? baseBranch
                : !string.IsNullOrWhiteSpace(row.Base_Branch)
                    ? row.Base_Branch
                    : (await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false))?.DefaultBaseBranch;
            return await workspaces.SyncFromBaseAsync(path, resolvedBase, strategy, fetchFirst, ct).ConfigureAwait(false);
        }, ct);

    public Task<IReadOnlyList<CommitInfo>> ListDeliveryCommitsAsync(
        string ticketId,
        int limit = 15,
        string? baseRef = null,
        CancellationToken ct = default) =>
        ReadWorkspaceAsync(ticketId, path => workspaces.ListCommitsAsync(path, limit, baseRef, ct), ct);

    public Task<RevertResult> RevertDeliveryAsync(string ticketId, string sha, CancellationToken ct = default) =>
        RunWorkspaceMutationAsync(ticketId, "reverting a commit", (_, path) => workspaces.RevertCommitAsync(path, sha, ct), ct);

    private async Task<CleanupResult> CleanupTicketWorkspaceLockedAsync(Row row, ProjectDto project, bool deleteBranch, CancellationToken ct)
    {
        var worktreePath = string.Equals(row.Workspace_Mode, "worktree", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(row.Workspace_Path)
            ? row.Workspace_Path
            : null;
        var branchName = string.IsNullOrWhiteSpace(row.Branch) ? null : row.Branch;

        if (worktreePath is null && (!deleteBranch || branchName is null))
        {
            return new CleanupResult(null, null, WorktreeRemoved: false, BranchDeleted: false);
        }

        if (worktreePath is not null)
        {
            var ticketSessions = await sessions.ListForTicketAsync(row.Ticket_Id, ct).ConfigureAwait(false);

            foreach (var session in ticketSessions)
            {
                if (session.Status is SessionStatus.Queued
                    or SessionStatus.Starting
                    or SessionStatus.Running
                    or SessionStatus.AwaitingApproval
                    or SessionStatus.Idle)
                {
                    var endStatus = session.Status == SessionStatus.Idle
                        ? SessionStatus.Completed
                        : SessionStatus.Cancelled;

                    try
                    {
                        await sessions.EndAsync(session.Id, endStatus, "workspace_cleanup", ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort shutdown before worktree removal so Windows releases CWD directory handles.
                    }
                }
            }

            var terminals = services?.GetService(typeof(KanbanShift.Modules.Terminals.Contracts.ITerminalsModule))
                as KanbanShift.Modules.Terminals.Contracts.ITerminalsModule;

            if (terminals is not null)
            {
                foreach (var terminal in terminals.ListForTicket(row.Ticket_Id, includeEnded: false))
                {
                    try
                    {
                        await terminals.StopAsync(terminal.TerminalId, "workspace_cleanup", ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort shutdown before worktree removal so Windows releases CWD directory handles.
                    }
                }
            }

            ReleaseWorkspaceWatch(row.Ticket_Id);
        }

        var result = await DeliveryGitAsync(() =>
                workspaces.CleanupWorkspaceAsync(project.RepoPath, worktreePath, branchName, deleteBranch, ct))
            .ConfigureAwait(false);

        await SaveCleanupAsync(row, result, ct).ConfigureAwait(false);
        return result;
    }

    private async Task SaveCleanupAsync(Row row, CleanupResult result, CancellationToken ct)
    {
        if (result.WorktreeRemoved)
        {
            ReleaseWorkspaceWatch(row.Ticket_Id);
        }

        if (result.WorktreeRemoved || result.BranchDeleted)
        {
            var now = Now();
            await db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE ticket_workflow
                    SET workspace_path = CASE WHEN @worktreeRemoved = 1 THEN NULL ELSE workspace_path END,
                        branch = CASE WHEN @branchDeleted = 1 THEN NULL ELSE branch END,
                        updated_at = @now
                    WHERE ticket_id = @ticketId
                    """, new
                    {
                        ticketId = row.Ticket_Id,
                        worktreeRemoved = result.WorktreeRemoved ? 1 : 0,
                        branchDeleted = result.BranchDeleted ? 1 : 0,
                        now,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);

                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.Changed, new
                {
                    ticketId = row.Ticket_Id,
                    column = row.Col,
                    substate = row.Substate,
                    reason = row.Reason,
                    revision = (int)row.Revision,
                }, row.Project_Id, row.Ticket_Id, at: time.GetUtcNow()), ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);

            outbox.Notify();
        }
    }

    private async Task<T> RunWorkspaceMutationAsync<T>(
        string ticketId,
        string operation,
        Func<Row, string, Task<T>> action,
        CancellationToken ct)
    {
        var (initial, _) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        using var repoReference = initial.Workspace_Mode == "localBranch" ? _locks.Rent("repo:" + initial.Project_Id) : null;
        var repo = repoReference?.Value;

        if (repo is not null)
        {
            await repo.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            using var gateReference = _locks.Rent(ticketId);
            var gate = gateReference.Value;
            await gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                var (row, path) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
                RequireNoRunningStep(row, operation);
                await TicketTreeAsync(row, path, ct).ConfigureAwait(false);
                return await DeliveryGitAsync(() => action(row, path)).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            repo?.Release();
        }
    }

    public Task<DeliveryResultDto> PushDeliveryAsync(
        string ticketId,
        bool acknowledgeSecrets,
        string? previewToken = null,
        CancellationToken ct = default) =>
        RunDeliveryAsync(ticketId, "pushing", async path =>
        {
            var result = await workspaces.PushAsync(path, acknowledgeSecrets, previewToken, ct).ConfigureAwait(false);
            return (null, result.Output);
        }, ct);

    private async Task<DeliveryResultDto> RunDeliveryAsync(string ticketId, string operation,
        Func<string, Task<(string? Sha, string Output)>> action, CancellationToken ct)
    {
        // Match StartTicketAsync's lock order. Another Local Branch start can switch a Done ticket's checkout.
        var (initial, _) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
        using var repoReference = initial.Workspace_Mode == "localBranch" ? _locks.Rent("repo:" + initial.Project_Id) : null;
        var repo = repoReference?.Value;
        if (repo is not null)
        {
            await repo.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            // Share the workflow command lock so a step cannot start between the running check and Git.
            using var gateReference = _locks.Rent(ticketId);
            var gate = gateReference.Value;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (row, path) = await DeliveryWorkspaceAsync(ticketId, ct).ConfigureAwait(false);
                RequireNoRunningStep(row, operation);
                await TicketTreeAsync(row, path, ct).ConfigureAwait(false);
                var result = await DeliveryGitAsync(() => action(path)).ConfigureAwait(false);
                var delivery = await BuildDeliveryAsync(row, path, ct).ConfigureAwait(false);
                return new DeliveryResultDto(delivery, result.Sha, redactor.Redact(result.Output));
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            repo?.Release();
        }
    }

    /// <summary>Re-checks the delivery status of a Done ticket (entering Done, files changed); quiet when there is nothing to check.</summary>
    internal async Task RefreshDeliveryAsync(string ticketId, CancellationToken ct = default)
    {
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row is not { Col: "done", Workspace_Path: { } path } || !Directory.Exists(path))
        {
            return;
        }

        if (!await IsWorkspaceOnTicketBranchAsync(row, path, ct).ConfigureAwait(false))
        {
            return;
        }

        await RefreshDeliveryStateAsync(row, path, ct).ConfigureAwait(false);
    }

    private async Task<Row> StartedTicketRowAsync(string ticketId, CancellationToken ct)
    {
        if (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is null)
        {
            throw new WorkflowException("not_found", "Ticket not found.");
        }

        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);

        if (row is null)
        {
            throw new WorkflowException("not_started", "This ticket has not been started.");
        }

        if (row.Reason == "ticketRemoved")
        {
            throw new WorkflowException("not_found", "Ticket not found.");
        }

        if (row.Col == "backlog")
        {
            throw new WorkflowException("not_started", "This ticket has not been started.");
        }

        return row;
    }

    private async Task<(Row Row, string Path)> DeliveryWorkspaceAsync(string ticketId, CancellationToken ct)
    {
        var row = await StartedTicketRowAsync(ticketId, ct).ConfigureAwait(false);

        if (row.Workspace_Path is not { } path || !Directory.Exists(path))
        {
            throw new WorkflowException("no_workspace", "The ticket has no workspace.");
        }

        EnsureWorkspaceWatched(row.Project_Id, row.Ticket_Id, path);
        return (row, path);
    }

    private static void RequireNoRunningStep(Row row, string what)
    {
        if (row.Substate == "running")
        {
            throw new WorkflowException("step_running", $"A step is running in this workspace. Wait for it to finish, or stop it, before {what}.");
        }
    }

    private async Task<T> DeliveryGitAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            throw new WorkflowException(ex.Code, redactor.Redact(ex.Message), ex.Detail is null ? null : redactor.Redact(ex.Detail));
        }
    }

    public async Task<DeliveryTextDto?> GetDeliveryTextAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
        var workflow = await GetAsync(ticketId, ct).ConfigureAwait(false);
        return ticket is null || workflow is null
            ? null
            : new DeliveryTextDto(redactor.Redact(CommitMessage(ticket, workflow.Plan)), redactor.Redact(PrDescription(ticket, workflow)));
    }

    private async Task<DeliveryDto> BuildDeliveryAsync(Row row, string path, CancellationToken ct)
    {
        var state = await RefreshDeliveryStateAsync(row, path, ct).ConfigureAwait(false);

        var ticket = await tickets.GetAsync(row.Ticket_Id, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var workflow = await GetAsync(row.Ticket_Id, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var effectiveBase = workflow.BaseBranch;
        if (string.IsNullOrWhiteSpace(effectiveBase))
        {
            var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false);
            try
            {
                effectiveBase = await workspaces.DetectDefaultBaseAsync(path, project?.DefaultBaseBranch, ct).ConfigureAwait(false);
            }
            catch (WorkspaceException)
            {
                effectiveBase = null;
            }
        }

        var files = state.Tree.Files
            .GroupBy(f => f.Path, StringComparer.Ordinal)
            .Select(g => new DeliveryFileDto(
                g.Key,
                KindName(g.First().Kind),
                g.Select(f => f.OriginalPath).FirstOrDefault(p => p is not null)))
            .ToList();

        return new DeliveryDto(state.Status, path, state.Tree.Branch, files, state.Tree.Upstream, state.Push?.CommitsToPush ?? 0, state.Push?.Command,
            state.Push?.SecretWarnings ?? [], state.PushProblem, workflow.Substate == Substate.Running, redactor.Redact(CommitMessage(ticket, workflow.Plan)),
            redactor.Redact(PrDescription(ticket, workflow, effectiveBase)))
        {
            PreviewToken = state.Push?.PreviewToken,
            SecretScanFailed = state.Push?.SecretScanFailed ?? false,
        };
    }

    private async Task EnsureTicketBranchAsync(Row row, string path, CancellationToken ct)
    {
        var branch = await DeliveryGitAsync(() => workspaces.CurrentBranchAsync(path, ct)).ConfigureAwait(false);

        if (!string.Equals(branch, row.Branch, StringComparison.Ordinal))
        {
            throw new WorkflowException("branch_changed", $"Check out the ticket branch {row.Branch} in this workspace and refresh Git delivery.");
        }
    }

    private async Task<WorkingTreeStatus> TicketTreeAsync(Row row, string path, CancellationToken ct)
    {
        var tree = await DeliveryGitAsync(() => workspaces.StatusAsync(path, ct)).ConfigureAwait(false);
        if (!string.Equals(tree.Branch, row.Branch, StringComparison.Ordinal))
        {
            throw new WorkflowException("branch_changed", $"Check out the ticket branch {row.Branch} in this workspace and refresh Git delivery.");
        }

        return tree;
    }

    private async Task<DeliveryState> RefreshDeliveryStateAsync(Row row, string path, CancellationToken ct)
    {
        // An earlier watcher read must not overwrite the status returned by a later commit or push.
        using var gateReference = _locks.Rent("delivery:" + row.Ticket_Id);
        var gate = gateReference.Value;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tree = await TicketTreeAsync(row, path, ct).ConfigureAwait(false);
            var state = await ReadDeliveryStateAsync(tree, path, ct).ConfigureAwait(false);
            await SaveDeliveryStatusAsync(row, state.Status, ct).ConfigureAwait(false);
            return state;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>uncommitted (files changed) → committed (commits the remote does not have) → pushed (nothing left to push).</summary>
    private async Task<DeliveryState> ReadDeliveryStateAsync(WorkingTreeStatus tree, string path, CancellationToken ct)
    {
        PublishPreview? push = null;
        string? problem = null;
        var noRemote = false;
        if (tree.Branch is null)
        {
            problem = "Check out a branch before pushing.";
        }
        else if (!tree.HasCommits)
        {
            problem = "Make a first commit before pushing.";
        }
        else
        {
            try
            {
                push = await workspaces.PublishPreviewAsync(path, ct).ConfigureAwait(false);
            }
            catch (WorkspaceException ex)
            {
                problem = redactor.Redact(ex.Message);
                noRemote = ex.Code == "no_remote";
            }
        }

        string? status;
        if (tree.Files.Count > 0)
        {
            status = "uncommitted";
        }
        else if (push is null)
        {
            status = noRemote ? "committed" : null;
        }
        else if (push.CommitsToPush > 0)
        {
            status = "committed";
        }
        else
        {
            status = push.HasUpstream ? "pushed" : null;
        }

        return new DeliveryState(status, tree, push, problem);
    }

    private async Task SaveDeliveryStatusAsync(Row row, string? status, CancellationToken ct)
    {
        var changed = await db.WriteAsync(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE ticket_workflow SET delivery = @status WHERE ticket_id = @ticketId AND delivery IS NOT @status", new
                {
                    status,
                    ticketId = row.Ticket_Id,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }

            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.DeliveryChanged, new
            {
                ticketId = row.Ticket_Id,
                delivery = status,
            }, row.Project_Id, row.Ticket_Id, at: time.GetUtcNow()), ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        if (changed)
        {
            outbox.Notify();
        }
    }

    private static string KindName(FileChangeKind kind) => kind switch
    {
        FileChangeKind.Staged => "staged",
        FileChangeKind.Unstaged => "unstaged",
        FileChangeKind.Untracked => "untracked",
        _ => "conflicted",
    };

    /// <summary><c>KEY: Title</c>, then the plan's first paragraph (D26: deterministic, no LLM; the user edits it before committing).</summary>
    internal static string CommitMessage(TicketDetailDto ticket, PlanDto? plan)
    {
        var header = $"{ticket.IssueKey}: {ticket.Title.Trim()}";
        var summary = PlanSummary(plan?.Markdown);
        return summary is null ? header : header + "\n\n" + summary;
    }

    /// <summary>First prose paragraph of the plan (headings, lists and code skipped), cut at a word boundary.</summary>
    internal static string? PlanSummary(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return null;
        }

        var lines = new List<string>();
        var inCode = false;
        foreach (var raw in markdown.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                if (lines.Count > 0)
                {
                    break;
                }

                continue;
            }

            if (inCode)
            {
                continue;
            }

            var prose = line.Length > 0 && !line.StartsWith('#') && !line.StartsWith('-') && !line.StartsWith('*') && !line.StartsWith('>')
                && !line.StartsWith('|') && !(line.Length > 1 && char.IsDigit(line[0]) && line.Contains(". ", StringComparison.Ordinal));
            if (prose)
            {
                lines.Add(line);
            }
            else if (lines.Count > 0)
            {
                break;
            }
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var text = string.Join(' ', lines);
        if (text.Length <= SummaryLimit)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', SummaryLimit - 1);
        if (cut <= SummaryLimit / 2)
        {
            cut = char.IsHighSurrogate(text[SummaryLimit - 2]) ? SummaryLimit - 2 : SummaryLimit - 1;
        }

        return text[..cut].TrimEnd() + "…";
    }

    /// <summary>Copy PR description (D26): Markdown from the ticket, base branch, AC status, plan, latest test run and code review.</summary>
    internal static string PrDescription(TicketDetailDto ticket, WorkflowDto workflow, string? fallbackBaseBranch = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"## {ticket.IssueKey}: {ticket.Title.Trim()}\n\n");
        if (!string.IsNullOrEmpty(ticket.JiraUrl))
        {
            sb.Append(CultureInfo.InvariantCulture, $"Jira: {ticket.JiraUrl}\n\n");
        }

        var baseBranch = !string.IsNullOrWhiteSpace(workflow.BaseBranch)
            ? workflow.BaseBranch.Trim()
            : string.IsNullOrWhiteSpace(fallbackBaseBranch)
                ? null
                : fallbackBaseBranch.Trim();
        if (baseBranch is not null)
        {
            if (!string.IsNullOrWhiteSpace(workflow.Branch))
            {
                sb.Append(CultureInfo.InvariantCulture, $"Branch: `{workflow.Branch}` → `{baseBranch}`\n\n");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"Base: `{baseBranch}`\n\n");
            }
        }

        var review = workflow.Reviews.Where(r => r.Kind == "code").MaxBy(r => r.CreatedAt);
        if (workflow.AcceptanceCriteria is { Items.Count: > 0 } ac)
        {
            var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (review is not null)
            {
                foreach (var item in review.AcceptanceCriteria)
                {
                    if (!results.TryGetValue(item.CriterionId, out var existing) || existing == "met")
                    {
                        results[item.CriterionId] = item.Status;
                    }
                }
            }

            sb.Append("### Acceptance criteria\n\n");
            foreach (var item in ac.Items)
            {
                var status = results.GetValueOrDefault(item.Key);
                var box = status == "met" ? "x" : " ";
                var suffix = status is null or "met" ? "" : $" ({status})";
                sb.Append(CultureInfo.InvariantCulture, $"- [{box}] **{item.Key}** {item.Text.Trim()}{suffix}\n");
            }

            sb.Append('\n');
        }

        if (PlanSummary(workflow.Plan?.Markdown) is { } summary)
        {
            sb.Append("### Summary\n\n").Append(summary).Append("\n\n");
        }

        if (workflow.Plan is { } plan)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<details><summary>Plan (v{plan.Version})</summary>\n\n{plan.Markdown.Trim()}\n\n</details>\n\n");
        }

        var test = workflow.Tests.MaxBy(t => t.StartedAt);
        if (test is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"### Tests\n\nLatest run: **{test.Status}**\n\n");
            foreach (var command in test.Commands)
            {
                var outcome = command.TimedOut ? "timed out" : command.ExitCode == 0 ? "passed" : $"failed (exit {command.ExitCode})";
                var seconds = (command.DurationMs / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
                sb.Append(CultureInfo.InvariantCulture, $"- `{command.Command}`: {outcome}, {seconds} s{(command.Required ? "" : " (optional)")}\n");
            }

            sb.Append('\n');
        }

        if (review is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"### Code review\n\nVerdict: **{review.Effective}**");
            if (!string.IsNullOrWhiteSpace(review.Summary))
            {
                sb.Append(CultureInfo.InvariantCulture, $": {review.Summary.Trim()}");
            }

            sb.Append('\n');
            if (review.Findings.Count > 0)
            {
                sb.Append('\n');
                foreach (var f in review.Findings)
                {
                    var where = f.File is null ? "" : f.Line is { } line ? $" (`{f.File}:{line}`)" : $" (`{f.File}`)";
                    var resolved = review.Resolved.Contains(f.Id) ? " (resolved)" : "";
                    sb.Append(CultureInfo.InvariantCulture, $"- **{f.Severity}** {f.Title.Trim()}{where}{resolved}\n");
                }
            }

            sb.Append('\n');
        }

        sb.Append("_Prepared with KanbanShift._\n");
        return sb.ToString();
    }
}
