using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>Step execution: start an agent step for the current revision and turn its session result into a StepCompleted command.</summary>
internal sealed partial class WorkflowEngine : IEventHandler
{
    internal sealed record StepRow(string Id, string Ticket_Id, string Step, long Attempt, long Revision, long Ticket_Version, long? Plan_Version,
        string Status, string? Session_Id, string? Fingerprint_Start, string Open_Findings_Json, long Started_At, string? Phase, string? Snapshot_Commit,
        string? Team_State_Json, string? Agent_Json)
    {
        /// <summary>What the step started with. Null for a run from before it was stored.</summary>
        public AgentChoiceDto? Agent => Agent_Json is null ? null : JsonSerializer.Deserialize<AgentChoiceDto>(Agent_Json, EventEnvelope.Json);

        public List<FindingThreadDto> OpenFindings => Threads(Open_Findings_Json);

        public TeamRunState TeamState => TeamRunState.Parse(Team_State_Json);
    }

    internal const string StepColumns =
        "id, ticket_id, step, attempt, revision, ticket_version, plan_version, status, session_id, fingerprint_start, open_findings_json, started_at, " +
        "phase, snapshot_commit, team_state_json, agent_json";

    private async Task RunEffectsAsync(string ticketId, int revision, IReadOnlyList<WorkflowEffect> effects)
    {
        foreach (var effect in effects)
        {
            try
            {
                switch (effect)
                {
                    case StopStepEffect:
                        await EndStepSessionsAsync(ticketId).ConfigureAwait(false);
                        await TeamStoppedAsync(ticketId).ConfigureAwait(false);
                        break;
                    case StartStepEffect start:
                        await StartStepAsync(ticketId, revision, start.Step, start.Note).ConfigureAwait(false);
                        break;
                    default:
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Workflow effect {Effect} failed for ticket {Ticket}.", effect.GetType().Name, ticketId);
            }
        }
    }

    /// <summary>
    /// Cancels the sessions of step runs that were just stopped (their rows are already closed by the command).
    /// When <paramref name="endNonStepSessions"/> is true, also ends any active non-step chat session on the ticket
    /// so the new workflow step can acquire the single-session-per-ticket slot (D17).
    /// </summary>
    private async Task EndStepSessionsAsync(string ticketId, bool endNonStepSessions = false)
    {
        CancelVerification(ticketId);
        List<string> ids;
        HashSet<string> runningStepIds;
        ILookup<bool, string> teamSessions;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            // D38: a team run has one session per agent, and all of them end with the run.
            teamSessions = (await c.QueryAsync<(string SessionId, bool Running)>(new CommandDefinition(
                """
                SELECT a.session_id, r.status = 'running' FROM step_agents a JOIN step_runs r ON r.id = a.step_run_id
                WHERE a.ticket_id = @ticketId AND a.session_id IS NOT NULL
                """, new
                {
                    ticketId,
                })).ConfigureAwait(false)).ToLookup(a => a.Running, a => a.SessionId);
            ids = [.. await c.QueryAsync<string>(new CommandDefinition(
                "SELECT session_id FROM step_runs WHERE ticket_id = @ticketId AND session_id IS NOT NULL AND status IN ('cancelled', 'superseded', 'interrupted') ORDER BY started_at DESC, rowid DESC LIMIT 3",
                new
                {
                    ticketId,
                })).ConfigureAwait(false)];
            runningStepIds = endNonStepSessions
                ? [.. await c.QueryAsync<string>(new CommandDefinition(
                    "SELECT session_id FROM step_runs WHERE ticket_id = @ticketId AND session_id IS NOT NULL AND status = 'running'",
                    new
                    {
                        ticketId,
                    })).ConfigureAwait(false)]
                : [];
        }

        var handled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            handled.Add(id);
            await EndSessionQuietlyAsync(id, SessionStatus.Cancelled, "workflow_stopped").ConfigureAwait(false);
        }

        if (!endNonStepSessions && !teamSessions[false].Any())
        {
            return;
        }

