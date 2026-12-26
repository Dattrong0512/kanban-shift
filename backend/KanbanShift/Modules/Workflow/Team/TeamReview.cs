using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.Team;

/// <summary>
/// D38: Code Review with several reviewers. The Lead reviewer divides the scope, the reviewers read the same workspace at the same time without seeing
/// each other's answers, and the Lead reviewer checks across files and writes the final review.
/// </summary>
internal sealed class TeamReview(TeamServices services, SqliteDatabase db) : TeamDriver<TeamReview.Run>(services)
{
    private const string Lead = "Lead reviewer";

    internal sealed class Run(StepStart start, string id, CancellationToken stopping) : TeamRun(start, id, start.Team.CodeReview, stopping)
    {
        public StepAgentRow? Split { get; set; }

        /// <summary>Null until the scope is divided.</summary>
        public IReadOnlyList<Part>? Parts { get; set; }
    }

    internal sealed record Part(TeamContracts.SplitTask Task, int Position, AgentChoiceDto Agent)
    {
        public string Label => "Reviewer " + Position;

        public StepContracts.ReviewOutput? Review { get; set; }

        public string? Problem { get; set; }
    }

    /// <summary>
    /// Called when a Code Review starts on a ticket with several reviewers, also for a retry. True when the reviewers took the start over or the step
    /// ended.
    /// </summary>
    public async Task<bool> TryStartAsync(StepStart start, CancellationToken ct = default)
    {
        if (await StartProblemAsync(start).ConfigureAwait(false) is { } problem)
        {
            await Engine.CompleteAsync(start.TicketId, start.Step, start.Revision, null, problem).ConfigureAwait(false);
            return true;
        }

        var fingerprint = await Engine.TryFingerprintAsync(start.Workspace, ct).ConfigureAwait(false);
        var run = new Run(start, NewId(), Services.Lifetime.ApplicationStopping)
        {
            Waits = WaitsOf(start),
            State = new TeamRunState { Team = start.Team },
        };
        await ReuseAsync(run, fingerprint, ct).ConfigureAwait(false);
        IReadOnlyList<StepAgentRow> agents = [];
        if (run.Split is null)
        {
            run.Split = NewAgent(run, StepAgentRoles.Split, 0, 1, Lead, start.Agent);
            agents = [run.Split];
        }

        start.Phase = run.Parts is null ? TeamPhases.Split : TeamPhases.Review;
        if (await InsertAsync(run, StepContracts.BriefSections(SplitSpec(start, review: true).Spec, start.Input), fingerprint, agents).ConfigureAwait(false))
        {
            Launch(run, DriveAsync);
        }

        return true;
    }

