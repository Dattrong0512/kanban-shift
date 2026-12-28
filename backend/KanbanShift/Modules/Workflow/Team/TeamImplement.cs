using KanbanShift.Modules.Automation.Contracts;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Context;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>
/// D38: Implement with a team of agents. The Lead divides the plan, workers do the parts in their own worktrees, the host merges the results into the
/// ticket's workspace, and the Lead completes the work.
/// </summary>
internal sealed partial class TeamImplement(IAutomation automation, TeamServices services, SqliteDatabase db, ITeamWorkspaces git, IWorkspaceLeases leases, SharedContext context,
    IApprovalPreferences approvals, IProjectsFacade projects, WorkflowOptions options, ILogger<TeamImplement> logger) : TeamDriver<TeamImplement.Run>(services)
{
    private const int MaxQuestions = 2;

    /// <summary>A Retry right after the start of the app must not lose the refs it takes over to the clean-up.</summary>
    private volatile Task _recovery = Task.CompletedTask;

    internal sealed class Run(StepStart start, string id, string gitRunId, CancellationToken stopping) : TeamRun(start, id, start.Team.Implementation, stopping)
    {
        public string GitRunId { get; } = gitRunId;

        public string Phase { get; set; } = TeamPhases.Split;

        public string? Snapshot { get; set; }

        public StepAgentRow? Split { get; set; }

        /// <summary>In an order that respects their dependencies.</summary>
        public IReadOnlyList<Part> Parts { get; set; } = [];

        /// <summary>The Lead answers one question at a time, so its second answer knows the first one.</summary>
        public SemaphoreSlim Questions { get; } = new(1, 1);
    }

    /// <summary>A task with what became of it. Only the task's own loop writes it, before <see cref="Ended"/>.</summary>
    internal sealed class Part(TeamContracts.SplitTask task, int position, AgentChoiceDto agent)
    {
        public TeamContracts.SplitTask Task { get; } = task;

        public int Position { get; } = position;

        public AgentChoiceDto Agent { get; } = agent;

        public string? HookFailure { get; set; }

        public string Label => "Worker " + Position;

        public string? Commit { get; set; }

        public IReadOnlyList<string> Files { get; set; } = [];

        public TeamContracts.WorkerOutput? Output { get; set; }

        /// <summary>Why the Lead has to do this task.</summary>
        public string? Open { get; set; }

        public List<(string Question, string Answer)> Answers { get; } = [];

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // ================================================================ start

    /// <summary>
    /// Called for every start of Implement, also for a retry. True when the team took the start over or ended the step itself; false when the Lead
    /// works alone, with what this method changed in <paramref name="start"/>.
    /// </summary>
    public async Task<bool> TryStartAsync(StepStart start, CancellationToken ct = default)
    {
        var (succeeded, last) = await LastRunAsync(start, ct).ConfigureAwait(false);
        if (succeeded)
        {
            // Rework: the Lead knows the work, and nobody divides it again.
            return false;
        }

        if (last is { Phase: TeamPhases.Finish })
        {
            await ContinueAloneAsync(start, last, ct).ConfigureAwait(false);
            return false;
        }

        var interrupted = last is { Phase: TeamPhases.Integrate, Snapshot_Commit: not null };
        if (!interrupted && start.Team.Implementation.Mode != TeamModes.MultiAgent)
        {
            return false;
        }

        if (await StartProblemAsync(start).ConfigureAwait(false) is { } problem)
        {
            await Engine.CompleteAsync(start.TicketId, start.Step, start.Revision, null, problem).ConfigureAwait(false);
            return true;
        }

        await _recovery.WaitAsync(ct).ConfigureAwait(false);
        var id = NewId();
        var reused = last is not null && (interrupted || await IsReusableAsync(start, last, ct).ConfigureAwait(false))
            ? await RestoreAsync(start, id, last, ct).ConfigureAwait(false)
            : null;
        var run = reused ?? new Run(start, id, id, Services.Lifetime.ApplicationStopping)
        {
            Waits = WaitsOf(start),
            State = new TeamRunState { GitRunId = id, Team = start.Team },
        };
        IReadOnlyList<StepAgentRow> agents = [];
        if (reused is null)
        {
            run.Split = NewAgent(run, StepAgentRoles.Split, 0, 1, "Lead", start.Agent);
            agents = [run.Split];
        }
        else if (interrupted)
        {
            run.Phase = TeamPhases.Integrate;
        }

        start.Phase = run.Phase;
        start.SnapshotCommit = run.Snapshot;
        if (await InsertAsync(run, StepContracts.BriefSections(SplitSpec(start, review: false).Spec, start.Input), null, agents).ConfigureAwait(false))
        {
            Launch(run, DriveAsync, r => leases.ReleaseAsync(WorkspaceLeaseHolders.ForTeam(r.Id)));
        }

        return true;
    }

    /// <summary>The newest run for this plan, and whether one already succeeded.</summary>
    private async Task<(bool Succeeded, WorkflowEngine.StepRow? Last)> LastRunAsync(StepStart start, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = (await c.QueryAsync<WorkflowEngine.StepRow>(new CommandDefinition(
            $"""
            SELECT {WorkflowEngine.StepColumns} FROM step_runs
            WHERE ticket_id = @TicketId AND step = 'implement' AND ticket_version = @version AND plan_version IS @plan
            ORDER BY started_at DESC, rowid DESC
            """, new
            {
                start.TicketId,
                version = start.Ticket.Version,
                plan = start.Plan?.Version,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        return (rows.Exists(r => r.Status == "succeeded"), rows.FirstOrDefault());
    }

    /// <summary>Finished parts only fit while the same agents work on the same files. A cancelled run gave its results up.</summary>
    private async Task<bool> IsReusableAsync(StepStart start, WorkflowEngine.StepRow last, CancellationToken ct) =>
        last is { Phase: TeamPhases.Workers, Status: "interrupted" or "failed" or "blocked", Snapshot_Commit: not null }
        && last.TeamState is { Team: { } team, SnapshotTree: { } tree }
        && JsonSerializer.Serialize(team.Implementation, EventEnvelope.Json) == JsonSerializer.Serialize(start.Team.Implementation, EventEnvelope.Json)
        && tree == await Engine.TryFingerprintAsync(start.Workspace, ct).ConfigureAwait(false);

    /// <summary>A run that goes on with the finished parts of an earlier one, or null when its division cannot be read.</summary>
    private async Task<Run?> RestoreAsync(StepStart start, string id, WorkflowEngine.StepRow last, CancellationToken ct)
    {
        var agents = await Services.Agents.ListAsync(last.Id, ct).ConfigureAwait(false);
        var state = last.TeamState;
        if (Read(agents, state, start.Agent) is not { } read || state.GitRunId is null)
        {
            return null;
        }

        start.MovedAgents = [read.Split.Id, .. read.Parts.Where(p => p.Commit is not null).Select(p => Finished(agents, p.Position)!.Id)];
        return new Run(start, id, state.GitRunId, Services.Lifetime.ApplicationStopping)
        {
            Waits = WaitsOf(start),
            State = state,
            Phase = TeamPhases.Workers,
            Snapshot = last.Snapshot_Commit,
            Split = read.Split,
            Parts = read.Parts,
        };
    }

    /// <summary>The results are merged already. The Lead gets the same report again and nothing is merged twice.</summary>
    private async Task ContinueAloneAsync(StepStart start, WorkflowEngine.StepRow last, CancellationToken ct)
    {
        start.Phase = TeamPhases.Finish;
        start.SnapshotCommit = last.Snapshot_Commit;
        start.State = last.TeamState;
        var agents = await Services.Agents.ListAsync(last.Id, ct).ConfigureAwait(false);
        start.MovedAgents = [.. agents.Select(a => a.Id)];
        if (Read(agents, last.TeamState, start.Agent) is { Parts.Count: > 0 } read)
        {
            start.Input = start.Input with { Team = TeamBriefs.Finish(Reports(read.Parts), last.TeamState) };
        }
    }

    private static (StepAgentRow Split, IReadOnlyList<Part> Parts)? Read(IReadOnlyList<StepAgentRow> agents, TeamRunState state, AgentChoiceDto lead)
    {
        if (agents.LastOrDefault(a => a is { Role: StepAgentRoles.Split, Status: StepAgentStatus.Succeeded }) is not { } split
            || TeamContracts.ParseSplit(split.Output) is not { } output || state.Team is not { } team
            || TeamContracts.Ordered(output.Tasks) is not { } ordered)
        {
            return null;
        }

        var parts = Parts(ordered, output.Tasks, team.Implementation, lead);
        foreach (var part in parts)
        {
            if (Finished(agents, part.Position) is { } done)
            {
                part.Commit = done.Result_Commit;
                part.Output = TeamContracts.ParseWorker(done.Output);
            }
            else
            {
                part.Open = state.Open.GetValueOrDefault(part.Position) ?? "It was not finished.";
            }
        }

        return (split, parts);
    }

    private static StepAgentRow? Finished(IReadOnlyList<StepAgentRow> agents, int position) =>
        agents.LastOrDefault(a => a is { Role: StepAgentRoles.Worker, Result_Commit: not null } && a.Position == position);

    private static List<Part> Parts(IReadOnlyList<TeamContracts.SplitTask> ordered, IReadOnlyList<TeamContracts.SplitTask> given, StepTeamDto team, AgentChoiceDto lead) =>
        [.. ordered.Select(t => new Part(t, t.Worker ?? given.ToList().IndexOf(t) + 1, TeamContracts.AgentOf(t, team, lead)))];

    // ================================================================ the run

    private async Task DriveAsync(Run run, CancellationToken ct)
    {
        await TakeWorkspaceAsync(run, ct).ConfigureAwait(false);
        if (run.Phase == TeamPhases.Split)
        {
            if (await SplitAsync(run, run.Split!, ct).ConfigureAwait(false) is not { } tasks)
            {
                return;
            }

            run.Parts = Parts(TeamContracts.Ordered(tasks)!, tasks, run.Team, run.Start.Agent);
        }

        if (run.Phase != TeamPhases.Integrate && run.Parts.Count > 0)
        {
            await WorkAsync(run, ct).ConfigureAwait(false);
            if (run.Parts.FirstOrDefault(p => p.HookFailure is not null) is { } blocked)
            {
                await CompleteAsync(run, new StepOutcome(OutcomeKind.Blocked, "hookFailed", blocked.HookFailure)).ConfigureAwait(false);
                return;
            }
        }

        if (run.Parts.Any(p => p.Commit is not null) && !await IntegrateAsync(run, ct).ConfigureAwait(false))
        {
            return;
        }

        await FinishAsync(run).ConfigureAwait(false);
    }

    /// <summary>The ticket's folder belongs to the run from the division to the Lead's last turn, so nobody writes there between two stages.</summary>
    private async Task TakeWorkspaceAsync(Run run, CancellationToken ct)
    {
        var start = run.Start;
        while (await leases.TryAcquireAsync(start.Workspace, "session", WorkspaceLeaseHolders.ForTeam(run.Id), start.TicketId, ct).ConfigureAwait(false) is { } holder)
        {
            await Engine.SetWaitingAsync(start.TicketId, start.Revision, WorkflowWaiting.WorkspaceBusy, WorkspaceLeaseHolders.IsTerminal(holder)
                ? "Terminal open · workflow paused"
                : "Waiting for the workspace: another run is using it.").ConfigureAwait(false);
            await Task.Delay(options.LeasePollInterval, ct).ConfigureAwait(false);
        }

        await Engine.SetWaitingAsync(start.TicketId, start.Revision, null, null).ConfigureAwait(false);
    }

    private async Task WorkAsync(Run run, CancellationToken ct)
    {
        if (run.Snapshot is null)
        {
            var snapshot = await git.SnapshotAsync(run.Start.Workspace, run.GitRunId, ct).ConfigureAwait(false);
            run.Snapshot = snapshot.Commit;
            run.State = run.State with { SnapshotTree = snapshot.Tree };
        }

        await AdvanceAsync(run, TeamPhases.Workers, run.Snapshot).ConfigureAwait(false);
        var work = run.Parts.Select(p => WorkAsync(run, p, ct)).ToList();
        await Task.WhenAll(work).ConfigureAwait(false);
    }

    /// <summary>One task from its worktree to its stored result. A failure leaves the task to the Lead and never stops the other workers.</summary>
    private async Task WorkAsync(Run run, Part part, CancellationToken ct)
    {
        try
        {
            if (part.Commit is null)
            {
                part.Open = null;
                part.Open = await DoAsync(run, part, ct).ConfigureAwait(false);
            }
        }
        catch (WorkspaceException ex)
        {
            part.Open = ex.Message;
        }
        finally
        {
            part.Ended.TrySetResult();
        }
    }

    /// <summary>Why the task is not done, or null when it is.</summary>
    private async Task<string?> DoAsync(Run run, Part part, CancellationToken ct)
    {
        var needs = TeamContracts.Needs(part.Task, [.. run.Parts.Select(p => p.Task)]);
        var before = run.Parts.Where(p => needs.Contains(p.Task.Id)).ToList();
        foreach (var other in before)
        {
            await other.Ended.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        if (before.Find(p => p.Commit is null) is { } missing)
        {
            return $"It needs \"{missing.Task.Title}\", which is not done.";
        }

        var from = run.Snapshot!;
        if (before.Count > 0)
        {
            var combined = await git.CombineAsync(run.Start.Workspace, run.GitRunId, part.Position, from, [.. before.Select(p => p.Commit!)], ct).ConfigureAwait(false);
            if (combined.Conflicts.Count > 0)
            {
                return $"The tasks before it conflict in {string.Join(", ", combined.Conflicts)}.";
            }

            from = combined.Commit;
        }

        if (await Services.Choices.ProblemAsync(part.Agent, write: true, ct: ct).ConfigureAwait(false) is { } unavailable)
        {
            return unavailable;
        }

        var approval = await approvals.GetForTicketAsync(run.Start.TicketId, run.Start.Row.Project_Id, part.Agent.Provider, ct).ConfigureAwait(false);
        var spec = new StepSpec(Column.Implement, AgentMode.Write, TeamContracts.WorkerSchema,
            "Do one task of the approved plan in this workspace. Do not commit, push, switch branches or edit files outside the workspace. "
            + "Add tests for your part, but do not weaken, skip or delete existing ones.")
        {
            Role = "worker " + part.Position,
        };
        string? folder = null;
        string? conversation = null;
        var failures = 0;
        for (var attempt = 1; ; attempt++)
        {
            var fresh = folder is null;
            try
            {
                folder ??= await git.CreateWorkerAsync(run.Start.Workspace, run.GitRunId, part.Position, from, ct).ConfigureAwait(false);
            }
            catch (WorkspaceException ex)
            {
                // Git can fail for a moment, for example while a virus scanner holds a new file. It is a failed try like any other: stored for the user, and tried once more.
                var refused = NewAgent(run, StepAgentRoles.Worker, part.Position, attempt, part.Label, part.Agent, TaskJson(part.Task));
                await AdvanceAsync(run, agents: refused).ConfigureAwait(false);
                await Services.Agents.FinishAsync(refused.Id, StepAgentStatus.Failed, ex.Message).ConfigureAwait(false);
                if (++failures > 1)
                {
                    return ex.Message;
                }

                continue;
            }

            var hookContext = new AutomationContext(run.Start.Row.Project_Id, run.Start.TicketId, folder, run.Start.Row.Col);
            var failure = fresh ? await automation.FireAsync("BeforeWorkerWorktree", hookContext, ct).ConfigureAwait(false) : null;
            failure ??= await automation.FireAsync("BeforeWorkerSession", hookContext, ct).ConfigureAwait(false);
            if (failure is not null)
            {
                part.HookFailure = $"{part.Label}: {failure}";
                return part.HookFailure;
            }

            var row = NewAgent(run, StepAgentRoles.Worker, part.Position, attempt, part.Label, part.Agent, TaskJson(part.Task), folder);
            await AdvanceAsync(run, agents: row).ConfigureAwait(false);
            var facts = await context.ReadAsync(run.Start.TicketId, run.Start.Ticket.Version, ct).ConfigureAwait(false);
            var brief = StepContracts.Brief(spec, run.Start.Input with
            {
                Note = null,
                OpenFindings = [],
                SharedContext = SharedContext.Section(facts, rulesOnly: true),
                Team = TeamBriefs.Worker(part.Task, [.. run.Parts.Select(p => p.Task)], part.Answers),
            });
            var answer = await Services.Sessions.AskAsync(row,
                Request(run, new AgentRunSpec(spec, attempt == 1 ? $"Do your task: {part.Task.Title}" : "Continue with your task."), part.Agent, brief) with
                {
                    WorkspacePath = folder,
                    ApprovalMode = approval,
                    AgentRole = AgentRoles.Worker,
                    ResumeCliSessionId = conversation,
                }, run.Waits, ct).ConfigureAwait(false);

            var output = TeamContracts.ParseWorker(answer.Output);
            string problem;
            if (output is { Status: TeamContracts.Done })
            {
                try
                {
                    var result = await git.CaptureAsync(folder, run.GitRunId, part.Position, from, ct).ConfigureAwait(false);
                    part.Files = result.Files;
                    part.Output = output;
                    await SaveFactsAsync(run, part.Label, output.Handoff).ConfigureAwait(false);
                    if (!await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Succeeded, null, answer.Output, result.Commit).ConfigureAwait(false))
                    {
                        throw new TeamRunClosedException();
                    }

                    part.Commit = result.Commit;
                    return null;
                }
                catch (WorkspaceException ex)
                {
                    problem = ex.Message;
                }
            }
            else if (output is { Status: TeamContracts.NeedsClarification, Question: { } question } && part.Answers.Count < MaxQuestions)
            {
                await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Succeeded, "Asked the Lead: " + question, answer.Output).ConfigureAwait(false);
                if (await AskLeadAsync(run, part, question, ct).ConfigureAwait(false) is not { } decision)
                {
                    return "It needs a decision that the Lead could not make: " + question;
                }

                part.Answers.Add((question, decision));
                conversation = await Services.Sessions.ConversationAsync(row.Session_Id!, ct).ConfigureAwait(false);
                continue;
            }
            else
            {
                problem = output switch
                {
                    { Question: { } open } => "It needs a decision: " + open,
                    not null => output.Summary,
                    null when answer.Output is not null => "It did not answer in the required form.",
                    _ => TeamSessions.Why(answer),
                };
            }

            await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Failed, problem, answer.Output).ConfigureAwait(false);
            if (output is not null || ++failures > 1 || !await Services.Sessions.MayRetryAsync(answer, part.Agent, ct).ConfigureAwait(false))
            {
                return problem;
            }

            // Start clean: nobody knows what the failed try left behind.
            folder = null;
            conversation = null;
        }
    }

    /// <summary>The Lead decides what a worker must not guess. The answer becomes a shared decision, so the other workers get it too.</summary>
    private async Task<string?> AskLeadAsync(Run run, Part part, string question, CancellationToken ct)
    {
        await run.Questions.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var start = run.Start;
            var row = NewAgent(run, StepAgentRoles.Clarify, part.Position, part.Answers.Count + 1, "Lead", start.Agent);
            await AdvanceAsync(run, agents: row).ConfigureAwait(false);
            var facts = await context.ReadAsync(start.TicketId, start.Ticket.Version, ct).ConfigureAwait(false);
            var spec = new StepSpec(Column.Implement, AgentMode.Ask, TeamContracts.ClarifySchema, "Answer a question of a worker. Do not change any file.")
            {
                Role = "clarify",
            };
            var brief = StepContracts.Brief(spec, start.Input with
            {
                Note = null,
                OpenFindings = [],
                SharedContext = SharedContext.Section(facts, rulesOnly: true),
                Team = TeamBriefs.Clarify(part.Task, part.Label, question),
            });
            var answer = await Services.Sessions.AskAsync(row, Request(run, new AgentRunSpec(spec, $"{part.Label} asks a question."), start.Agent, brief) with
            {
                AgentRole = AgentRoles.Lead,
            }, run.Waits, ct).ConfigureAwait(false);
            if (TeamContracts.ParseClarification(answer.Output) is not { } decision)
            {
                await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Failed, answer.Output is null ? TeamSessions.Why(answer) : "It did not answer in the required form.",
                    answer.Output).ConfigureAwait(false);
                return null;
            }

            var reason = decision.Assumption ? $"an assumption, asked by {part.Label}: the ticket does not say it" : "asked by " + part.Label;
            await SaveFactsAsync(run, "Lead", AgentHandoff.Empty with { Decisions = [new AgentHandoff.Decision(decision.Topic, decision.Answer, reason)] }).ConfigureAwait(false);
            await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Succeeded, null, answer.Output).ConfigureAwait(false);
            return decision.Answer;
        }
        finally
        {
            run.Questions.Release();
        }
    }

    private Task SaveFactsAsync(Run run, string author, AgentHandoff handoff) =>
        context.SaveAsync(new SharedContext.Source(run.Start.TicketId, run.Id, run.Start.Revision, run.Start.Ticket.Version, author), handoff, replaceState: false);

    /// <summary>False when the step has ended. The results stay stored, so a retry only merges again.</summary>
    private async Task<bool> IntegrateAsync(Run run, CancellationToken ct)
    {
        if (await Engine.VerifyWorkspaceBranchAsync(run.Start.Row, ct).ConfigureAwait(false) is { } problem)
        {
            await CompleteAsync(run, problem).ConfigureAwait(false);
            return false;
        }

        if (run.Phase != TeamPhases.Integrate)
        {
            run.State = run.State with
            {
                Outside = [.. run.Parts.SelectMany(p => p.Files.Where(f => !TeamContracts.Covers(p.Task.Paths, f))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                Open = run.Parts.Where(p => p.Open is not null).ToDictionary(p => p.Position, p => p.Open!),
            };
        }

        await AdvanceAsync(run, TeamPhases.Integrate).ConfigureAwait(false);
        var merged = await git.IntegrateAsync(run.Start.Workspace, run.GitRunId, run.Snapshot!, [.. run.Parts.Where(p => p.Commit is not null).Select(p => p.Commit!)], ct)
            .ConfigureAwait(false);
        run.State = run.State with { Conflicts = merged.Conflicts };
        // The files are merged from here on: a later start must not merge again, also when the user stops the run now.
        await AdvanceAsync(run, TeamPhases.Finish).ConfigureAwait(false);
        Remove(run.Start.Row.Project_Id, run.Start.Workspace, run.GitRunId, keepResults: true);
        return true;
    }

    /// <summary>The Lead's last turn is the normal session of the step, so a later rework goes on with it.</summary>
    private async Task FinishAsync(Run run)
    {
        var start = run.Start;
        if (run.Parts.Count > 0 && run.State.Open.Count == 0)
        {
            run.State = run.State with { Open = run.Parts.Where(p => p.Open is not null).ToDictionary(p => p.Position, p => p.Open!) };
        }

        if (run.Parts.Count > 0 && run.Parts.All(p => p.Commit is null))
        {
            run.State = run.State with { Note = "The Lead works alone, because no worker finished its task." };
        }

        await AdvanceAsync(run).ConfigureAwait(false);
        start.State = run.State;
        start.Input = start.Input with
        {
            SharedContext = await Engine.SharedSectionAsync(start.TicketId, start.Ticket.Version).ConfigureAwait(false),
            Team = run.Parts.Count == 0 ? null : TeamBriefs.Finish(Reports(run.Parts), run.State),
        };
        var approval = await approvals.GetForTicketAsync(start.TicketId, start.Row.Project_Id, start.Agent.Provider).ConfigureAwait(false);
        string? session = null;
        var started = await Engine.LaunchSessionAsync(start, run.Id, StepContracts.BriefSections(start.Spec, start.Input), approval, TeamPhases.Finish, async id =>
        {
            session = id;
            await leases.TransferAsync(start.Workspace, WorkspaceLeaseHolders.ForTeam(run.Id), id, start.TicketId).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (!started && session is not null)
        {
            await leases.ReleaseAsync(session).ConfigureAwait(false);
        }
    }

    private static List<TeamBriefs.TaskReport> Reports(IReadOnlyList<Part> parts) =>
        [.. parts.OrderBy(p => p.Position).Select(p => new TeamBriefs.TaskReport(p.Label, p.Task.Title, p.Commit is null ? p.Open ?? "It was not finished." : null,
            p.Output?.Summary ?? "", p.Output?.Notes ?? "", p.Files))];

    // ================================================================ end of a run

    /// <summary>What the Lead still has to do before a team run can succeed, in words for the Lead; null when nothing is left.</summary>
    public async Task<string?> FinishProblemAsync(string workspace, TeamRunState state, CancellationToken ct = default)
    {
        if (state.Conflicts.Count == 0)
        {
            return null;
        }

        try
        {
            return await git.UnresolvedAsync(workspace, state.Conflicts, ct).ConfigureAwait(false) is { Count: > 0 } files
                ? $"These files still have conflict markers: {string.Join(", ", files)}. Resolve them first."
                : null;
        }
        catch (WorkspaceException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>A team run succeeded. Called in the background after the step moved on; it must not throw.</summary>
    public Task SucceededAsync(string ticketId, string runId) => CleanUpTicketAsync(ticketId);

    /// <summary>The ticket's run was stopped and its sessions have ended. Called for every stopped run, also without a team; it must not throw.</summary>
    public async Task StoppedAsync(string ticketId)
    {
        foreach (var run in await ClosedRunsAsync(ticketId).ConfigureAwait(false))
        {
            Cancel(run.Id);
        }

        Engine.Track(Task.Run(() => CleanUpTicketAsync(ticketId), CancellationToken.None));
    }

    /// <summary>The app started again and team runs exist. Called in the background; it must not throw.</summary>
    public Task RecoverAsync(CancellationToken ct = default)
    {
        return _recovery = RecoverCoreAsync();

        async Task RecoverCoreAsync()
        {
            try
            {
                var runs = await ClosedRunsAsync(null).ConfigureAwait(false);
                foreach (var run in runs)
                {
                    await leases.ReleaseAsync(WorkspaceLeaseHolders.ForTeam(run.Id), ct).ConfigureAwait(false);
                }

                var keep = runs.Where(r => r.Keep).Select(r => r.GitRunId).ToHashSet(StringComparer.Ordinal);
                foreach (var repository in (await projects.ListAsync(ct).ConfigureAwait(false)).Select(p => p.RepoPath).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        await git.CleanUpAsync(repository, keep, ct).ConfigureAwait(false);
                    }
                    catch (WorkspaceException ex)
                    {
                        LogNotRemoved(logger, repository, ex.Message);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRecoveryFailed(logger, ex);
            }
        }
    }

    public async Task ProjectRemovedAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        foreach (var ticketId in await c.QueryAsync<string>(new CommandDefinition(
            "SELECT DISTINCT a.ticket_id FROM step_agents a JOIN ticket_workflow w ON w.ticket_id = a.ticket_id WHERE w.project_id = @projectId", new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false))
        {
            await StoppedAsync(ticketId).ConfigureAwait(false);
        }
    }

    private sealed record ClosedRun(string Id, string TicketId, string ProjectId, string? Workspace, string GitRunId, bool Keep);

    /// <summary>The newest Implement run of each ticket, when it had a team and does not run any more.</summary>
    private async Task<List<ClosedRun>> ClosedRunsAsync(string? ticketId)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        var rows = await c.QueryAsync<(string Id, string TicketId, string ProjectId, string? Workspace, string Status, string Phase, string? State)>(new CommandDefinition(
            """
            SELECT r.id, r.ticket_id, w.project_id, w.workspace_path, r.status, r.phase, r.team_state_json
            FROM step_runs r JOIN ticket_workflow w ON w.ticket_id = r.ticket_id
            WHERE r.step = 'implement' AND r.phase IS NOT NULL AND r.status <> 'running' AND (@ticketId IS NULL OR r.ticket_id = @ticketId)
                AND r.rowid = (SELECT MAX(n.rowid) FROM step_runs n WHERE n.ticket_id = r.ticket_id AND n.step = 'implement' AND n.status <> 'running')
            """, new
            {
                ticketId,
            })).ConfigureAwait(false);
        return [.. rows.Select(r => new ClosedRun(r.Id, r.TicketId, r.ProjectId, r.Workspace, TeamRunState.Parse(r.State).GitRunId ?? r.Id,
            // A retry can go on from here: with finished parts, with a merge that was stopped, or with the Lead who compares with the merge.
            r.Status is not ("succeeded" or "superseded") && (r.Status != "cancelled" || r.Phase is TeamPhases.Integrate or TeamPhases.Finish)))];
    }

    private async Task CleanUpTicketAsync(string ticketId)
    {
        try
        {
            foreach (var run in await ClosedRunsAsync(ticketId).ConfigureAwait(false))
            {
                await leases.ReleaseAsync(WorkspaceLeaseHolders.ForTeam(run.Id)).ConfigureAwait(false);
                await RemoveAsync(run.ProjectId, run.Workspace, run.GitRunId, run.Keep).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRecoveryFailed(logger, ex);
        }
    }

    private void Remove(string projectId, string? workspace, string gitRunId, bool keepResults) =>
        Engine.Track(Task.Run(() => RemoveAsync(projectId, workspace, gitRunId, keepResults), CancellationToken.None));

    private async Task RemoveAsync(string projectId, string? workspace, string gitRunId, bool keepResults)
    {
        // A removed project is not listed any more, but the ticket's folder is in the same repository.
        var folder = (await projects.GetAsync(projectId).ConfigureAwait(false))?.RepoPath ?? workspace;
        if (folder is null)
        {
            return;
        }

        try
        {
            await git.RemoveAsync(folder, gitRunId, keepResults).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            LogNotRemoved(logger, folder, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The worktrees of a team in {Repository} stay until the next start: {Reason}")]
    private static partial void LogNotRemoved(ILogger logger, string repository, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cleaning up after agent teams failed")]
    private static partial void LogRecoveryFailed(ILogger logger, Exception ex);
}

/// <summary>Projects call their hooks, and the workflow needs the projects, so the team is looked up only when a project goes.</summary>
internal sealed class TeamRemoval(IServiceProvider services) : IProjectRemovalHook
{
    public Task OnProjectRemovedAsync(string projectId, CancellationToken ct = default) =>
        services.GetRequiredService<TeamImplement>().ProjectRemovedAsync(projectId, ct);
}