        var ticketSessions = await sessions.ListForTicketAsync(ticketId).ConfigureAwait(false);
        runningStepIds.UnionWith(teamSessions[true]);
        var stopped = ticketSessions.Where(s => !handled.Contains(s.Id)
            && s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval or SessionStatus.Idle)
            .Select(s => s.Id).Intersect(teamSessions[false]).ToList();
        handled.UnionWith(stopped);
        // One CLI can take seconds to close, so the agents of a team end at the same time.
        await Task.WhenAll(stopped.Select(id => EndSessionQuietlyAsync(id, SessionStatus.Cancelled, "workflow_stopped"))).ConfigureAwait(false);
        if (!endNonStepSessions)
        {
            return;
        }

        foreach (var s in ticketSessions)
        {
            // D43: a reader does not write, so it goes on beside the step.
            if (handled.Contains(s.Id) || runningStepIds.Contains(s.Id) || (s.AgentRole == AgentRoles.Reader && s.WorkflowStep is null or LeadChat.StepName))
            {
                continue;
            }

            if (s.Status == SessionStatus.Idle)
            {
                await EndSessionQuietlyAsync(s.Id, SessionStatus.Completed, "workflow_started").ConfigureAwait(false);
            }
            else if (s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval)
            {
                await EndSessionQuietlyAsync(s.Id, SessionStatus.Cancelled, "workflow_stopped").ConfigureAwait(false);
            }
        }
    }

    internal async Task EndSessionQuietlyAsync(string sessionId, SessionStatus status, string code)
    {
        try
        {
            var s = await sessions.GetAsync(sessionId).ConfigureAwait(false);
            if (s is not null && s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval
                    or SessionStatus.Idle)
            {
                await sessions.EndAsync(sessionId, status, code).ConfigureAwait(false);
            }
        }
        catch (SessionException ex)
        {
            log.LogDebug("Ending step session {Session}: {Code}", sessionId, ex.Code);
        }
    }

    private async Task<bool> BeforeStepAsync(string ticketId, int revision, Row row, Column step, CancellationToken ct)
    {
        if (row.Workspace_Path is { } workspace)
        {
            var context = new AutomationContext(row.Project_Id, ticketId, workspace, row.Col);
            var events = new List<string>();
            if (step == Column.Explain && revision == 1)
            {
                events.Add("BeforeWorkflowStart");
            }

            events.Add("BeforeStepStart");
            events.Add(step == Column.Testing ? "BeforeTesting" : "BeforeAgentStart");
            foreach (var name in events)
            {
                if (await automation.FireAsync(name, context, ct).ConfigureAwait(false) is { } reason)
                {
                    await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, "hookFailed", reason)).ConfigureAwait(false);
                    return false;
                }
            }

            var current = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
            if (current?.Revision != revision || current.Col != row.Col || current.Substate != "running")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The ticket's coding agent, or the agent that reviews: the coding agent again when no other one was chosen. Null before setup.</summary>
    private static (ProviderKind Provider, string? Profile, string? Model, string? Effort)? AgentFor(Row row, bool review)
    {
        if (KindOf(row.Code_Provider) is not { } code)
        {
            return null;
        }

        if (!review)
        {
            return (code, row.Code_Profile_Id, row.Code_Model, row.Code_Effort);
        }

        var profile = row.Review_Provider is null ? row.Code_Profile_Id : row.Review_Profile_Id;
        return row.Review_Provider is not null || row.Review_Model is not null
            ? (KindOf(row.Review_Provider) ?? code, profile, row.Review_Model, row.Review_Effort)
            : (code, profile, row.Code_Model, row.Review_Effort ?? row.Code_Effort);
    }

    /// <summary>The agent of a step: the ticket's Lead (D39), or its reviewer for Code Review. Null before setup.</summary>
    internal static AgentChoiceDto? StepAgent(Row row, Column step) =>
        AgentFor(row, step == Column.CodeReview) is { } agent
            ? new AgentChoiceDto(agent.Provider, agent.Profile, agent.Model, agent.Effort)
            : null;

    /// <summary>How the usage of a step's own agent is counted.</summary>
    private static string RoleOf(Column step) => step == Column.CodeReview ? AgentRoles.Reviewer : AgentRoles.Lead;

    /// <summary>What the user asked for when this step started, while no run of it has succeeded: a retry must not lose it.</summary>
    private async Task<string?> UnfinishedRequestAsync(string ticketId, Column step, int revision)
    {
        await using var c = await db.OpenReadAsync(default).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            """
            SELECT note FROM step_runs WHERE ticket_id = @ticketId AND step = @step AND revision = @revision AND attempt = 1
                AND NOT EXISTS (SELECT 1 FROM step_runs d WHERE d.ticket_id = @ticketId AND d.step = @step AND d.revision = @revision
                    AND d.status = 'succeeded')
            """, new
            {
                ticketId,
                step = ColumnDb(step),
                revision,
            })).ConfigureAwait(false);
    }

    private async Task StartStepAsync(string ticketId, int revision, Column step, string? note)
    {
        var row = await ReadRowAsync(ticketId, default).ConfigureAwait(false);
        if (row is null || row.State.Revision != revision || row.State.Column != step || row.State.Substate != Contracts.Substate.Running)
        {
            return; // Superseded before it started.
        }

        if (!await WaitForChatAsync(ticketId, revision, step).ConfigureAwait(false))
        {
            return;
        }

        if (step == Column.Testing)
        {
            await RunVerificationAsync(ticketId, revision, row).ConfigureAwait(false);
            return;
        }

        if (await VerifyWorkspaceBranchAsync(row).ConfigureAwait(false) is { } preHookBranchProblem)
        {
            await CompleteAsync(ticketId, step, revision, null, preHookBranchProblem).ConfigureAwait(false);
            return;
        }

        if (!await BeforeStepAsync(ticketId, revision, row, step, default).ConfigureAwait(false))
        {
            return;
        }

        // A stopped step's session or an idle chat session may still hold the ticket slot (D17): end it first.
        await EndStepSessionsAsync(ticketId, endNonStepSessions: true).ConfigureAwait(false);
        var ticket = await tickets.GetAsync(ticketId).ConfigureAwait(false);
        if (ticket is null || row.Workspace_Path is null || KindOf(row.Code_Provider) is not { } codeProvider)
        {
            await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed,
                "The ticket or its workspace is missing.")).ConfigureAwait(false);
            return;
        }

        var spec = StepContracts.Spec(step);
        var skipped = row.State.Skipped;
        var allowZeroAc = AllowsZeroAc(ticket) || skipped.Has(SkippedSteps.Explain);
        var ac = await ReadAcAsync(ticketId, confirmedOnly: true, ticketVersion: ticket.Version).ConfigureAwait(false);
        var explainResult = await ReadExplainAsync(ticketId).ConfigureAwait(false);
        var plan = step switch
        {
            Column.Implement or Column.CodeReview => await ReadPlanAsync(ticketId, null).ConfigureAwait(false),
            _ => null,
        };
        if (step is Column.Plan or Column.Implement or Column.CodeReview)
        {
            if (!allowZeroAc && (ac is null || ac.Items.Count == 0 || ac.TicketVersion != ticket.Version))
            {
                await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed,
                    "Confirmed acceptance criteria for the current ticket version are required.")).ConfigureAwait(false);
                return;
            }
        }

        if (step is Column.Implement or Column.CodeReview && skipped.Has(SkippedSteps.Plan))
        {
            // A plan for an older ticket version would mislead the agent more than no plan.
            plan = plan?.TicketVersion == ticket.Version ? plan : null;
        }
        else if (step is Column.Implement or Column.CodeReview)
        {
            if (plan is not { Status: "approved" } || plan.TicketVersion != ticket.Version)
            {
                await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed,
                    "An approved plan for the current ticket version is required.")).ConfigureAwait(false);
                return;
            }
        }
        var agent = StepAgent(row, step) ?? new AgentChoiceDto(codeProvider, row.Code_Profile_Id, row.Code_Model, row.Code_Effort);
        note ??= await UnfinishedRequestAsync(ticketId, step, revision).ConfigureAwait(false);
        var (openFindings, decisions) = await ReadDialogueAsync(ticketId, step, revision).ConfigureAwait(false);
        var start = new StepStart
        {
            Row = row,
            Ticket = ticket,
            Revision = revision,
            Spec = spec,
            Agent = agent,
            Team = row.Team,
            Plan = plan,
            Note = note,
            OpenFindings = openFindings,
            Input = new BriefInput(ticket.IssueKey, ticket.Title, ticket.Description, ticket.Version, revision, ac?.Items ?? [], ac?.Source == "jira", plan, note)
            {
                OpenFindings = openFindings,
                Decisions = decisions,
                Memory = await memory.RecallAsync(row.Project_Id, ticket.Title + " " + ticket.Description, ticketId).ConfigureAwait(false),
                Skills = await automation.SkillCatalogAsync(row.Project_Id, row.Col, KindDb(agent.Provider)).ConfigureAwait(false),
                Links = ticket.Links,
                JiraUrl = ticket.JiraUrl,
                ExplainQuestions = explainResult is not null && explainResult.TicketVersion == ticket.Version ? explainResult.Questions : [],
                SharedContext = step == Column.CodeReview ? null : await SharedSectionAsync(ticketId, ticket.Version).ConfigureAwait(false),
            },
        };
        if (!await TryStartTeamAsync(start).ConfigureAwait(false))
        {
            await StartAgentAsync(start).ConfigureAwait(false);
        }
    }

    /// <summary>Starts the step's own agent: it continues its last session when nothing but the brief changed, else it gets a new one.</summary>
    private async Task StartAgentAsync(StepStart start)
    {
        var (ticketId, row, ticket, revision, step, spec) = (start.TicketId, start.Row, start.Ticket, start.Revision, start.Step, start.Spec);
        var (provider, profile, _, _) = start.Agent;
        var sections = StepContracts.BriefSections(spec, start.Input);
        if (await QuotaLimitAsync(provider, profile).ConfigureAwait(false) is { } limit)
        {
            await CompleteAsync(ticketId, step, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.RateLimited, limit)).ConfigureAwait(false);
            return;
        }

        // D15: write workflow steps use the level chosen for the ticket, else the project's default; read-only steps always stay ReadOnly.
        var approvalMode = spec.Mode == AgentMode.Write
            ? await approvalPreferences.GetForTicketAsync(ticketId, row.Project_Id, provider).ConfigureAwait(false)
            : ApprovalMode.ReadOnly;

        var resume = await ResumableAsync(start, sections).ConfigureAwait(false);

        if (await VerifyWorkspaceBranchAsync(row).ConfigureAwait(false) is { } branchProblem)
        {
            await CompleteAsync(ticketId, step, revision, null, branchProblem).ConfigureAwait(false);
            return;
        }

        string? fingerprint = null;
        if (step == Column.CodeReview)
        {
            fingerprint = await TryFingerprintAsync(start.Workspace).ConfigureAwait(false);
        }

        var runId = Ulid.NewUlid(time.GetUtcNow());
        if (!await InsertRunAsync(start, runId, sections, fingerprint, resume).ConfigureAwait(false))
        {
            return;
        }

        if (resume is not null && await ResumeAsync(runId, resume, spec.Mode == AgentMode.Write ? approvalMode : null).ConfigureAwait(false))
        {
            return;
        }

        await LaunchSessionAsync(start, runId, sections, approvalMode).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores a new run of the step together with what <paramref name="also"/> writes. False when the step was stopped or superseded, or when it
    /// already runs: then nothing was stored and nothing may be started.
    /// </summary>
    internal async Task<bool> InsertRunAsync(StepStart start, string runId, IReadOnlyList<BriefSection> sections, string? fingerprint = null,
        ResumePlan? resume = null, Func<SqliteConnection, SqliteTransaction, Task>? also = null)
    {
        var (ticketId, revision, step) = (start.TicketId, start.Revision, start.Step);
        try
        {
            return await db.WriteAsync(async (c, tx) =>
            {
                // Preparing a brief or waiting for a lease can outlive cancellation or recovery.
                // Check the workflow in the same writer transaction that records this attempt.
                if (!await c.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT EXISTS(SELECT 1 FROM ticket_workflow
                        WHERE ticket_id=@ticketId AND revision=@revision AND col=@step AND substate='running')
                    """, new { ticketId, revision, step = ColumnDb(step) }, tx)).ConfigureAwait(false))
                {
                    return false;
                }

                var attempt = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COUNT(*) FROM step_runs WHERE ticket_id = @ticketId AND step = @step AND revision = @revision", new
                    {
                        ticketId,
                        step = ColumnDb(step),
                        revision,
                    }, tx)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, plan_version, status, session_id, brief,
                        brief_sections_json, brief_delta, note, fingerprint_start, open_findings_json, started_at, phase, snapshot_commit, team_state_json, agent_json)
                    VALUES (@id, @ticketId, @step, @attempt, @revision, @ticketVersion, @planVersion, 'running', @session, @brief,
                        @sections, @delta, @note, @fingerprint, @open, @now, @phase, @snapshot, @teamState, @agent)
                    """, new
                    {
                        id = runId,
                        ticketId,
                        step = ColumnDb(step),
                        attempt = attempt + 1,
                        revision,
                        ticketVersion = start.Ticket.Version,
                        planVersion = start.Plan?.Version,
                        session = resume?.SessionId,
                        brief = StepContracts.Join(sections),
                        sections = StepContracts.Json(sections),
                        delta = resume?.Delta,
                        note = string.IsNullOrWhiteSpace(start.Note) ? null : start.Note,
                        fingerprint,
                        open = StepContracts.Json(start.OpenFindings),
                        now = Now(),
                        phase = start.Phase,
                        snapshot = start.SnapshotCommit,
                        teamState = start.State?.ToJson(),
                        agent = JsonSerializer.Serialize(start.Agent, EventEnvelope.Json),
                    }, tx)).ConfigureAwait(false);
                if (also is not null || start.MovedAgents.Count > 0)
                {
                    try
                    {
                        await StepAgents.MoveAsync(c, tx, start.MovedAgents, runId).ConfigureAwait(false);
                        await (also?.Invoke(c, tx) ?? Task.CompletedTask).ConfigureAwait(false);
                    }
                    catch (SqliteException ex)
                    {
                        // Not the unique index below: a mistake here must not look like a superseded start.
                        throw new InvalidOperationException("The agents of a step run could not be stored.", ex);
                    }
                }

                return true;
            }).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false; // Another run of this ticket is already running (unique index): this start was superseded.
        }
    }

    /// <summary>
    /// Starts the session that answers for a stored run, and ends the step when it cannot start. False when no session runs. The last turn of a
    /// team passes its <paramref name="phase"/>: the run then also gets the brief of that turn, because a later rework compares with it.
    /// </summary>
    /// <param name="beforeStart">Runs when the run knows the id of its session, but before the session can write.</param>
    internal async Task<bool> LaunchSessionAsync(StepStart start, string runId, IReadOnlyList<BriefSection> sections, ApprovalMode approvalMode,
        string? phase = null, Func<string, Task>? beforeStart = null)
    {
        var (ticketId, row, revision, step, spec) = (start.TicketId, start.Row, start.Revision, start.Step, start.Spec);
        var (provider, profile, model, effort) = start.Agent;
        var brief = StepContracts.Join(sections);

        // Everything slow comes first: from here on the ticket shows the id of a session that must exist soon.
        var isLead = step != Column.CodeReview;
        var current = isLead && await IsLeadConversationCurrentAsync(start, runId).ConfigureAwait(false);

        // F-15: pre-allocate and persist session_id BEFORE StartAsync pumps the queue so immediate launch failures are never dropped.
        var sessionId = Ulid.NewUlid(time.GetUtcNow());
        var linked = await db.WriteAsync(async (c, tx) =>
        {
            if (phase is null)
            {
                return await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE step_runs SET session_id = @session WHERE id = @id AND status = 'running'", new
                    {
                        id = runId,
                        session = sessionId,
                    }, tx)).ConfigureAwait(false);
            }

            var updated = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE step_runs SET session_id = @session, phase = @phase, brief = @brief, brief_sections_json = @sections
                WHERE id = @id AND status = 'running'
                """, new
                {
                    id = runId,
                    session = sessionId,
                    phase,
                    brief,
                    sections = StepContracts.Json(sections),
                }, tx)).ConfigureAwait(false);
            if (updated == 1)
            {
                await StepAgents.AnnounceAsync(c, tx, ticketId, runId, time.GetUtcNow()).ConfigureAwait(false);
            }

            return updated;
        }).ConfigureAwait(false);
        if (linked == 0)
        {
            return false;
        }

        try
        {
            if (beforeStart is not null)
            {
                await beforeStart(sessionId).ConfigureAwait(false);
            }

            await sessions.StartAsync(new StartSessionRequest(ticketId, provider, spec.Mode, StepContracts.Opening(step, start.Ticket.IssueKey), profile, model)
            {
                ContinueConversation = current,
                IncludeSummary = isLead,
                Effort = effort,
                SessionId = sessionId,
                WorkspacePath = row.Workspace_Path,
                ExpectedBranch = spec.Mode == AgentMode.Write ? row.Branch : null,
                WorkflowStep = row.Col,
                SystemPrompt = brief,
                OutputJsonSchema = spec.Schema,
                ApprovalMode = approvalMode,
                AgentRole = RoleOf(step),
            }).ConfigureAwait(false);
            if (!await WasStoppedAsync(runId).ConfigureAwait(false))
            {
                return true;
            }

            // The step was stopped, or the ticket removed, just before its session existed. Nobody else would stop it.
            await sessions.EndAsync(sessionId, SessionStatus.Cancelled, "workflow_stopped").ConfigureAwait(false);
            return false;
        }
        catch (SessionException ex)
        {
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("UPDATE step_runs SET session_id = NULL WHERE id = @id", new
            {
                id = runId,
            }, tx))).ConfigureAwait(false);
            var busy = ex.Code == "ticket_busy";
            var undone = busy || step == Column.CodeReview ? null : await UndoSwitchAsync(ticketId, start.Agent, ex.Message).ConfigureAwait(false);
            await CompleteAsync(ticketId, step, revision, runId, new StepOutcome(OutcomeKind.Blocked,
                busy ? WorkflowReasons.TicketBusy : WorkflowReasons.ProviderUnavailable, undone ?? ex.Message)).ConfigureAwait(false);
            return false;
        }
    }

    private async Task<bool> WasStoppedAsync(string runId)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        return await c.ExecuteScalarAsync<bool>("SELECT NOT EXISTS(SELECT 1 FROM step_runs WHERE id = @runId AND status NOT IN ('cancelled', 'superseded', 'interrupted'))", new
        {
            runId,
        }).ConfigureAwait(false);
    }

    /// <summary>Verifies the workspace belongs to the project's Git repository and still has the ticket's branch checked out.</summary>
    internal async Task<StepOutcome?> VerifyWorkspaceBranchAsync(Row row, CancellationToken ct = default)
    {
        if (row.Workspace_Path is not { } path || string.IsNullOrEmpty(row.Branch))
        {
            return null;
        }

        var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false);
        if (project is not null)
        {
            var expectedGit = ManualChangeWatcher.GitCommonDir(project.RepoPath);
            var actualGit = ManualChangeWatcher.GitCommonDir(path);
            if (expectedGit is not null && !string.Equals(expectedGit, actualGit, StringComparison.OrdinalIgnoreCase))
            {
                return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.BranchChanged,
                    "The workspace no longer belongs to this project's Git repository.");
            }
        }

        try
        {
            var tree = await workspaces.StatusAsync(path, ct).ConfigureAwait(false);
            if (tree.Detached || !string.Equals(tree.Branch, row.Branch, StringComparison.Ordinal))
            {
                var actual = tree.Branch ?? "a detached HEAD";
                return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.BranchChanged,
                    $"Workspace is on {actual} instead of the ticket branch {row.Branch}. Check out {row.Branch} and retry.");
            }

            return null;
        }
        catch (WorkspaceException ex)
        {
            return new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.BranchChanged, ex.Message);
        }
    }

    /// <summary>
    /// D5: a subscription profile whose last reported quota is used up until a known reset time does not start another step.
    /// The CLI is not spawned; the user retries after the reset. API key profiles and unknown reset times are not held back.
    /// </summary>
    internal async Task<string?> QuotaLimitAsync(ProviderKind provider, string? profileId)
    {
        IReadOnlyList<ProviderStatusDto> all;
        try
        {
            all = await providerRegistry.ListAsync().ConfigureAwait(false);
        }
        catch (ProviderException)
        {
            return null;
        }

        var status = all.FirstOrDefault(p => p.Kind == provider);
        if (status?.Quota is not { Limited: true, ResetsAt: { } resetsAt } || resetsAt <= time.GetUtcNow().ToUnixTimeMilliseconds())
        {
            return null;
        }

        var profile = profileId is null ? status.Profiles.FirstOrDefault(p => p.IsDefault) : status.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is null || profile.AuthMode != ProfileAuthMode.Subscription)
        {
            return null;
        }

        var at = DateTimeOffset.FromUnixTimeMilliseconds(resetsAt).ToLocalTime();
        return $"The {status.DisplayName} usage limit is reached until {at:yyyy-MM-dd HH:mm}. The step did not start; retry it after the limit resets "
               + "(it is not retried automatically).";
    }

    /// <summary>
    /// D17: records why the running step of <paramref name="revision"/> waits (null: it runs now) and tells the board.
    /// A state change clears it, so a stale reason never outlives its step.
    /// </summary>
    internal async Task SetWaitingAsync(string ticketId, int revision, string? waiting, string? detail)
    {
        try
        {
            var changed = await db.WriteAsync(async (c, tx) =>
            {
                var projectId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    """
                    UPDATE ticket_workflow SET waiting = @waiting, waiting_detail = @detail
                    WHERE ticket_id = @ticketId AND revision = @revision AND substate = 'running'
                        AND (waiting IS NOT @waiting OR waiting_detail IS NOT @detail)
                    RETURNING project_id
                    """, new
                    {
                        ticketId,
                        revision,
                        waiting,
                        detail,
                    }, tx)).ConfigureAwait(false);
                if (projectId is null)
                {
                    return false;
                }

                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(WorkflowEvents.WaitingChanged, new
                {
                    ticketId,
                    waiting,
                    waitingDetail = detail,
                }, projectId, ticketId, at: time.GetUtcNow())).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            if (changed)
            {
                outbox.Notify();
            }
        }
        catch (ObjectDisposedException)
        {
            // Shutting down: the restart marks the step interrupted, which clears the reason.
        }
    }

    /// <summary>D17: the Sessions queue says why a step's agent session has not launched yet (its status code while queued).</summary>
    internal static (string Waiting, string Detail)? SessionWaiting(string? code, string? detail = null) => code switch
    {
        SessionQueueCodes.SubscriptionLimit => (WorkflowWaiting.SubscriptionLimit,
            detail ?? "Waiting for the provider's subscription: another session of this provider is running (one at a time)."),
        SessionQueueCodes.WorkspaceBusy => (WorkflowWaiting.WorkspaceBusy,
            detail ?? "Waiting for the workspace: another run is writing in it."),
        SessionQueueCodes.ConcurrencyLimit => (WorkflowWaiting.AgentSlot,
            detail ?? "Waiting for a free agent slot: the maximum number of sessions is running."),
        _ => null,
    };

    internal sealed record ResumePlan(string SessionId, string Delta);

    private sealed record PreviousRun(string Status, string? Session_Id, string? Brief_Sections_Json, long Started_At);

    /// <summary>
    /// D24/B08: a rerun of the same step in the same revision continues the previous run's session when:
    /// (1) that session ended cleanly (<see cref="SessionStatus.Completed"/>) with the same provider, profile, mode and compatible model/effort
    ///     (sending only changed brief sections), OR
    /// (2) that session failed with <c>auth_expired</c> and its CLI transcript still exists on disk (B08), re-sending
    ///     the step's opening prompt to preserve prior context.
    /// A step of the Lead with another model or effort gets a new session that continues the same conversation (D39).
    /// </summary>
    private async Task<ResumePlan?> ResumableAsync(StepStart start, IReadOnlyList<BriefSection> sections)
    {
        var (ticketId, issueKey, workspacePath, step, revision, spec) =
            (start.TicketId, start.Ticket.IssueKey, start.Workspace, start.Step, start.Revision, start.Spec);
        var row = start.Row;
        var (provider, profile, model, effort) = start.Agent;
        PreviousRun? previous;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            previous = await c.QueryFirstOrDefaultAsync<PreviousRun>(new CommandDefinition("""
                SELECT status, session_id, brief_sections_json, started_at FROM step_runs
                WHERE ticket_id = @ticketId AND step = @step AND revision = @revision
                ORDER BY started_at DESC, rowid DESC LIMIT 1
                """, new
            {
                ticketId,
                step = ColumnDb(step),
                revision,
            })).ConfigureAwait(false);
            if (previous is not null && (step == Column.CodeReview
                ? row.Reviewer_Changed_At >= previous.Started_At
                : await LeadChangedSinceAsync(c, ticketId, previous.Started_At).ConfigureAwait(false)))
            {
                return null;
            }
        }

        if (previous is not { Status: "succeeded" or "rejected" or "failed", Session_Id: { } sessionId })
        {
            return null;
        }

        var session = await sessions.GetAsync(sessionId).ConfigureAwait(false);
        if (session is null || session.Provider != provider || session.ProfileId != profile || session.Mode != spec.Mode || session.Effort != effort)
        {
            return null;
        }

        // The user may have talked with the Lead since then, with this provider or another one.
        if (step != Column.CodeReview && session.CliSessionId is { } conversation
            && (await sessions.FindLeadConversationAsync(ticketId, provider, profile, model, workspacePath).ConfigureAwait(false))?.CliSessionId is { } latest
            && latest != conversation)
        {
            return null;
        }

        if (spec.Mode != AgentMode.Write && session.ApprovalMode != ApprovalMode.ReadOnly)
        {
            return null;
        }

        if (session.Status == SessionStatus.Failed && string.Equals(session.StatusCode, "auth_expired", StringComparison.Ordinal))
        {
            if (!await HasResumableTranscriptAsync(provider, profile, workspacePath, session.CliSessionId).ConfigureAwait(false))
            {
                return null;
            }

            return new ResumePlan(sessionId, StepContracts.Opening(step, issueKey));
        }

        if (session.Status != SessionStatus.Completed || previous.Brief_Sections_Json is not { } json)
        {
            return null;
        }

        List<BriefSection>? before;
        try
        {
            before = JsonSerializer.Deserialize<List<BriefSection>>(json, EventEnvelope.Json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (before is null || StepContracts.Delta(spec, before, sections) is not { } delta)
        {
            return null;
        }

        return new ResumePlan(sessionId, delta);
    }

    private async Task<bool> HasResumableTranscriptAsync(ProviderKind provider, string? profileId, string workspacePath, string? cliSessionId)
    {
        if (string.IsNullOrWhiteSpace(cliSessionId))
        {
            return false;
        }

        if (provider == ProviderKind.ClaudeCode)
        {
            return SessionLogLocator.FindClaudeSessionLog(workspacePath, cliSessionId, options.ClaudeProjectsRoot) is not null;
        }

        if (provider == ProviderKind.Codex)
        {
            try
            {
                var resolved = await providerRegistry.ResolveAsync(provider, profileId).ConfigureAwait(false);
                return SessionLogLocator.FindCodexRolloutLog(resolved.CodexHome, cliSessionId: cliSessionId) is not null;
            }
            catch (ProviderException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Queues the delta on the resumed session. If the session cannot take it, the run falls back to a new session.</summary>
    private async Task<bool> ResumeAsync(string runId, ResumePlan resume, ApprovalMode? writeApprovalMode)
    {
        try
        {
            if (writeApprovalMode is { } mode)
            {
                await sessions.SetApprovalModeAsync(resume.SessionId, mode).ConfigureAwait(false);
            }

            await sessions.SendAsync(resume.SessionId, resume.Delta, MessageDelivery.Queue).ConfigureAwait(false);
            return true;
        }
        catch (SessionException ex)
        {
            log.LogInformation("Step run {Run} could not resume session {Session} ({Code}); starting a new session", runId, resume.SessionId, ex.Code);
            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                "UPDATE step_runs SET session_id = NULL, brief_delta = NULL WHERE id = @id", new
                {
                    id = runId,
                }, tx))).ConfigureAwait(false);
            return false;
        }
    }
}
