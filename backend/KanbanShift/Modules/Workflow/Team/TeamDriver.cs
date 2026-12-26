using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>What the drivers of both steps need.</summary>
internal sealed record TeamServices(WorkflowEngine Engine, StepAgents Agents, TeamSessions Sessions, AgentChoices Choices, OutboxSignal Outbox, TimeProvider Time,
    IHostApplicationLifetime Lifetime, ILogger<TeamServices> Logger);

/// <summary>One running team. Its driver is a single task, so nothing here needs a lock.</summary>
internal class TeamRun(StepStart start, string id, StepTeamDto team, CancellationToken stopping) : IDisposable
{
    public string Id { get; } = id;

    public StepStart Start { get; } = start;

    public StepTeamDto Team { get; } = team;

    public CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(stopping);

    public TeamRunState State { get; set; } = new();

    public required TeamWaits Waits { get; init; }

    public void Dispose() => Stop.Dispose();
}

/// <summary>
/// D38: a team run is driven by one background task from the first agent to the start of the Lead's last turn. A failure only ever ends its own run,
/// never the one that runs now.
/// </summary>
internal abstract partial class TeamDriver<TRun>(TeamServices services)
    where TRun : TeamRun
{
    private readonly ConcurrentDictionary<string, TRun> _runs = new(StringComparer.Ordinal);

    protected TeamServices Services { get; } = services;

    protected WorkflowEngine Engine => Services.Engine;

    protected TeamWaits WaitsOf(StepStart start) => new((waiting, detail) => Engine.SetWaitingAsync(start.TicketId, start.Revision, waiting, detail));

    protected static AgentRunSpec SplitSpec(StepStart start, bool review) => new(
        new StepSpec(start.Step, review ? AgentMode.Review : AgentMode.Ask, TeamContracts.SplitSchema,
            review ? "Divide the code review of this ticket between several reviewers." : "Divide the plan of this ticket between several workers.")
        {
            Role = "split",
        }, review ? $"Divide the review of {start.Ticket.IssueKey}." : $"Divide the plan for {start.Ticket.IssueKey}.");

    /// <summary>What an agent is asked, and the first line of its conversation.</summary>
    protected sealed record AgentRunSpec(StepSpec Spec, string Opening);

    /// <summary>Why the step cannot start now, for the agent that leads it.</summary>
    protected async Task<StepOutcome?> StartProblemAsync(StepStart start) =>
        await Engine.QuotaLimitAsync(start.Agent.Provider, start.Agent.ProfileId).ConfigureAwait(false) is { } limit
            ? new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.RateLimited, limit)
            : await Engine.VerifyWorkspaceBranchAsync(start.Row).ConfigureAwait(false);

    protected Task CompleteAsync(TRun run, StepOutcome outcome) => Engine.CompleteAsync(run.Start.TicketId, run.Start.Step, run.Start.Revision, run.Id, outcome);

    /// <summary>Runs the driver in the background. It ends every failure in the outcome of its own run.</summary>
    protected void Launch(TRun run, Func<TRun, CancellationToken, Task> drive, Func<TRun, Task>? after = null)
    {
        _runs[run.Id] = run;
        Engine.Track(Task.Run(async () =>
        {
            try
            {
                await drive(run, run.Stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TeamRunClosedException || (ex is OperationCanceledException && run.Stop.IsCancellationRequested))
            {
                // The user stopped the run, or the app closes. Both already say so.
            }
            catch (WorkspaceException ex)
            {
                await FailAsync(run, ex.Message + (string.IsNullOrWhiteSpace(ex.Detail) ? "" : " " + ex.Detail)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogFailed(Services.Logger, ex, run.Id);
                await FailAsync(run, "The agent team stopped because of an error. The log has the details.").ConfigureAwait(false);
            }
            finally
            {
                _runs.TryRemove(run.Id, out _);
                try
                {
                    await (after?.Invoke(run) ?? Task.CompletedTask).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // The app is closing. The next start cleans up.
                }

                run.Dispose();
            }
        }));
    }

    private async Task FailAsync(TRun run, string message)
    {
        try
        {
            await CompleteAsync(run, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.StepFailed, message)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFailed(Services.Logger, ex, run.Id);
        }
    }

    /// <summary>Stops the driver of a run that was closed. Its sessions are ended by the engine.</summary>
    protected void Cancel(string runId)
    {
        if (_runs.TryGetValue(runId, out var run))
        {
            try
            {
                run.Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It ended just now.
            }
        }
    }

    /// <summary>Stores a new agent and moves the run on. Throws when the run was closed meanwhile.</summary>
    protected async Task AdvanceAsync(TRun run, string? phase = null, string? snapshot = null, params IReadOnlyList<StepAgentRow> agents)
    {
        if (!await Services.Agents.AdvanceAsync(run.Id, phase, snapshot, run.State, agents).ConfigureAwait(false))
        {
            throw new TeamRunClosedException();
        }
    }

    /// <summary>
    /// The Lead divides the work, with a second try when its answer breaks a rule. An empty list means that it works alone; <see cref="TeamRunState.Note"/>
    /// then says why. Null when the step has ended.
    /// </summary>
    protected async Task<IReadOnlyList<TeamContracts.SplitTask>?> SplitAsync(TRun run, StepAgentRow first, CancellationToken ct)
    {
        var start = run.Start;
        var review = start.Step == Column.CodeReview;
        var ask = SplitSpec(start, review);
        var offers = run.Team.Selection == WorkerSelections.Auto ? await Services.Choices.OffersAsync(write: !review, ct).ConfigureAwait(false) : null;
        var team = TeamBriefs.Split(run.Team, offers ?? [], review);
        var row = first;
        for (var attempt = 1; ; attempt++)
        {
            var brief = StepContracts.Brief(ask.Spec, start.Input with { Team = team });
            var answer = await Services.Sessions.AskAsync(row, Request(run, ask, start.Agent, brief) with
            {
                AgentRole = review ? AgentRoles.Reviewer : AgentRoles.Lead,
                // Not in the group of the workers: the Lead goes on in this conversation when they are done.
                StepGroup = review ? run.Id : null,
                ContinueConversation = !review && await Engine.IsLeadConversationCurrentAsync(start, run.Id).ConfigureAwait(false),
                IncludeSummary = !review,
            }, run.Waits, ct).ConfigureAwait(false);

            string problem;
            if (answer.Output is null)
            {
                problem = TeamSessions.Why(answer);
                await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Failed, problem).ConfigureAwait(false);
                if (!await Services.Sessions.MayRetryAsync(answer, start.Agent, ct).ConfigureAwait(false))
                {
                    var undone = review ? null : await Engine.UndoSwitchAsync(start.TicketId, start.Agent, problem).ConfigureAwait(false);
                    var outcome = answer.Stopped
                        ? new StepOutcome(OutcomeKind.Interrupted, WorkflowReasons.Cancelled, "The step was interrupted.")
                        : WorkflowEngine.AgentFailure(answer.Code, problem);
                    await CompleteAsync(run, undone is null ? outcome : outcome with { Detail = undone }).ConfigureAwait(false);
                    return null;
                }
            }
            else
            {
                if (!review)
                {
                    await Engine.ConfirmSwitchAsync(start.TicketId, row.Session_Id!, start.Agent).ConfigureAwait(false);
                }

                var split = TeamContracts.ParseSplit(answer.Output);
                var problems = split is null ? ["It did not match the schema."] : TeamContracts.Problems(split, run.Team, start.Input.AcceptanceCriteria, offers, review);
                if (problems.Count == 0)
                {
                    await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Succeeded, null, answer.Output).ConfigureAwait(false);
                    if (split!.Tasks.Count == 0)
                    {
                        run.State = run.State with { Note = "The Lead works alone. " + Short(split.Summary) };
                    }

                    return split.Tasks;
                }

                problem = string.Join(" ", problems);
                await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Failed, "The division was not accepted: " + problem, answer.Output).ConfigureAwait(false);
                team = TeamBriefs.Split(run.Team, offers ?? [], review) + "Your previous division was not accepted. Fix this: " + problem;
            }

            if (attempt == 2)
            {
                run.State = run.State with { Note = "The Lead works alone, because it could not divide the work: " + Short(problem) };
                return [];
            }

            row = NewAgent(run, StepAgentRoles.Split, 0, attempt + 1, "Lead", start.Agent);
            await AdvanceAsync(run, agents: row).ConfigureAwait(false);
        }
    }

    protected StepAgentRow NewAgent(TRun run, string role, int position, int attempt, string label, AgentChoiceDto agent, JsonNode? task = null, string? folder = null) =>
        Services.Agents.New(run.Id, run.Start.TicketId, role, position, attempt, label, agent, task?.ToJsonString(), folder);

    protected static StartSessionRequest Request(TRun run, AgentRunSpec ask, AgentChoiceDto agent, string brief) =>
        new(run.Start.TicketId, agent.Provider, ask.Spec.Mode, ask.Opening, agent.ProfileId, agent.Model)
        {
            Effort = agent.Effort,
            WorkspacePath = run.Start.Workspace,
            WorkflowStep = run.Start.Row.Col,
            SystemPrompt = brief,
            OutputJsonSchema = ask.Spec.Schema,
            ApprovalMode = ApprovalMode.ReadOnly,
            StepGroup = run.Id,
        };

    protected string NewId() => Ulid.NewUlid(Services.Time.GetUtcNow());

    /// <summary>Stores a new run with its first agents. False when the step was stopped or already runs.</summary>
    protected async Task<bool> InsertAsync(TRun run, IReadOnlyList<BriefSection> sections, string? fingerprint, params IReadOnlyList<StepAgentRow> agents)
    {
        var start = run.Start;
        start.State = run.State;
        var stored = await Engine.InsertRunAsync(start, run.Id, sections, fingerprint, also: async (c, tx) =>
        {
            await StepAgents.InsertAsync(c, tx, agents).ConfigureAwait(false);
            await StepAgents.AnnounceAsync(c, tx, start.TicketId, run.Id, Services.Time.GetUtcNow()).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (stored)
        {
            Services.Outbox.Notify();
        }

        return stored;
    }

    /// <summary>The task of an agent as it is stored: its title is shown to the user.</summary>
    protected static JsonNode TaskJson(TeamContracts.SplitTask task) => new JsonObject
    {
        ["id"] = task.Id,
        ["title"] = task.Title,
        ["paths"] = new JsonArray([.. task.Paths.Select(p => JsonValue.Create(p))]),
        ["dependsOn"] = new JsonArray([.. task.DependsOn.Select(p => JsonValue.Create(p))]),
    };

    protected static string Short(string text) => text.Length <= 300 ? text : text[..300].TrimEnd() + " […]";

    [LoggerMessage(Level = LogLevel.Error, Message = "The agent team of step run {Run} failed")]
    private static partial void LogFailed(ILogger logger, Exception ex, string run);
}