    /// <summary>Takes the finished reviews of a run that did not come to a result, while code, scope and reviewers are the same.</summary>
    private async Task ReuseAsync(Run run, string? fingerprint, CancellationToken ct)
    {
        var start = run.Start;
        WorkflowEngine.StepRow? last;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            last = await c.QueryFirstOrDefaultAsync<WorkflowEngine.StepRow>(new CommandDefinition(
                $"""
                SELECT {WorkflowEngine.StepColumns} FROM step_runs
                WHERE ticket_id = @TicketId AND step = 'codeReview' AND revision = @Revision ORDER BY started_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    start.TicketId,
                    start.Revision,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (last is not { Phase: TeamPhases.Review or TeamPhases.Combine, Status: "failed" or "blocked" or "interrupted" or "cancelled" }
            || fingerprint is null || last.Fingerprint_Start != fingerprint || last.Ticket_Version != start.Ticket.Version || last.Plan_Version != start.Plan?.Version
            || last.TeamState.Team is not { } team || Json(team.CodeReview) != Json(start.Team.CodeReview)
            || StepContracts.Json(last.OpenFindings) != StepContracts.Json(start.OpenFindings))
        {
            return;
        }

        var agents = await Services.Agents.ListAsync(last.Id, ct).ConfigureAwait(false);
        if (agents.LastOrDefault(a => a is { Role: StepAgentRoles.Split, Status: StepAgentStatus.Succeeded }) is not { } split
            || TeamContracts.ParseSplit(split.Output) is not { } output)
        {
            return;
        }

        run.State = last.TeamState;
        run.Split = split;
        run.Parts = Parts(output.Tasks, run.Team, start.Agent);
        var moved = new List<string> { split.Id };
        foreach (var part in run.Parts)
        {
            if (Finished(agents, part.Position) is { } done)
            {
                part.Review = StepContracts.ParseReview(done.Output);
                moved.Add(done.Id);
            }
        }

        start.MovedAgents = moved;
    }

    private static string Json(StepTeamDto team) => JsonSerializer.Serialize(team, EventEnvelope.Json);

    private static StepAgentRow? Finished(IReadOnlyList<StepAgentRow> agents, int position) =>
        agents.LastOrDefault(a => a is { Role: StepAgentRoles.Reviewer, Status: StepAgentStatus.Succeeded } && a.Position == position);

    private static List<Part> Parts(IReadOnlyList<TeamContracts.SplitTask> tasks, StepTeamDto team, AgentChoiceDto lead) =>
        [.. tasks.Select((t, i) => new Part(t, t.Worker ?? i + 1, TeamContracts.AgentOf(t, team, lead)))];

    private async Task DriveAsync(Run run, CancellationToken ct)
    {
        if (run.Parts is null)
        {
            if (await SplitAsync(run, run.Split!, ct).ConfigureAwait(false) is not { } tasks)
            {
                return;
            }

            run.Parts = Parts(tasks, run.Team, run.Start.Agent);
        }

        await AdvanceAsync(run, TeamPhases.Review).ConfigureAwait(false);
        // Everybody finishes, also when one fails: a retry then only asks that one again.
        await Task.WhenAll(run.Parts.Where(p => p.Review is null).Select(p => ReviewAsync(run, p, ct)).ToList()).ConfigureAwait(false);
        var failed = run.Parts.Where(p => p.Review is null).ToList();
        if (failed.Count > 0)
        {
            await CompleteAsync(run, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.ReviewerFailed,
                string.Join(" ", failed.Select(p => $"{p.Label} ({WorkflowEngine.KindDb(p.Agent.Provider)}): {p.Problem}"))
                + " Retry asks only the reviewers that are missing.")).ConfigureAwait(false);
            return;
        }

        await CombineAsync(run).ConfigureAwait(false);
    }

    private async Task ReviewAsync(Run run, Part part, CancellationToken ct)
    {
        var start = run.Start;
        if (await Services.Choices.ProblemAsync(part.Agent, write: false, ct: ct).ConfigureAwait(false) is { } unavailable)
        {
            part.Problem = unavailable;
            return;
        }

        var spec = start.Spec with
        {
            Schema = StepContracts.ReviewSchema,
            Role = "reviewer " + part.Position,
        };
        var missing = "";
        for (var attempt = 1; ; attempt++)
        {
            var row = NewAgent(run, StepAgentRoles.Reviewer, part.Position, attempt, part.Label, part.Agent, TaskJson(part.Task));
            await AdvanceAsync(run, agents: row).ConfigureAwait(false);
            // The Lead reviewer checks the findings of the last review again. A reviewer looks at the code with fresh eyes.
            var brief = StepContracts.Brief(spec, start.Input with
            {
                Note = null,
                OpenFindings = [],
                Team = TeamBriefs.Reviewer(part.Task) + missing,
            });
            var answer = await Services.Sessions.AskAsync(row, Request(run, new AgentRunSpec(spec, $"Review your part of {start.Ticket.IssueKey}."), part.Agent, brief) with
            {
                AgentRole = AgentRoles.Reviewer,
            }, run.Waits, ct).ConfigureAwait(false);

            var review = StepContracts.ParseReview(answer.Output);
            var skipped = review is null ? [] : part.Task.CriterionIds.Where(c => !review.Ac.Any(a => a.CriterionId.Equals(c, StringComparison.OrdinalIgnoreCase))).ToList();
            if (review is not null && skipped.Count == 0)
            {
                if (!await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Succeeded, null, answer.Output).ConfigureAwait(false))
                {
                    throw new TeamRunClosedException();
                }

                part.Review = review;
                return;
            }

            part.Problem = answer.Output is null
                ? TeamSessions.Why(answer)
                : review is null ? "It did not answer in the required form." : $"It did not judge {string.Join(", ", skipped)}.";
            await Services.Agents.FinishAsync(row.Id, StepAgentStatus.Failed, part.Problem, answer.Output).ConfigureAwait(false);
            if (attempt == 2 || !await Services.Sessions.MayRetryAsync(answer, part.Agent, ct).ConfigureAwait(false))
            {
                return;
            }

            missing = answer.Output is null ? "" : "Your previous answer was not accepted. " + part.Problem;
        }
    }

    /// <summary>The Lead reviewer's last turn is the review of the step. A small change that nobody divided gets its only review here.</summary>
    private async Task CombineAsync(Run run)
    {
        var start = run.Start;
        var parts = run.Parts!;
        if (parts.Count > 0)
        {
            start.Spec = start.Spec with { Schema = TeamReviewMerge.Schema(start.Spec.Schema!) };
            start.Input = start.Input with
            {
                Team = TeamBriefs.Combine([.. parts.Select(p => (p.Label, p.Task.Title, p.Review!.Summary,
                    TeamReviewMerge.Number(p.Position, p.Label, p.Review.Findings), p.Review.Ac))]),
            };
        }

        await AdvanceAsync(run).ConfigureAwait(false);
        start.State = run.State;
        await Engine.LaunchSessionAsync(start, run.Id, StepContracts.BriefSections(start.Spec, start.Input), ApprovalMode.ReadOnly, TeamPhases.Combine).ConfigureAwait(false);
    }

    /// <summary>The Lead reviewer's answer together with what the other reviewers found, or what is wrong with it.</summary>
    public async Task<(StepContracts.ReviewOutput? Review, string? Problem)> MergeAsync(WorkflowEngine.StepRow run, StepContracts.ReviewOutput review, JsonNode? output)
    {
        var agents = await Services.Agents.ListAsync(run.Id).ConfigureAwait(false);
        var findings = agents.Where(a => a is { Role: StepAgentRoles.Reviewer, Status: StepAgentStatus.Succeeded })
            .SelectMany(a => TeamReviewMerge.Number((int)a.Position, a.Label, StepContracts.ParseReview(a.Output)?.Findings ?? [])).ToList();
        if (findings.Count == 0)
        {
            return (review, null);
        }

        if (TeamReviewMerge.ParseReplies(output) is not { } replies)
        {
            return (null, "reviewerFindings did not match the schema.");
        }

        var known = review.Findings.Select(f => f.Id).Concat(run.OpenFindings.Select(f => f.Finding.Id)).ToList();
        return TeamReviewMerge.Problems(findings, replies, known) is { Count: > 0 } problems
            ? (null, string.Join(" ", problems))
            : (TeamReviewMerge.Apply(review, findings, replies, Lead), null);
    }

    /// <summary>The ticket's review was stopped. Its sessions have ended.</summary>
    public async Task StoppedAsync(string ticketId)
    {
        await using var c = await db.OpenReadAsync().ConfigureAwait(false);
        foreach (var id in await c.QueryAsync<string>(new CommandDefinition(
            "SELECT id FROM step_runs WHERE ticket_id = @ticketId AND step = 'codeReview' AND phase IS NOT NULL AND status <> 'running' ORDER BY rowid DESC LIMIT 3", new
            {
                ticketId,
            })).ConfigureAwait(false))
        {
            Cancel(id);
        }
    }
}
