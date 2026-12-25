using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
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
using KanbanShift.Modules.Workflow.Context;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

public sealed class WorkflowOptions
{
    public RetryLimits Limits { get; set; } = new();

    /// <summary>D17: verification runs at the same time across all tickets.</summary>
    public int MaxConcurrentVerifications { get; set; } = 1;

    /// <summary>D35: how long the agent that classifies failed tests may run. After that the cause is unknown.</summary>
    public TimeSpan TriageTimeout { get; set; } = TimeSpan.FromMinutes(5);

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
    ITestRunCollector testCollector,
    ITestFailureTriage testTriage,
    EvidencePaths evidencePaths,
    StepAgents stepAgents,
    AgentChoices agentChoices,
    SharedContext sharedContext,
    ProcessLauncher launcher,
    SecretRedactor redactor,
    WorkflowOptions options,
    TimeProvider time,
    ILogger<WorkflowEngine> log,
    IAppSettings? appSettings = null,
    IServiceProvider? services = null) : IWorkflow, ITicketRemovalHook, IHostedService, IDisposable
{
    private readonly KeyedResources<SemaphoreSlim> _locks = new(() => new SemaphoreSlim(1, 1));
    private readonly ConcurrentDictionary<long, Task> _background = new();
    private readonly ConcurrentDictionary<string, (string Path, IDisposable Handle)> _workspaceWatches = new(StringComparer.Ordinal);
    private long _backgroundSeq;

    private const string Columns = """
        ticket_id, project_id, col, substate, reason, detail, revision, used_testing, used_code_review, used_implementation,
        invalid_retries, workspace_path, workspace_mode, branch, code_provider, code_profile_id, review_provider, review_profile_id, started_at, updated_at,
        pending_ticket_version, auto_version, code_model, code_effort, review_model, review_effort, base_branch, base_sha,
        implement_source, implement_ticket_version, implement_revision, skipped_steps, team_json
        """;

    internal sealed record Row(
        string Ticket_Id,
        string Project_Id,
        string Col,
        string Substate,
        string? Reason,
        string? Detail,
        long Revision,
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
        string? Base_Sha = null,
        string? Implement_Source = null,
        long? Implement_Ticket_Version = null,
        long? Implement_Revision = null,
        long Skipped_Steps = 0,
        string? Team_Json = null)
    {
        public WorkflowState State => new(ColumnOf(Col), SubstateOf(Substate), Reason, Detail, (int)Revision,
            new Budget((int)Used_Testing, (int)Used_Code_Review, (int)Used_Implementation), (int)Invalid_Retries,
            (int?)Pending_Ticket_Version, (int?)Auto_Version,
            Implement_Source is { } source && Implement_Ticket_Version is { } version && Implement_Revision is { } revision
                ? new ImplementPermission(source, (int)version, (int)revision)
                : null, (SkippedSteps)Skipped_Steps);

        /// <summary>D38: the agents of the ticket besides its Lead and its reviewer.</summary>
        public TeamDto Team => TeamSettings.Parse(Team_Json);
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
            await StepAgents.CloseOrphansAsync(c, tx, null, StepAgentStatus.Interrupted, "KanbanShift was closed while this agent worked.", now,
                cancellationToken).ConfigureAwait(false);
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
                var next = state.PendingTicketVersion is null
                    ? state.To(state.Column, Contracts.Substate.Interrupted, WorkflowReasons.AppRestarted,
                        "KanbanShift was closed while this step was running. Retry it when you are ready.")
                    : WorkflowDecider.Hold(state).State;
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

        await RecoverTeamsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        ReleaseAllWorkspaceWatches();

        foreach (var ticketId in _verifications.Keys.Concat(_triages.Keys))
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

        _locks.Dispose();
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

    private void ValidateProviders(ProviderKind codeProvider, ProviderKind? reviewProvider)
    {
        var codeCaps = agentLauncher.CapabilitiesOf(codeProvider);
        if (codeCaps.BlockedReason is { } codeBlocked)
        {
            throw new WorkflowException("provider_blocked", codeBlocked);
        }

        if (!codeCaps.ApprovalRequests || !codeCaps.SupportsStructuredOutput)
        {
            throw new WorkflowException("provider_blocked", AgentCapabilities.NoHostApproval);
        }

        if (reviewProvider is { } rp)
        {
            var reviewCaps = agentLauncher.CapabilitiesOf(rp);
            if (reviewCaps.BlockedReason is { } reviewBlocked)
            {
                throw new WorkflowException("provider_blocked", reviewBlocked);
            }

            if (!reviewCaps.ReadOnly || !reviewCaps.SupportsStructuredOutput)
            {
                throw new WorkflowException("provider_blocked", "This CLI does not support verified structured review output.");
            }
        }
    }

    public async Task<WorkflowDto> StartTicketAsync(string ticketId, StartTicketRequest request, CancellationToken ct = default)
    {
        ValidateProviders(request.CodeProvider, request.ReviewProvider);

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var project = await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false)
                      ?? throw new WorkflowException("not_found", "The ticket's project no longer exists.");
        var team = await TeamForStartAsync(request.Team, project.Id, ct).ConfigureAwait(false);
        var existing = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (existing is not null && existing.Col != "backlog")
        {
            throw new WorkflowException("already_started", "This ticket is already in the workflow.");
        }

        if (!request.Skip && request.OpenTerminal && request.TargetColumn is { } requestedTarget
            && requestedTarget is not (Column.Backlog or Column.Done or Column.Explain))
        {
            var revision = existing is not null ? (int)existing.Revision : 1;
            await using var readConn = await db.OpenReadAsync(ct).ConfigureAwait(false);
            if (!await HasPassedExplainAsync(readConn, null, ticketId, ticket.Version, revision, ct).ConfigureAwait(false))
            {
                throw new WorkflowException("explain_required",
                    "A successful Explain for the current ticket version and revision is required before starting at a later column.");
            }
        }

        // D17 repository lock: one Local Branch ticket per repository at a time (they share the user's working folder).
        // Checking and switching the branch happen under one per-project lock so two starts cannot race.
        using var repoLockReference = _locks.Rent("repo:" + project.Id);
        var repoLock = repoLockReference.Value;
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

            var jiraAc = ticket.AcceptanceCriteria.Where(a => a.State != "removed").Select(a => new AcItemDto(a.Key, a.Text)).ToList();
            await ExecuteAsync(ticketId, new StartCommand(request.OpenTerminal, request.TargetColumn, request.Skip), "start", "user", async (c, tx, row) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                UPDATE ticket_workflow SET workspace_path = @path, workspace_mode = @mode, branch = @branch, code_provider = @code,
                    code_profile_id = @codeProfile, review_provider = @review, review_profile_id = @reviewProfile, started_at = @now,
                    code_model = @codeModel, code_effort = @codeEffort, review_model = @reviewModel, review_effort = @reviewEffort,
                    base_branch = @baseBranch, base_sha = @baseSha, team_json = @team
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
                        team = TeamSettings.ToJson(team),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (jiraAc.Count > 0)
                {
                    // D30: AC taken deterministically from Jira are confirmed by starting the ticket.
                    await UpsertAcAsync(c, tx, ticketId, ticket.Version, "jira", "confirmed", jiraAc, ct).ConfigureAwait(false);
                }
            }, ct, ensureRow: (ticket.ProjectId, ticket.Version),
                afterCommit: () => EnsureWorkspaceWatched(project.Id, ticketId, workspace.Path)).ConfigureAwait(false);

            await SaveProjectDefaultsAsync(project.Id, request, ct).ConfigureAwait(false);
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
        using var repoLockReference = !repoLockHeld && initial?.Workspace_Mode == "localBranch"
            ? _locks.Rent("repo:" + initial.Project_Id)
            : null;
        var repoLock = repoLockReference?.Value;
        if (repoLock is not null)
        {
            await RequestTiming.WaitForLockAsync(repoLock, ct).ConfigureAwait(false);
        }

        try
        {
            using var gateReference = _locks.Rent(ticketId);
            var gate = gateReference.Value;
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
                    await StepAgents.CloseOrphansAsync(c, tx, ticketId, StepAgentStatus.Cancelled, "The ticket was removed.", now, ct).ConfigureAwait(false);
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
                            implement_source = NULL, implement_ticket_version = NULL, implement_revision = NULL,
                            updated_at = @now
                        WHERE ticket_id = @ticketId
                        """, new
                        {
                            ticketId,
                            now,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                await EndStepSessionsAsync(ticketId, endNonStepSessions: true).ConfigureAwait(false);
                await TeamStoppedAsync(ticketId).ConfigureAwait(false);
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
        if (texts.Count > 50 || texts.Any(t => t.Length > 2000))
        {
            throw new WorkflowException("invalid_ac", "Confirm up to 50 acceptance criteria (each under 2000 characters).");
        }

        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
        var hasJiraAc = ticket.AcFound && ticket.AcceptanceCriteria.Any(a => a.State != "removed");
        if (texts.Count == 0 && hasJiraAc)
        {
            throw new WorkflowException("invalid_ac", "Confirm between 1 and 50 acceptance criteria.");
        }

        var ac = texts.Select((t, i) => new AcItemDto($"AC-{i + 1}", t)).ToList();
        await ExecuteAsync(ticketId, new ConfirmAcCommand(), "confirmAc", "user",
            (c, tx, _) => UpsertAcAsync(c, tx, ticketId, ticket.Version, "kanbanshift", "confirmed", ac, ct), ct).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    public Task RunIdleStepAsync(string ticketId, CancellationToken ct = default) =>
        ExecuteAsync(ticketId, new RunStepCommand(HandBack: true), "handBack", "user", null, ct);

    internal sealed record ResumeFloor(long CodeRowId, long ReviewRowId);

    private static string ProjectDefaultsKey(string projectId) => "project_defaults:" + projectId;

    private static string WorkflowSettingsKey(string projectId) => "project_workflow_settings:" + projectId;

    private static string ResumeFloorKey(string ticketId) => "wf_resume_floor:" + ticketId;

    internal async Task<ResumeFloor> ReadResumeFloorAsync(string ticketId, CancellationToken ct = default)
    {
        if (appSettings is null)
        {
            return new ResumeFloor(0, 0);
        }

        var raw = await appSettings.GetValueAsync(ResumeFloorKey(ticketId), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ResumeFloor(0, 0);
        }

        try
        {
            return JsonSerializer.Deserialize<ResumeFloor>(raw, EventEnvelope.Json) ?? new ResumeFloor(0, 0);
        }
        catch (JsonException)
        {
            return new ResumeFloor(0, 0);
        }
    }

    private sealed record ProjectDefaultsRow(
        string? Code_Provider,
        string? Code_Profile_Id,
        string? Review_Provider,
        string? Review_Profile_Id);

    public async Task<ProjectWorkflowDefaultsDto?> GetProjectDefaultsAsync(string projectId, CancellationToken ct = default)
    {
        if (appSettings is not null)
        {
            var raw = await appSettings.GetValueAsync(ProjectDefaultsKey(projectId), ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    var saved = JsonSerializer.Deserialize<ProjectWorkflowDefaultsDto>(raw, EventEnvelope.Json);
                    if (saved is not null && Enum.IsDefined(saved.CodeProvider))
                    {
                        return saved;
                    }
                }
                catch (JsonException)
                {
                    // Fall through to latest configured ticket fallback.
                }
            }
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QueryFirstOrDefaultAsync<ProjectDefaultsRow>(new CommandDefinition(
            """
            SELECT code_provider, code_profile_id, review_provider, review_profile_id
            FROM ticket_workflow
            WHERE project_id = @projectId
              AND COALESCE(reason, '') <> 'ticketRemoved'
              AND code_provider IS NOT NULL AND TRIM(code_provider) <> ''
              AND workspace_path IS NOT NULL AND TRIM(workspace_path) <> ''
              AND branch IS NOT NULL AND TRIM(branch) <> ''
            ORDER BY COALESCE(started_at, updated_at) DESC, updated_at DESC
            LIMIT 1
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);

        if (row is null || KindOf(row.Code_Provider) is not { } codeProvider)
        {
            return null;
        }

        return new ProjectWorkflowDefaultsDto(
            codeProvider,
            string.IsNullOrWhiteSpace(row.Code_Profile_Id) ? null : row.Code_Profile_Id,
            KindOf(row.Review_Provider),
            string.IsNullOrWhiteSpace(row.Review_Profile_Id) ? null : row.Review_Profile_Id);
    }

    /// <summary>D11: plan approval is on unless the user turned it off for the project.</summary>
    public async Task<ProjectWorkflowSettingsDto> GetWorkflowSettingsAsync(string projectId, CancellationToken ct = default)
    {
        var raw = appSettings is null ? null : await appSettings.GetValueAsync(WorkflowSettingsKey(projectId), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ProjectWorkflowSettingsDto();
        }

        try
        {
            return JsonSerializer.Deserialize<ProjectWorkflowSettingsDto>(raw, EventEnvelope.Json) ?? new ProjectWorkflowSettingsDto();
        }
        catch (JsonException)
        {
            return new ProjectWorkflowSettingsDto();
        }
    }

    public async Task<ProjectWorkflowSettingsDto> SaveWorkflowSettingsAsync(string projectId, ProjectWorkflowSettingsDto settings, CancellationToken ct = default)
    {
        _ = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Project not found.");
        if (appSettings is not null)
        {
            await appSettings.SetValueAsync(WorkflowSettingsKey(projectId), JsonSerializer.Serialize(settings, EventEnvelope.Json), ct)
                .ConfigureAwait(false);
        }

        return settings;
    }

    private async Task SaveProjectDefaultsAsync(string projectId, StartTicketRequest request, CancellationToken ct)
    {
        if (appSettings is null)
        {
            return;
        }

        var dto = new ProjectWorkflowDefaultsDto(
            request.CodeProvider,
            string.IsNullOrWhiteSpace(request.CodeProfileId) ? null : request.CodeProfileId,
            request.ReviewProvider,
            request.ReviewProvider is null || string.IsNullOrWhiteSpace(request.ReviewProfileId) ? null : request.ReviewProfileId);
        await appSettings.SetValueAsync(ProjectDefaultsKey(projectId), JsonSerializer.Serialize(dto, EventEnvelope.Json), ct)
            .ConfigureAwait(false);
    }

    internal static bool IsPersistedConfigured([NotNullWhen(true)] Row? row) =>
        row is not null
        && row.Reason != "ticketRemoved"
        && !string.IsNullOrWhiteSpace(row.Code_Provider)
        && !string.IsNullOrWhiteSpace(row.Workspace_Path)
        && !string.IsNullOrWhiteSpace(row.Branch);

    private static string? ValidateModelOverride(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        return AgentModel(model) ?? throw new WorkflowException("invalid", "Model identifier is invalid.");
    }

    private static string? ValidateEffortOverride(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
        {
            return null;
        }

        return AgentEffort(effort) ?? throw new WorkflowException("invalid", "Reasoning effort level is invalid.");
    }

    /// <summary>
    /// Saves or resets per-ticket coding/review model and effort overrides for future structured steps.
    /// No-op when values are unchanged. Never restarts a live PTY or alters approvals.
    /// </summary>
    public async Task<WorkflowDto> UpdateModelsAsync(string ticketId, UpdateTicketModelsRequest request, CancellationToken ct = default)
    {
        var codeModel = ValidateModelOverride(request.CodeModel);
        var codeEffort = ValidateEffortOverride(request.CodeEffort);
        var reviewModel = ValidateModelOverride(request.ReviewModel);
        var reviewEffort = ValidateEffortOverride(request.ReviewEffort);

        using var gateReference = _locks.Rent(ticketId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        try
        {
            var now = Now();
            var result = await db.WriteAsync(async (c, tx) =>
            {
                var row = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(
                    $"SELECT {Columns} FROM ticket_workflow WHERE ticket_id = @ticketId", new
                    {
                        ticketId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (!IsPersistedConfigured(row))
                {
                    throw new WorkflowException("not_started", "Set up this ticket before customizing its model.");
                }

                if (string.Equals(row.Code_Model, codeModel, StringComparison.Ordinal)
                    && string.Equals(row.Code_Effort, codeEffort, StringComparison.Ordinal)
                    && string.Equals(row.Review_Model, reviewModel, StringComparison.Ordinal)
                    && string.Equals(row.Review_Effort, reviewEffort, StringComparison.Ordinal))
                {
                    return (Updated: false, CodeChanged: false, ReviewChanged: false, MaxStepRunRowId: 0L);
                }

                var prevReviewSeparate = row.Review_Provider is not null || row.Review_Model is not null;
                var nextReviewSeparate = row.Review_Provider is not null || reviewModel is not null;
                var prevReviewModel = prevReviewSeparate ? row.Review_Model : row.Code_Model;
                var prevReviewEffort = prevReviewSeparate ? row.Review_Effort : (row.Review_Effort ?? row.Code_Effort);
                var nextReviewModel = nextReviewSeparate ? reviewModel : codeModel;
                var nextReviewEffort = nextReviewSeparate ? reviewEffort : (reviewEffort ?? codeEffort);

                var codeChanged = !string.Equals(row.Code_Model, codeModel, StringComparison.Ordinal)
                                  || !string.Equals(row.Code_Effort, codeEffort, StringComparison.Ordinal);
                var reviewChanged = !string.Equals(prevReviewModel, nextReviewModel, StringComparison.Ordinal)
                                    || !string.Equals(prevReviewEffort, nextReviewEffort, StringComparison.Ordinal);

                var maxStepRunRowId = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COALESCE(MAX(rowid), 0) FROM step_runs WHERE ticket_id = @ticketId", new
                    {
                        ticketId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);

                await c.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE ticket_workflow SET code_model = @codeModel, code_effort = @codeEffort,
                        review_model = @reviewModel, review_effort = @reviewEffort, updated_at = @now
                    WHERE ticket_id = @ticketId
                    """, new
                    {
                        ticketId,
                        codeModel,
                        codeEffort,
                        reviewModel,
                        reviewEffort,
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
                return (Updated: true, CodeChanged: codeChanged, ReviewChanged: reviewChanged, MaxStepRunRowId: maxStepRunRowId);
            }, ct).ConfigureAwait(false);

            if (result.Updated)
            {
                if (appSettings is not null && (result.CodeChanged || result.ReviewChanged))
                {
                    var currentFloor = await ReadResumeFloorAsync(ticketId, ct).ConfigureAwait(false);
                    var nextFloor = currentFloor with
                    {
                        CodeRowId = result.CodeChanged ? Math.Max(currentFloor.CodeRowId, result.MaxStepRunRowId) : currentFloor.CodeRowId,
                        ReviewRowId = result.ReviewChanged ? Math.Max(currentFloor.ReviewRowId, result.MaxStepRunRowId) : currentFloor.ReviewRowId,
                    };
                    await appSettings.SetValueAsync(ResumeFloorKey(ticketId), JsonSerializer.Serialize(nextFloor, EventEnvelope.Json), ct)
                        .ConfigureAwait(false);
                }

                outbox.Notify();
            }
        }
        finally
        {
            gate.Release();
        }

        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    public async Task<WorkflowDto> CommandAsync(string ticketId, string action, string? text, Column? target, bool skip = false, CancellationToken ct = default)
    {
        WorkflowCommand command = action switch
        {
            "retry" => new RetryCommand(),
            "runStep" => new RunStepCommand(),
            "cancel" => new CancelCommand(),
            "runTests" => new RunTestsCommand(),
            "changeCode" => new ReworkCommand(false, RequireText(text)),
            "changeScope" => new ReworkCommand(true, RequireText(text)),
            "drag" => new DragCommand(target ?? throw new WorkflowException("invalid", "Choose a column."), string.IsNullOrWhiteSpace(text) ? null : RequireText(text), skip),
            "continue" => new ContinueCommand(),
            "approveImplementation" => new ApproveImplementationCommand(),
            _ => throw new WorkflowException("unknown_action", "Unknown workflow action."),
        };
        Func<SqliteConnection, SqliteTransaction, Row, Task>? before = null;
        if (command is DragCommand { Target: Column.Explain } or DragCommand { Target: not Column.Backlog, Skip: true })
        {
            var currentRow = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
            if (currentRow is { Col: "backlog" } && IsPersistedConfigured(currentRow))
            {
                return await ReenterAsync(ticketId, currentRow, command, action, ct).ConfigureAwait(false);
            }
        }

        // D23: a plan from an automatic update also needs the workspace it was written for.
        if (command is ApproveImplementationCommand && await ReadRowAsync(ticketId, ct).ConfigureAwait(false) is { Auto_Version: not null } row)
        {
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
            var plan = await ReadPlanAsync(ticketId, "approved", ct).ConfigureAwait(false);
            if (ticket is null || row.Auto_Version != ticket.Version || plan?.TicketVersion != ticket.Version || row.Workspace_Path is not { } path)
            {
                throw new WorkflowException("stale_plan", "Check the ticket version, approved plan and workspace before implementing.");
            }

            await EnsureTicketBranchAsync(row, path, ct).ConfigureAwait(false);
            before = async (c, tx, current) =>
            {
                var fingerprint = await c.ExecuteScalarAsync<string>(new CommandDefinition("""
                    SELECT fingerprint_end FROM review_results WHERE ticket_id=@ticketId AND revision=@revision AND plan_version=@version
                    AND ticket_version=@ticketVersion AND effective='passed' AND kind='plan' ORDER BY rowid DESC LIMIT 1
                    """, new { ticketId, revision = current.Revision, version = plan.Version, ticketVersion = ticket.Version }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (current.Revision != row.Revision || fingerprint is null || fingerprint != (await workspaces.FingerprintAsync(path, ct).ConfigureAwait(false)).Tree)
                {
                    throw new WorkflowException("stale_plan", "The workspace changed after the plan was written.");
                }
            };
        }

        if (command is ContinueCommand)
        {
            // D30: continuing after a requirement change confirms the new version's explicit Jira AC (as Start did for the first one).
            // When Jira has no AC, do not invent or write an empty proposed AC row.
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
            var jiraAc = ticket.AcceptanceCriteria.Where(a => a.State != "removed").Select(a => new AcItemDto(a.Key, a.Text)).ToList();
            if (jiraAc.Count > 0)
            {
                before = (c, tx, _) => UpsertAcAsync(c, tx, ticketId, ticket.Version, "jira", "confirmed", jiraAc, ct);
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

    private async Task<WorkflowDto> ReenterAsync(string ticketId, Row initialRow, WorkflowCommand command, string action, CancellationToken ct)
    {
        var project = await projects.GetAsync(initialRow.Project_Id, ct).ConfigureAwait(false)
                      ?? throw new WorkflowException("not_found", "The ticket's project no longer exists.");

        using var repoLockReference = _locks.Rent("repo:" + project.Id);
        var repoLock = repoLockReference.Value;
        await RequestTiming.WaitForLockAsync(repoLock, ct).ConfigureAwait(false);
        try
        {
            var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
            if (row is null || row.Reason == "ticketRemoved")
            {
                throw new WorkflowException("not_found", "Ticket not found.");
            }

            if (row.Col != "backlog")
            {
                throw new WorkflowException("already_started", "This ticket is already in the workflow.");
            }

            if (!IsPersistedConfigured(row) || row.Workspace_Path is not { } workspacePath)
            {
                throw new WorkflowException("workspace_missing", "The ticket workspace configuration is missing. Set up the ticket again.");
            }

            if (KindOf(row.Code_Provider) is not { } codeProvider)
            {
                throw new WorkflowException("not_started", "Set up this ticket before starting Explain.");
            }

            ValidateProviders(codeProvider, KindOf(row.Review_Provider));

            if (!Directory.Exists(workspacePath))
            {
                throw new WorkflowException("workspace_missing", "The ticket workspace folder is missing. Set up the ticket again to recover it.");
            }

            if (row.Workspace_Mode == "localBranch"
                && await LocalBranchHolderAsync(project.Id, ticketId, repoLockHeld: true, ct).ConfigureAwait(false) is { } holder)
            {
                var key = (await tickets.GetAsync(holder, ct).ConfigureAwait(false))?.IssueKey ?? "Another ticket";
                throw new WorkflowException("local_branch_busy",
                    $"{key} is already working on a Local Branch in this repository. Finish it or move it back to Backlog, or set up this ticket in a worktree.");
            }

            if (await VerifyWorkspaceBranchAsync(row, ct).ConfigureAwait(false) is { } branchProblem)
            {
                throw new WorkflowException("workspace_invalid", branchProblem.Detail ?? "The workspace branch changed. Set up the ticket again to recover it.");
            }

            if (await automation.FireAsync("BeforeTicketStart", new(project.Id, ticketId, project.RepoPath, "backlog"), ct).ConfigureAwait(false) is { } problem)
            {
                throw new WorkflowException("hook_failed", problem);
            }

            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new WorkflowException("not_found", "Ticket not found.");
            var jiraAc = ticket.AcceptanceCriteria.Where(a => a.State != "removed").Select(a => new AcItemDto(a.Key, a.Text)).ToList();
            Func<SqliteConnection, SqliteTransaction, Row, Task> before = async (c, tx, current) =>
            {
                if (current.Col != "backlog")
                {
                    throw new WorkflowException("already_started", "This ticket is already in the workflow.");
                }

                if (jiraAc.Count > 0)
                {
                    await UpsertAcAsync(c, tx, ticketId, ticket.Version, "jira", "confirmed", jiraAc, ct).ConfigureAwait(false);
                }
            };
            await ExecuteAsync(ticketId, command, action, "user", before, ct,
                afterCommit: () => EnsureWorkspaceWatched(project.Id, ticketId, workspacePath)).ConfigureAwait(false);
        }
        finally
        {
            repoLock.Release();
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
        Func<SqliteConnection, SqliteTransaction, Row, WorkflowCommand, Task<WorkflowCommand>>? adjustCommand = null,
        Action? afterCommit = null)
    {
        using var gateReference = _locks.Rent(ticketId);
        var gate = gateReference.Value;
        await RequestTiming.WaitForLockAsync(gate, ct).ConfigureAwait(false);
        Decision decision;
        WorkflowState? loadedState = null;
        try
        {
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
            var ticketVersion = ensureRow?.TicketVersion ?? ticket?.Version;
            var allowZeroAc = ticket is not null && AllowsZeroAc(ticket);
            var projectId = ensureRow?.ProjectId ?? ticket?.ProjectId;
            var requirePlanApproval = projectId is null || (await GetWorkflowSettingsAsync(projectId, ct).ConfigureAwait(false)).RequirePlanApproval;
            var autoWriteProblem = command is StepCompletedCommand { Step: Column.Plan, Outcome.Kind: OutcomeKind.Passed }
                ? await AutoWriteProblemAsync(ticketId, ct).ConfigureAwait(false)
                : null;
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
                    var hasPassedExplain = state.Column is Column.Backlog or Column.Explain
                        && await HasPassedExplainAsync(c, tx, ticketId, ticketVersion, state.Revision, ct).ConfigureAwait(false);
                    var activeRunId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "SELECT id FROM step_runs WHERE ticket_id = @ticketId AND status = 'running' LIMIT 1", new
                        {
                            ticketId,
                        }, tx, cancellationToken: ct)).ConfigureAwait(false);
                    var effectiveCommand = adjustCommand is null
                        ? command
                        : await adjustCommand(c, tx, row, command).ConfigureAwait(false);
                    var d = WorkflowDecider.Decide(state, effectiveCommand, new DecideContext(hasAc, options.Limits, hasApprovedPlan, activeRunId, allowZeroAc, IsPersistedConfigured(row), hasPassedExplain)
                    {
                        RequirePlanApproval = requirePlanApproval,
                        PlanApprovedByUser = hasApprovedPlan && await UserApprovedPlanAtAsync(c, tx, ticketId, ct).ConfigureAwait(false) is not null,
                        TicketVersion = ticketVersion,
                        WorkVersion = await WorkVersionAsync(c, tx, ticketId, ct).ConfigureAwait(false),
                        AutoWrite = await AutoWriteAsync(c, tx, ticketId, ct).ConfigureAwait(false),
                        AutoWriteProblem = autoWriteProblem,
                    });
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
                                await StepAgents.CloseOrphansAsync(c, tx, ticketId, StepAgentStatus.Cancelled, "The step was stopped.", Now(), ct)
                                    .ConfigureAwait(false);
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
            if ((loadedState is not null && decision.State.Revision != loadedState.Revision)
                || command is RetryCommand or RunStepCommand)
            {
            }

            afterCommit?.Invoke();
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
                used_testing = @te, used_code_review = @cr, used_implementation = @im, invalid_retries = @inv,
                pending_ticket_version = @pending, auto_version = @automatic, waiting = NULL, waiting_detail = NULL, updated_at = @now,
                implement_source = @implementSource, implement_ticket_version = @implementVersion, implement_revision = @implementRevision,
                skipped_steps = @skipped
            WHERE ticket_id = @ticketId
            """, new
            {
                ticketId = row.Ticket_Id,
                col = ColumnDb(to.Column),
                substate = SubstateDb(to.Substate),
                reason = to.Reason,
                detail = to.Detail,
                revision = to.Revision,
                te = to.Used.Testing,
                cr = to.Used.CodeReview,
                im = to.Used.Implementation,
                inv = to.InvalidRetries,
                pending = to.PendingTicketVersion,
                automatic = to.AutoVersion,
                implementSource = to.Implement?.Source,
                implementVersion = to.Implement?.TicketVersion,
                implementRevision = to.Implement?.Revision,
                skipped = (int)to.Skipped,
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

    internal static bool AllowsZeroAc(KanbanShift.Modules.Tickets.Contracts.TicketDetailDto? ticket) =>
        ticket is not null && !ticket.AcFound && ticket.AcceptanceCriteria.All(a => a.State == "removed");

    private static async Task<bool> HasConfirmedAcAsync(SqliteConnection c, SqliteTransaction? tx, string ticketId, int? ticketVersion, CancellationToken ct)
    {
        var sql = ticketVersion is not null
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
        var sql = ticketVersion is not null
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

    /// <summary>When the user approved the latest plan, or null (an approval of an older version does not count).</summary>
    internal static Task<long?> UserApprovedPlanAtAsync(SqliteConnection c, SqliteTransaction? tx, string ticketId, CancellationToken ct) =>
        c.ExecuteScalarAsync<long?>(new CommandDefinition(
            """
            SELECT MAX(at) FROM workflow_transitions
            WHERE ticket_id = @ticketId AND cause = 'approveImplementation' AND actor = 'user'
                AND at >= (SELECT MAX(approved_at) FROM plans WHERE ticket_id = @ticketId AND status = 'approved')
            """, new
            {
                ticketId,
            }, tx, cancellationToken: ct));

    internal static async Task<bool> HasPassedExplainAsync(SqliteConnection c, SqliteTransaction? tx, string ticketId, int? ticketVersion, int revision, CancellationToken ct)
    {
        if (ticketVersion is not { } version)
        {
            return false;
        }

        return await c.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            SELECT COUNT(*) FROM (
                SELECT id, status FROM step_runs
                WHERE ticket_id = @ticketId AND step = 'explain' AND ticket_version = @version AND revision = @revision
                ORDER BY started_at DESC, rowid DESC LIMIT 1
            ) latest
            JOIN explain_results e ON e.step_run_id = latest.id
            WHERE latest.status = 'succeeded'
              AND e.ticket_id = @ticketId
              AND e.ticket_version = @version
              AND e.revision = @revision
            """, new
            {
                ticketId,
                version,
                revision,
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
