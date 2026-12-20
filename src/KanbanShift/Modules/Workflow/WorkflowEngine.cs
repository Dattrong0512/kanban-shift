using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

public sealed class WorkflowOptions
{
    public RetryLimits Limits { get; set; } = new();

    /// <summary>D17: verification runs at the same time across all tickets.</summary>
    public int MaxConcurrentVerifications { get; set; } = 1;

    /// <summary>How often a waiting verification run checks the workspace lease again.</summary>
    public TimeSpan LeasePollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Optional override for <c>%USERPROFILE%\.claude\projects</c> when verifying transcripts on resume (used in tests).</summary>
    public string? ClaudeProjectsRoot { get; set; }
}

/// <summary>
/// Executes workflow commands. Each command = load state → <see cref="WorkflowDecider.Decide"/> → one write transaction
/// (state, transition, step-run bookkeeping, WorkflowChanged event) → effects (start/stop steps) after commit.
/// Commands of one ticket are serialized.
/// </summary>
internal sealed partial class WorkflowEngine(
    SqliteDatabase db,
    OutboxSignal outbox,
    ITickets tickets,
    IProjectsFacade projects,
    IWorkspaces workspaces,
    KanbanShift.Modules.Automation.Contracts.IAutomation automation,
    KanbanShift.Modules.Memory.Contracts.IMemory memory,
    ISessions sessions,
    IApprovalPreferences approvalPreferences,
    IProviderRegistry providerRegistry,
    IAgentLauncher agentLauncher,
    IWorkspaceLeases leases,
    IHookPolicy hookPolicy,
    VerificationCommands verification,
    ProcessLauncher launcher,
    SecretRedactor redactor,
    WorkflowOptions options,
    TimeProvider time,
    ILogger<WorkflowEngine> log) : IWorkflow, ITicketRemovalHook, IHostedService, IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<long, Task> _background = new();
    private readonly ConcurrentDictionary<string, (string Path, IDisposable Handle)> _workspaceWatches = new(StringComparer.Ordinal);
    private long _backgroundSeq;

    private const string Columns = """
        ticket_id, project_id, col, substate, reason, detail, revision, used_plan_review, used_testing, used_code_review, used_implementation,
        invalid_retries, workspace_path, workspace_mode, branch, code_provider, code_profile_id, review_provider, review_profile_id, started_at, updated_at,
        pending_ticket_version, auto_version, code_model, code_effort, review_model, review_effort, base_branch, base_sha
        """;

    internal sealed record Row(
        string Ticket_Id,
        string Project_Id,
        string Col,
        string Substate,
        string? Reason,
        string? Detail,
        long Revision,
        long Used_Plan_Review,
        long Used_Testing,
        long Used_Code_Review,
        long Used_Implementation,
        long Invalid_Retries,
        string? Workspace_Path,
        string? Workspace_Mode,
        string? Branch,
        string? Code_Provider,
        string? Code_Profile_Id,
        string? Review_Provider,
        string? Review_Profile_Id,
        long? Started_At,
        long Updated_At,
        long? Pending_Ticket_Version, long? Auto_Version,
        string? Code_Model = null,
        string? Code_Effort = null,
        string? Review_Model = null,
        string? Review_Effort = null,
        string? Base_Branch = null,
        string? Base_Sha = null)
    {
        public WorkflowState State => new(ColumnOf(Col), SubstateOf(Substate), Reason, Detail, (int)Revision,
            new Budget((int)Used_Plan_Review, (int)Used_Testing, (int)Used_Code_Review, (int)Used_Implementation), (int)Invalid_Retries,
            (int?)Pending_Ticket_Version, (int?)Auto_Version);
    }

    // ================================================================ hosted service: crash recovery (D9)

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Nothing resumes by itself: running steps become Interrupted and the user chooses Retry.
        var now = Now();
        var count = await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE step_runs SET status = 'interrupted', outcome_code = 'appRestarted', ended_at = @now WHERE status = 'running'", new
                {
                    now,
                }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE test_results SET status = 'aborted', detail = 'KanbanShift was closed while the tests ran.', ended_at = @now WHERE status = 'running'",
                new
                {
                    now,
                }, tx, cancellationToken: cancellationToken)).ConfigureAwait(false);
            var rows = (await c.QueryAsync<Row>(new CommandDefinition($"SELECT {Columns} FROM ticket_workflow WHERE substate = 'running'",
                transaction: tx, cancellationToken: cancellationToken)).ConfigureAwait(false)).ToList();
            foreach (var row in rows)
            {
                var state = row.State;
                var next = state.To(state.Column, Contracts.Substate.Interrupted, WorkflowReasons.AppRestarted,
                    "KanbanShift was closed while this step was running. Retry it when you are ready.");
                await SaveAsync(c, tx, row, state, next, "appRestarted", "system", cancellationToken).ConfigureAwait(false);
            }

            return rows.Count;
        }, cancellationToken).ConfigureAwait(false);
        if (count > 0)
        {
            outbox.Notify();
            log.LogInformation("Marked {Count} running workflow step(s) interrupted after restart.", count);
        }

        await using (var c = await db.OpenReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var active = await c.QueryAsync<(string ProjectId, string TicketId, string WorkspacePath)>(new CommandDefinition(
                "SELECT project_id, ticket_id, workspace_path FROM ticket_workflow WHERE col <> 'backlog' AND workspace_path IS NOT NULL",
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            foreach (var item in active)
            {
                EnsureWorkspaceWatched(item.ProjectId, item.TicketId, item.WorkspacePath);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        ReleaseAllWorkspaceWatches();

        foreach (var ticketId in _verifications.Keys)
        {
            CancelVerification(ticketId);
        }

        try
        {
            await Task.WhenAll(_background.Values.ToArray()).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            log.LogWarning("Some workflow effects did not finish before shutdown.");
        }
    }

    public void Dispose()
    {
        ReleaseAllWorkspaceWatches();

        foreach (var l in _locks.Values)
        {
            l.Dispose();
        }
    }

    internal void EnsureWorkspaceWatched(string projectId, string ticketId, string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return;
        }

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath));

        if (_workspaceWatches.TryGetValue(ticketId, out var existing))
        {
            if (string.Equals(existing.Path, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_workspaceWatches.TryRemove(ticketId, out var old))
            {
                old.Handle.Dispose();
            }
        }

        var handle = workspaces.WatchWorkspace(projectId, ticketId, fullPath);

        if (!_workspaceWatches.TryAdd(ticketId, (fullPath, handle)))
        {
            handle.Dispose();
        }
    }

    internal void ReleaseWorkspaceWatch(string ticketId)
    {
        if (_workspaceWatches.TryRemove(ticketId, out var existing))
        {
            existing.Handle.Dispose();
        }
    }

    private void ReleaseAllWorkspaceWatches()
    {
        foreach (var key in _workspaceWatches.Keys.ToList())
        {
            ReleaseWorkspaceWatch(key);
        }
    }

    // ================================================================ commands

    public async Task<WorkflowDto> StartTicketAsync(string ticketId, StartTicketRequest request, CancellationToken ct = default)
    {
        var codeCaps = agentLauncher.CapabilitiesOf(request.CodeProvider);
        if (codeCaps.BlockedReason is { } codeBlocked)
        {
            throw new WorkflowException("provider_blocked", codeBlocked);
        }

        if (!codeCaps.ApprovalRequests || !codeCaps.SupportsStructuredOutput)
        {
            throw new WorkflowException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        if (request.ReviewProvider is { } reviewProvider)
        {
            var reviewCaps = agentLauncher.CapabilitiesOf(reviewProvider);
            if (reviewCaps.BlockedReason is { } reviewBlocked)
            {
                throw new WorkflowException("provider_blocked", reviewBlocked);
            }

            if (!reviewCaps.ReadOnly || !reviewCaps.SupportsStructuredOutput)
            {
                throw new WorkflowException("provider_blocked", "This CLI does not support verified structured review output.");
            }
        }

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var project = await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false)
                      ?? throw new WorkflowException("not_found", "The ticket's project no longer exists.");
        var existing = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (existing is not null && existing.Col != "backlog")
        {
            throw new WorkflowException("already_started", "This ticket is already in the workflow.");
        }

        // D17 repository lock: one Local Branch ticket per repository at a time (they share the user's working folder).
        // Checking and switching the branch happen under one per-project lock so two starts cannot race.
        var repoLock = _locks.GetOrAdd("repo:" + project.Id, _ => new SemaphoreSlim(1, 1));
        await RequestTiming.WaitForLockAsync(repoLock, ct).ConfigureAwait(false);
        WorkspaceResult workspace;
        try
        {
            var workspaceRequest = new WorkspaceRequest(ticket.IssueKey, ticket.Title, request.WorkspaceMode, request.BaseBranch, request.ReuseExisting,
                request.BranchName, project.DefaultBaseBranch);
            if (request.WorkspaceMode == WorkspaceMode.LocalBranch)
            {
                var reuseCurrentBranch = false;
                if (request.ReuseExisting)
                {
                    try
                    {
                        var preview = await workspaces.PreviewAsync(project.RepoPath, project.Id, workspaceRequest, ct).ConfigureAwait(false);
                        reuseCurrentBranch = preview.CanReuse;
                    }
                    catch (WorkspaceException ex)
                    {
                        throw new WorkflowException("workspace_" + ex.Code, ex.Message);
                    }
                }

                if (!reuseCurrentBranch
                    && await LocalBranchHolderAsync(project.Id, ticketId, repoLockHeld: true, ct).ConfigureAwait(false) is { } holder)
                {
                    var key = (await tickets.GetAsync(holder, ct).ConfigureAwait(false))?.IssueKey ?? "Another ticket";
                    throw new WorkflowException("local_branch_busy",
                        $"{key} is already working on a Local Branch in this repository. Finish it or move it back to Backlog, or start this ticket in a worktree.");
                }
            }

            if (await automation.FireAsync("BeforeTicketStart", new(project.Id, ticketId, project.RepoPath, "backlog"), ct).ConfigureAwait(false) is { } problem)
            {
                throw new WorkflowException("hook_failed", problem);
            }

            // BeforeTicketStart (confirmed by the user in the dialog): create or reuse the workspace first.
            try
            {
                workspace = await workspaces.CreateAsync(project.RepoPath, project.Id, workspaceRequest, ct).ConfigureAwait(false);
            }
            catch (WorkspaceException ex)
            {
                throw new WorkflowException("workspace_" + ex.Code, ex.Message);
            }

            EnsureWorkspaceWatched(project.Id, ticketId, workspace.Path);

            var jiraAc = ticket.AcceptanceCriteria.Where(a => a.State != "removed").Select(a => new AcItemDto(a.Key, a.Text)).ToList();
            await ExecuteAsync(ticketId, new StartCommand(request.OpenTerminal, request.TargetColumn), "start", "user", async (c, tx, row) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                UPDATE ticket_workflow SET workspace_path = @path, workspace_mode = @mode, branch = @branch, code_provider = @code,
                    code_profile_id = @codeProfile, review_provider = @review, review_profile_id = @reviewProfile, started_at = @now,
                    code_model = @codeModel, code_effort = @codeEffort, review_model = @reviewModel, review_effort = @reviewEffort,
                    base_branch = @baseBranch, base_sha = @baseSha
                WHERE ticket_id = @ticketId
                """, new
                    {
                        ticketId,
                        path = workspace.Path,
                        mode = workspace.Mode == WorkspaceMode.LocalBranch ? "localBranch" : "worktree",
                        branch = workspace.Branch,
                        code = KindDb(request.CodeProvider),
                        codeProfile = request.CodeProfileId,
                        review = request.ReviewProvider is { } r ? KindDb(r) : null,
                        reviewProfile = request.ReviewProfileId,
                        now = Now(),
                        codeModel = AgentModel(request.CodeModel),
                        codeEffort = AgentEffort(request.CodeEffort),
                        reviewModel = AgentModel(request.ReviewModel),
                        reviewEffort = AgentEffort(request.ReviewEffort),
                        baseBranch = workspace.BaseBranch,
                        baseSha = workspace.BaseSha,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (jiraAc.Count > 0)
                {
                    // D30: AC taken deterministically from Jira are confirmed by starting the ticket.
                    await UpsertAcAsync(c, tx, ticketId, ticket.Version, "jira", "confirmed", jiraAc, ct).ConfigureAwait(false);
                }
            }, ct, ensureRow: (ticket.ProjectId, ticket.Version)).ConfigureAwait(false);
        }
        finally
        {
            repoLock.Release();
        }

        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    /// <summary>
    /// BeforeTicketStart preview for the Start form: branch, path and the exact git command, plus every reason the start
    /// would be refused (collisions, dirty checkout, missing base, the D17 Local Branch lock). Creates nothing.
    /// </summary>
    public async Task<WorkspacePreview> PreviewStartAsync(string ticketId, StartPreviewRequest request, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var project = await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false)
                      ?? throw new WorkflowException("not_found", "The ticket's project no longer exists.");
        WorkspacePreview preview;
        try
        {
            preview = await workspaces.PreviewAsync(project.RepoPath, project.Id,
                new WorkspaceRequest(ticket.IssueKey, ticket.Title, request.WorkspaceMode, request.BaseBranch, request.ReuseExisting, request.BranchName,
                    project.DefaultBaseBranch), ct)
                .ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            throw new WorkflowException("workspace_" + ex.Code, ex.Message);
        }

        var problems = preview.Problems.ToList();
        if (preview.CanReuse && !request.ReuseExisting)
        {
            problems.Add("This ticket already has a worktree. Tick \"Reuse\" to continue in it.");
        }

        if (request.WorkspaceMode == WorkspaceMode.LocalBranch
            && !(request.ReuseExisting && preview.CanReuse)
            && await LocalBranchHolderAsync(project.Id, ticketId, repoLockHeld: false, ct).ConfigureAwait(false) is { } holder)
        {
            var key = (await tickets.GetAsync(holder, ct).ConfigureAwait(false))?.IssueKey ?? "Another ticket";
            problems.Add($"{key} is already working on a Local Branch in this repository. Use a worktree, or finish that ticket first.");
        }

        return preview with
        {
            Problems = problems,
        };
    }

    /// <summary>The ticket that holds the repository's Local Branch (started, not yet Done or back in Backlog), if any.</summary>
    private async Task<string?> LocalBranchHolderAsync(string projectId, string ticketId, bool repoLockHeld, CancellationToken ct)
    {
        List<string> candidates;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            candidates = [.. await c.QueryAsync<string>(new CommandDefinition(
                """
                SELECT ticket_id FROM ticket_workflow
                WHERE project_id = @projectId AND ticket_id != @ticketId AND workspace_mode = 'localBranch' AND col NOT IN ('backlog', 'done')
                ORDER BY started_at
                """, new
                {
                    projectId,
                    ticketId,
                }, cancellationToken: ct)).ConfigureAwait(false)];
        }

        foreach (var candidate in candidates)
        {
            if (await tickets.GetAsync(candidate, ct).ConfigureAwait(false) is not null)
            {
                return candidate;
            }

            await RetireTicketAsync(candidate, repoLockHeld, ct).ConfigureAwait(false);
        }

        return null;
    }

    public Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default) =>
        RetireTicketAsync(ticketId, repoLockHeld: false, ct);

    /// <summary>Stops any active execution for a removed ticket and retires its workflow row so locks are released.</summary>
    internal async Task RetireTicketAsync(string ticketId, bool repoLockHeld = false, CancellationToken ct = default)
    {
        var initial = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        var repoLock = !repoLockHeld && initial?.Workspace_Mode == "localBranch"
            ? _locks.GetOrAdd("repo:" + initial.Project_Id, _ => new SemaphoreSlim(1, 1))
            : null;
        if (repoLock is not null)
        {
            await RequestTiming.WaitForLockAsync(repoLock, ct).ConfigureAwait(false);
        }

        try
        {
            var gate = _locks.GetOrAdd(ticketId, _ => new SemaphoreSlim(1, 1));
            await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
            try
            {
                CancelVerification(ticketId);
                ReleaseWorkspaceWatch(ticketId);
                var now = Now();
                await db.WriteAsync(async (c, tx) =>
                {
                    var row = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(
                        $"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId", new
                        {
                            ticketId,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (row is null)
                    {
                        return;
                    }

                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE step_runs SET status = 'cancelled', outcome_code = 'ticketRemoved', ended_at = @now
                        WHERE ticket_id = @ticketId AND status = 'running'
                        """, new
                        {
                            ticketId,
                            now,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE test_results SET status = 'aborted', detail = 'The ticket was removed.', ended_at = @now
                        WHERE ticket_id = @ticketId AND status = 'running'
                        """, new
                        {
                            ticketId,
                            now,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE ticket_workflow SET col = 'backlog', substate = 'idle', reason = 'ticketRemoved', detail = NULL,
                            pending_ticket_version = NULL, auto_version = NULL, waiting = NULL, waiting_detail = NULL, delivery = NULL,
                            updated_at = @now
                        WHERE ticket_id = @ticketId
                        """, new
                        {
                            ticketId,
                            now,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                await EndStepSessionsAsync(ticketId, endNonStepSessions: true).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            repoLock?.Release();
        }
    }

    public async Task<WorkflowDto> ConfirmAcAsync(string ticketId, IReadOnlyList<string> items, CancellationToken ct = default)
    {
        var texts = items.Select(i => (i ?? "").Trim()).Where(i => i.Length > 0).ToList();
        if (texts.Count == 0 || texts.Count > 50 || texts.Any(t => t.Length > 2000))
        {
            throw new WorkflowException("invalid_ac", "Confirm between 1 and 50 acceptance criteria.");
        }

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var ac = texts.Select((t, i) => new AcItemDto($"AC-{i + 1}", t)).ToList();
        await ExecuteAsync(ticketId, new ConfirmAcCommand(), "confirmAc", "user",
            (c, tx, _) => UpsertAcAsync(c, tx, ticketId, ticket.Version, "kanbanshift", "confirmed", ac, ct), ct).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    public Task RunIdleStepAsync(string ticketId, CancellationToken ct = default) =>
        ExecuteAsync(ticketId, new RunStepCommand(HandBack: true), "handBack", "user", null, ct);

    public async Task<WorkflowDto> CommandAsync(string ticketId, string action, string? text, Column? target, CancellationToken ct = default)
    {
        WorkflowCommand command = action switch
        {
            "retry" => new RetryCommand(),
            "runStep" => new RunStepCommand(),
            "cancel" => new CancelCommand(),
            "runTests" => new RunTestsCommand(),
            "changeCode" => new ReworkCommand(false, RequireText(text)),
            "changeScope" => new ReworkCommand(true, RequireText(text)),
            "drag" => new DragCommand(target ?? throw new WorkflowException("invalid", "Choose a column.")),
            "continue" => new ContinueCommand(),
            "approveImplementation" => new ApproveImplementationCommand(),
            _ => throw new WorkflowException("unknown_action", "Unknown workflow action."),
        };
        Func<SqliteConnection, SqliteTransaction, Row, Task>? before = null;
        if (command is ApproveImplementationCommand)
        {
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
            var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
            var plan = await ReadPlanAsync(ticketId, "approved", ct).ConfigureAwait(false);
            if (ticket is null || row?.Auto_Version != ticket.Version || plan?.TicketVersion != ticket.Version
                || row.Workspace_Path is not { } path || !(await TicketTreeAsync(row, path, ct).ConfigureAwait(false)).IsClean)
            {
                throw new WorkflowException("stale_plan", "Check the ticket version, approved plan and workspace before implementing.");
            }

            before = async (c, tx, current) =>
            {
                var fingerprint = await c.ExecuteScalarAsync<string>(new CommandDefinition("""
                    SELECT fingerprint_end FROM review_results WHERE ticket_id=@ticketId AND revision=@revision AND plan_version=@version
                    AND ticket_version=@ticketVersion AND effective='passed' AND kind='plan' ORDER BY rowid DESC LIMIT 1
                    """, new { ticketId, revision = current.Revision, version = plan.Version, ticketVersion = ticket.Version }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (current.Revision != row.Revision || fingerprint is null || fingerprint != (await workspaces.FingerprintAsync(path, ct).ConfigureAwait(false)).Tree)
                {
                    throw new WorkflowException("stale_plan", "The workspace changed after plan review.");
                }
            };
        }

        if (command is ContinueCommand)
        {
            // D30: continuing after a requirement change confirms the new version's Jira AC (as Start did for the first one).
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
            var jiraAc = ticket.AcceptanceCriteria.Where(a => a.State != "removed").Select(a => new AcItemDto(a.Key, a.Text)).ToList();
            if (jiraAc.Count > 0)
            {
                before = (c, tx, _) => UpsertAcAsync(c, tx, ticketId, ticket.Version, "jira", "confirmed", jiraAc, ct);
            }
            else
            {
                before = (c, tx, _) => UpsertAcAsync(c, tx, ticketId, ticket.Version, "kanbanshift", "proposed", [], ct);
            }
        }

        await ExecuteAsync(ticketId, command, action, "user", before, ct).ConfigureAwait(false);
        if (command is ReworkCommand or CancelCommand && await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is { Workspace_Path: { } hookPath } hookRow)
        {
            await automation.FireAsync(command is ReworkCommand ? "OnReworkRequested" : "OnSessionCancelled",
                new(hookRow.Project_Id, ticketId, hookPath, hookRow.Col), ct).ConfigureAwait(false);
        }
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    private static string RequireText(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0 || value.Length > 20_000)
        {
            throw new WorkflowException("invalid_message", "Describe the change first.");
        }

        return value;
    }

    private sealed class AbortDecisionException : Exception;

    /// <summary>
    /// Runs one command: decide, persist (state + transition + event, plus <paramref name="before"/> and <paramref name="afterDecide"/>
    /// in the same transaction), then run the effects in the background. Rejections throw <see cref="WorkflowException"/>; ignored commands
    /// change nothing.
    /// </summary>
    internal async Task<Decision> ExecuteAsync(string ticketId, WorkflowCommand command, string cause, string actor,
        Func<SqliteConnection, SqliteTransaction, Row, Task>? before, CancellationToken ct, (string ProjectId, int TicketVersion)? ensureRow = null,
        Func<SqliteConnection, SqliteTransaction, Row, Decision, Task<bool>>? afterDecide = null,
        Func<SqliteConnection, SqliteTransaction, Row, WorkflowCommand, Task<WorkflowCommand>>? adjustCommand = null)
    {
        var gate = _locks.GetOrAdd(ticketId, _ => new SemaphoreSlim(1, 1));
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        Decision decision;
        WorkflowState? loadedState = null;
        try
        {
            var ticketVersion = ensureRow?.TicketVersion ?? (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false))?.Version;
            try
            {
                decision = await db.WriteAsync(async (c, tx) =>
                {
                    if (ensureRow is { } e)
                    {
                        await c.ExecuteAsync(new CommandDefinition(
                            """
                            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, revision, updated_at)
                            VALUES (@ticketId, @project, 'backlog', 'idle', 1, @now) ON CONFLICT(ticket_id) DO NOTHING
                            """, new
                            {
                                ticketId,
                                project = e.ProjectId,
                                now = Now(),
                            }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    }

                    var row = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition($"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId",
                        new
                        {
                            ticketId,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    if (row is null)
                    {
                        if (command is RunStepCommand { HandBack: true })
                        {
                            return Decision.Ignore(WorkflowState.New);
                        }

                        throw new WorkflowException("not_started", "This ticket has not been started.");
                    }

                    var state = row.State;
                    loadedState = state;
                    if (before is not null)
                    {
                        await before(c, tx, row).ConfigureAwait(false);
                    }

                    var hasAc = await HasConfirmedAcAsync(c, tx, ticketId, ticketVersion, ct).ConfigureAwait(false);
                    var hasApprovedPlan = await HasApprovedPlanAsync(c, tx, ticketId, ticketVersion, ct).ConfigureAwait(false);
                    var activeRunId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "SELECT id FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' LIMIT 1", new
                        {
                            ticketId,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    var effectiveCommand = adjustCommand is null
                        ? command
                        : await adjustCommand(c, tx, row, command).ConfigureAwait(false);
                    var d = WorkflowDecider.Decide(state, effectiveCommand, new DecideContext(hasAc, options.Limits, hasApprovedPlan, activeRunId));
                    if (d.Error is not null)
                    {
                        throw new WorkflowException(d.Error, d.ErrorMessage ?? d.Error);
                    }

                    if (!d.Changed && d.Effects.Count == 0)
                    {
                        return d;
                    }

                    if (afterDecide is not null && !await afterDecide(c, tx, row, d).ConfigureAwait(false))
                    {
                        throw new AbortDecisionException();
                    }

                    foreach (var effect in d.Effects)
                    {
                        switch (effect)
                        {
                            case StopStepEffect stop:
                                await c.ExecuteAsync(new CommandDefinition(
                                    "UPDATE step_runs SET status = @status, ended_at = @now WHERE ticket_id = @ticketId AND status = 'running'", new
                                    {
                                        ticketId,
                                        status = stop.Status,
                                        now = Now(),
                                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                                break;
                            case InvalidateResultsEffect:
                                await c.ExecuteAsync(new CommandDefinition(
                                    "UPDATE review_results SET effective = 'stale' WHERE ticket_id = @ticketId AND kind = 'code' AND effective = 'passed'", new
                                    {
                                        ticketId,
                                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                                await c.ExecuteAsync(new CommandDefinition(
                                    "UPDATE test_results SET status = 'stale' WHERE ticket_id = @ticketId AND status = 'passed'", new
                                    {
                                        ticketId,
                                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                                break;
                            default:
                                break;
                        }
                    }

                    await SaveAsync(c, tx, row, state, d.State, cause, actor, ct).ConfigureAwait(false);
                    return d;
                }, ct).ConfigureAwait(false);
            }
            catch (AbortDecisionException)
            {
                return Decision.Ignore(loadedState ?? WorkflowState.New);
            }
        }
        finally
        {
            gate.Release();
        }

        if (decision.Changed || decision.Effects.Count > 0)
        {
            outbox.Notify();
        }

        if (decision.Effects.Count > 0)
        {
            var revision = decision.State.Revision;
            var effects = decision.Effects;
            Track(Task.Run(() => RunEffectsAsync(ticketId, revision, effects)));
        }

        return decision;
    }

    private async Task SaveAsync(SqliteConnection c, SqliteTransaction tx, Row row, WorkflowState from, WorkflowState to, string cause, string actor,
        CancellationToken ct)
    {
        var now = Now();
        await c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE ticket_workflow SET col = @col, substate = @substate, reason = @reason, detail = @detail, revision = @revision,
                used_plan_review = @pr, used_testing = @te, used_code_review = @cr, used_implementation = @im, invalid_retries = @inv,
                pending_ticket_version = @pending, auto_version = @automatic, waiting = NULL, waiting_detail = NULL, updated_at = @now
            WHERE ticket_id = @ticketId
            """, new
            {
                ticketId = row.Ticket_Id,
                col = ColumnDb(to.Column),
                substate = SubstateDb(to.Substate),
                reason = to.Reason,
                detail = to.Detail,
                revision = to.Revision,
                pr = to.Used.PlanReview,
                te = to.Used.Testing,
                cr = to.Used.CodeReview,
                im = to.Used.Implementation,
                inv = to.InvalidRetries,
                pending = to.PendingTicketVersion,
                automatic = to.AutoVersion,
                now,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        if (from.Column != to.Column || from.Substate != to.Substate || from.Reason != to.Reason || from.Revision != to.Revision)
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO workflow_transitions(id, ticket_id, from_col, from_substate, to_col, to_substate, reason, cause, actor, revision, at)
                VALUES (@id, @ticketId, @fromCol, @fromSub, @toCol, @toSub, @reason, @cause, @actor, @revision, @now)
                """, new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    ticketId = row.Ticket_Id,
                    fromCol = ColumnDb(from.Column),
                    fromSub = SubstateDb(from.Substate),
                    toCol = ColumnDb(to.Column),
                    toSub = SubstateDb(to.Substate),
                    reason = to.Reason,
                    cause,
                    actor,
                    revision = to.Revision,
                    now,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }

        await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.Changed, new
        {
            ticketId = row.Ticket_Id,
            column = ColumnDb(to.Column),
            substate = SubstateDb(to.Substate),
            reason = to.Reason,
            revision = to.Revision,
        }, row.Project_Id, row.Ticket_Id, at: time.GetUtcNow()), ct).ConfigureAwait(false);
    }

    private static Task<int> UpsertAcAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, int ticketVersion, string source, string status,
        IReadOnlyList<AcItemDto> items, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO workflow_ac(ticket_id, ticket_version, source, status, items_json, created_at, confirmed_at)
            VALUES (@ticketId, @ticketVersion, @source, @status, @items, @now, CASE WHEN @status = 'confirmed' THEN @now END)
            ON CONFLICT(ticket_id, ticket_version) DO UPDATE SET source = excluded.source, status = excluded.status,
                items_json = excluded.items_json, confirmed_at = excluded.confirmed_at
            """, new
            {
                ticketId,
                ticketVersion,
                source,
                status,
                items = StepContracts.Json(items),
                now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct));

    private static async Task<bool> HasConfirmedAcAsync(SqliteConnection c, SqliteTransaction? tx, string ticketId, int? ticketVersion, CancellationToken ct)
    {
        var sql = ticketVersion is { } version
            ? """
              SELECT COUNT(*) FROM workflow_ac
              WHERE ticket_id = @ticketId AND ticket_version = @version AND status = 'confirmed' AND items_json <> '[]'
              """
            : """
              SELECT COUNT(*) FROM workflow_ac
              WHERE ticket_id = @ticketId AND status = 'confirmed' AND items_json <> '[]'
                  AND ticket_version = (SELECT MAX(ticket_version) FROM workflow_ac WHERE ticket_id = @ticketId)
              """;
        return await c.ExecuteScalarAsync<long>(new CommandDefinition(sql, new
        {
            ticketId,
            version = ticketVersion,
        }, tx, cancellationToken: ct)).ConfigureAwait(false) > 0;
    }

    private static async Task<bool> HasApprovedPlanAsync(SqliteConnection c, SqliteTransaction? tx, string ticketId, int? ticketVersion, CancellationToken ct)
    {
        var sql = ticketVersion is { } version
            ? """
              SELECT COUNT(*) FROM plans
              WHERE ticket_id = @ticketId AND ticket_version = @version AND status = 'approved'
                  AND version = (SELECT MAX(version) FROM plans WHERE ticket_id = @ticketId AND status <> 'superseded')
              """
            : """
              SELECT COUNT(*) FROM plans
              WHERE ticket_id = @ticketId AND status = 'approved'
                  AND version = (SELECT MAX(version) FROM plans WHERE ticket_id = @ticketId AND status <> 'superseded')
              """;
        return await c.ExecuteScalarAsync<long>(new CommandDefinition(sql, new
        {
            ticketId,
            version = ticketVersion,
        }, tx, cancellationToken: ct)).ConfigureAwait(false) > 0;
    }

    internal int TrackedBackgroundTaskCount => _background.Count;

    internal void Track(Task task)
    {
        if (task.IsCompleted)
        {
            return;
        }

        var id = Interlocked.Increment(ref _backgroundSeq);
        var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _background[id] = removed.Task;
        _ = task.ContinueWith(completed =>
        {
            if (completed.IsFaulted)
            {
                _ = completed.Exception;
            }

            try
            {
                _background.TryRemove(id, out _);
            }
            finally
            {
                removed.TrySetResult();
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal async Task<Row?> ReadRowAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition($"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId", new
        {
            ticketId,
        }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    // ================================================================ mapping

    internal static string ColumnDb(Column c) => JsonNamingPolicy.CamelCase.ConvertName(c.ToString());

    internal static Column ColumnOf(string value) => Enum.Parse<Column>(value, ignoreCase: true);

    internal static string SubstateDb(Substate s) => JsonNamingPolicy.CamelCase.ConvertName(s.ToString());

    internal static Substate SubstateOf(string value) => Enum.Parse<Substate>(value, ignoreCase: true);

    /// <summary>A model id or alias from the CLI's own list; an empty or unusual value means the CLI's default model.</summary>
    internal static string? AgentModel(string? model)
    {
        var trimmed = model?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 100 || trimmed.StartsWith('-'))
        {
            return null;
        }

        return trimmed;
    }

    /// <summary>A reasoning effort word (low … max); anything else means the CLI's default effort.</summary>
    internal static string? AgentEffort(string? effort)
    {
        var trimmed = effort?.Trim();
        return EffortLevels.IsValid(trimmed) ? trimmed : null;
    }

    internal static string KindDb(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "claudeCode",
        ProviderKind.Codex => "codex",
        ProviderKind.GeminiCli => "geminiCli",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported provider."),
    };

    internal static ProviderKind? KindOf(string? value) => value switch
    {
        "claudeCode" => ProviderKind.ClaudeCode,
        "codex" => ProviderKind.Codex,
        "geminiCli" => ProviderKind.GeminiCli,
        _ => null,
    };
}
