using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Usage.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// Read-side projection for <c>GET /api/tickets/{ticketId}/agents</c>.
/// Joins Workflow's <c>step_runs</c>, <c>step_agents</c> and <c>lead_switches</c> with Sessions and Usage
/// strictly through their public Contracts (D21), without N+1 queries.
/// </summary>
internal sealed class TicketAgentsQuery(
    SqliteDatabase db,
    ITickets tickets,
    ISessions sessions,
    IUsageService? usage = null)
{
    private static readonly TicketAgentsTotalsDto EmptyTotals = new(0, 0, 0, 0, 0, null);

    private sealed record WorkflowRow(
        string Ticket_Id,
        string Col,
        string Substate,
        string? Reason,
        long Revision,
        string? Code_Provider,
        string? Code_Model,
        string? Code_Effort,
        string? Review_Provider,
        string? Review_Model,
        string? Review_Effort,
        string? Team_Json);

    private sealed record StepRunRow(
        string Id,
        string Step,
        long Attempt,
        long Revision,
        string Status,
        string? Session_Id,
        string? Outcome_Code,
        string? Outcome_Detail,
        long Started_At,
        long? Ended_At,
        string? Phase,
        string? Team_State_Json,
        string? Agent_Json)
    {
        public AgentChoiceDto? Agent => Agent_Json is null
            ? null
            : JsonSerializer.Deserialize<AgentChoiceDto>(Agent_Json, EventEnvelope.Json);
    }

    private sealed record LeadSwitchRow(
        string Id,
        string From_Json,
        string To_Json,
        string Status,
        string? Detail,
        string? Busy_With,
        long Created_At,
        long? Settled_At)
    {
        public AgentChoiceDto From => JsonSerializer.Deserialize<AgentChoiceDto>(From_Json, EventEnvelope.Json)!;

        public AgentChoiceDto To => JsonSerializer.Deserialize<AgentChoiceDto>(To_Json, EventEnvelope.Json)!;
    }

    private sealed record RunSummaryRow(string Step_Run_Id, string? Summary);

    public async Task<TicketAgentsDto?> GetAsync(string ticketId, CancellationToken ct = default)
    {
        WorkflowRow? wf;
        List<StepRunRow> stepRuns;
        List<StepAgentRow> stepAgents;
        List<LeadSwitchRow> switchRows;
        HashSet<string> earlierSessionIds;
        Dictionary<string, string> summaryByRun;
        long? revisionBoundary;

        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            wf = await c.QueryFirstOrDefaultAsync<WorkflowRow>(new CommandDefinition(
                """
                SELECT ticket_id, col, substate, reason, revision, code_provider, code_model, code_effort,
                       review_provider, review_model, review_effort, team_json
                FROM ticket_workflow
                WHERE ticket_id = @ticketId
                """,
                new
                {
                    ticketId,
                },
                cancellationToken: ct)).ConfigureAwait(false);

            if (wf?.Reason == "ticketRemoved")
            {
                return null;
            }

            if (wf is null)
            {
                var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
                if (ticket is null)
                {
                    return null;
                }

                return new TicketAgentsDto(
                    ticketId,
                    1,
                    Column.Backlog,
                    null,
                    new TicketWorkersCountDto(0, 0),
                    [],
                    EmptyTotals,
                    []);
            }

            var revision = (int)wf.Revision;

            stepRuns =
            [
                .. await c.QueryAsync<StepRunRow>(new CommandDefinition(
                    """
                    SELECT id, step, attempt, revision, status, session_id, outcome_code, outcome_detail,
                           started_at, ended_at, phase, team_state_json, agent_json
                    FROM step_runs
                    WHERE ticket_id = @ticketId AND revision = @revision AND step <> 'planReview'
                    ORDER BY started_at DESC, rowid DESC
                    """,
                    new
                    {
                        ticketId,
                        revision,
                    },
                    cancellationToken: ct)).ConfigureAwait(false),
            ];

            var runIds = stepRuns.Select(r => r.Id).ToArray();
            if (runIds.Length > 0)
            {
                stepAgents =
                [
                    .. await c.QueryAsync<StepAgentRow>(new CommandDefinition(
                        """
                        SELECT id, step_run_id, ticket_id, role, position, attempt, label, agent_json, task_json, status,
                               session_id, worktree_path, result_commit, output_json, detail, started_at, ended_at
                        FROM step_agents
                        WHERE step_run_id IN @runIds
                        ORDER BY role = 'split' DESC, position, attempt, started_at, rowid
                        """,
                        new
                        {
                            runIds,
                        },
                        cancellationToken: ct)).ConfigureAwait(false),
                ];

                var summaries = await c.QueryAsync<RunSummaryRow>(new CommandDefinition(
                    """
                    SELECT step_run_id, summary FROM explain_results WHERE step_run_id IN @runIds AND summary IS NOT NULL
                    UNION ALL
                    SELECT step_run_id, summary FROM review_results WHERE step_run_id IN @runIds AND summary IS NOT NULL
                    """,
                    new
                    {
                        runIds,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);
                summaryByRun = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in summaries)
                {
                    if (!string.IsNullOrWhiteSpace(item.Summary))
                    {
                        summaryByRun[item.Step_Run_Id] = item.Summary;
                    }
                }
            }
            else
            {
                stepAgents = [];
                summaryByRun = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            if (revision > 1)
            {
                var earlier = await c.QueryAsync<string>(new CommandDefinition(
                    """
                    SELECT session_id FROM step_runs WHERE ticket_id = @ticketId AND revision < @revision AND session_id IS NOT NULL
                    UNION
                    SELECT a.session_id FROM step_agents a JOIN step_runs r ON r.id = a.step_run_id
                    WHERE a.ticket_id = @ticketId AND r.revision < @revision AND a.session_id IS NOT NULL
                    """,
                    new
                    {
                        ticketId,
                        revision,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);
                earlierSessionIds = new HashSet<string>(earlier, StringComparer.Ordinal);

                revisionBoundary = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT MIN(at) FROM workflow_transitions WHERE ticket_id = @ticketId AND revision = @revision",
                    new
                    {
                        ticketId,
                        revision,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);
            }
            else
            {
                earlierSessionIds = new HashSet<string>(StringComparer.Ordinal);
                revisionBoundary = 0L;
            }

            switchRows =
            [
                .. await c.QueryAsync<LeadSwitchRow>(new CommandDefinition(
                    """
                    SELECT id, from_json, to_json, status, detail, busy_with, created_at, settled_at
                    FROM lead_switches
                    WHERE ticket_id = @ticketId
                    ORDER BY created_at DESC, rowid DESC
                    LIMIT 20
                    """,
                    new
                    {
                        ticketId,
                    },
                    cancellationToken: ct)).ConfigureAwait(false),
            ];
        }

        var ticketSessions = await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false);
        var usageBySession = usage is null
            ? new Dictionary<string, SessionUsageSummaryDto>(StringComparer.Ordinal)
            : await usage.ListTicketSessionUsageAsync(ticketId, ct).ConfigureAwait(false);

        var sessionById = ticketSessions.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var agentsByRun = stepAgents.ToLookup(a => a.Step_Run_Id, StringComparer.Ordinal);
        var seenSessions = new HashSet<string>(StringComparer.Ordinal);

        var groups = new List<(long SortAt, List<TicketAgentRowDto> Rows)>();

        foreach (var run in stepRuns)
        {
            var runRows = new List<TicketAgentRowDto>();
            var runAgents = agentsByRun[run.Id].ToList();
            var step = ParseColumn(run.Step) ?? Column.Explain;
            var isTeamRun = runAgents.Count > 0;
            var teamSessionIds = new HashSet<string>(runAgents.Select(a => a.Session_Id).OfType<string>(), StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(run.Session_Id) && !teamSessionIds.Contains(run.Session_Id))
            {
                seenSessions.Add(run.Session_Id);
                sessionById.TryGetValue(run.Session_Id, out var session);
                usageBySession.TryGetValue(run.Session_Id, out var sessionUsage);

                var isReview = step == Column.CodeReview;
                var provider = session?.Provider
                    ?? run.Agent?.Provider
                    ?? ParseProvider(isReview ? wf.Review_Provider ?? wf.Code_Provider : wf.Code_Provider)
                    ?? ProviderKind.ClaudeCode;
                var model = sessionUsage?.ActualModel
                    ?? session?.Model
                    ?? run.Agent?.Model
                    ?? (isReview ? wf.Review_Model : wf.Code_Model);
                var effort = session?.Effort
                    ?? run.Agent?.Effort
                    ?? (isReview ? wf.Review_Effort : wf.Code_Effort);
                var status = NormalizeStatus(run.Status, session?.Status);
                var label = isReview ? (isTeamRun ? "Lead reviewer" : "Reviewer") : "Lead";
                var taskTitle = isTeamRun
                    ? (isReview ? "Combine reviews" : "Finish implementation")
                    : null;
                summaryByRun.TryGetValue(run.Id, out var summary);

                runRows.Add(new TicketAgentRowDto(
                    Id: run.Id,
                    StepRunId: run.Id,
                    Step: step,
                    Role: isReview ? AgentRoles.Reviewer : AgentRoles.Lead,
                    Position: 0,
                    Label: label,
                    TaskTitle: taskTitle,
                    TaskInstructions: null,
                    Paths: [],
                    Provider: provider,
                    Model: model,
                    Effort: effort,
                    Status: status,
                    Attempt: (int)run.Attempt,
                    StartedAt: session?.StartedAt ?? run.Started_At,
                    EndedAt: run.Ended_At ?? session?.EndedAt,
                    ContextTokens: sessionUsage?.ContextUsedTokens,
                    ContextWindow: sessionUsage?.ContextWindow,
                    ContextPercent: sessionUsage?.ContextPercent,
                    InputTokens: sessionUsage?.InputTokens ?? 0,
                    OutputTokens: sessionUsage?.OutputTokens ?? 0,
                    CachedTokens: sessionUsage?.CacheReadTokens ?? 0,
                    TotalTokens: sessionUsage?.TotalTokens ?? 0,
                    EstimatedCostUsd: sessionUsage?.EstimatedCostUsd,
                    SessionId: run.Session_Id,
                    Summary: summary,
                    ChangedFiles: [],
                    Detail: run.Outcome_Detail ?? session?.StatusDetail));
            }

            // Build lookup of worker questions by (position, questionIndex) so clarify rows carry the question text.
            var questionsByPosition = ExtractWorkerQuestions(runAgents);

            foreach (var agent in runAgents)
            {
                if (!string.IsNullOrWhiteSpace(agent.Session_Id))
                {
                    seenSessions.Add(agent.Session_Id);
                }

                SessionDto? session = null;
                SessionUsageSummaryDto? sessionUsage = null;
                if (!string.IsNullOrWhiteSpace(agent.Session_Id))
                {
                    sessionById.TryGetValue(agent.Session_Id, out session);
                    usageBySession.TryGetValue(agent.Session_Id, out sessionUsage);
                }

                var task = agent.Task;
                var output = agent.Output;
                var choice = agent.Agent;
                var position = (int)agent.Position;
                var attempt = (int)agent.Attempt;

                var taskTitle = ResolveAgentTaskTitle(agent.Role, step, position, attempt, task, output, questionsByPosition);
                var taskInstructions = StepContracts.Str(task?["instructions"]);
                var paths = StepContracts.Strings(task?["paths"]) ?? [];
                var summary = agent.Role == StepAgentRoles.Clarify
                    ? StepContracts.Str(output?["answer"])
                    : StepContracts.Str(output?["summary"]);
                var changedFiles = StepContracts.Strings(output?["filesChanged"]) ?? [];

                runRows.Add(new TicketAgentRowDto(
                    Id: agent.Id,
                    StepRunId: run.Id,
                    Step: step,
                    Role: agent.Role,
                    Position: position,
                    Label: agent.Label,
                    TaskTitle: taskTitle,
                    TaskInstructions: taskInstructions,
                    Paths: paths,
                    Provider: session?.Provider ?? choice.Provider,
                    Model: sessionUsage?.ActualModel ?? session?.Model ?? choice.Model,
                    Effort: session?.Effort ?? choice.Effort,
                    Status: NormalizeStatus(agent.Status, session?.Status),
                    Attempt: attempt,
                    StartedAt: agent.Started_At,
                    EndedAt: agent.Ended_At ?? session?.EndedAt,
                    ContextTokens: sessionUsage?.ContextUsedTokens,
                    ContextWindow: sessionUsage?.ContextWindow,
                    ContextPercent: sessionUsage?.ContextPercent,
                    InputTokens: sessionUsage?.InputTokens ?? 0,
                    OutputTokens: sessionUsage?.OutputTokens ?? 0,
                    CachedTokens: sessionUsage?.CacheReadTokens ?? 0,
                    TotalTokens: sessionUsage?.TotalTokens ?? 0,
                    EstimatedCostUsd: sessionUsage?.EstimatedCostUsd,
                    SessionId: agent.Session_Id,
                    Summary: summary,
                    ChangedFiles: changedFiles,
                    Detail: agent.Detail ?? session?.StatusDetail));
            }

            if (runRows.Count > 0)
            {
                groups.Add((run.Started_At, runRows));
            }
        }

        // Include standalone current-revision sessions (chat, formal, browserQa, etc.) not already listed above.
        var minCurrentStart = revisionBoundary ?? (stepRuns.Count > 0 ? stepRuns.Min(r => r.Started_At) : 0L);
        foreach (var session in ticketSessions)
        {
            if (seenSessions.Contains(session.Id) || earlierSessionIds.Contains(session.Id))
            {
                continue;
            }

            var sessionAt = session.StartedAt ?? session.CreatedAt;
            if (wf.Revision > 1 && sessionAt < minCurrentStart)
            {
                continue;
            }

            usageBySession.TryGetValue(session.Id, out var sessionUsage);
            var (role, label) = ResolveStandaloneRole(session);
            var step = ParseColumn(session.WorkflowStep);
            var title = session.WorkflowStep == LeadChat.StepName ? "Side chat" : session.WorkflowStep is null && role == AgentRoles.Lead ? "Chat" : null;

            groups.Add((sessionAt,
            [
                new TicketAgentRowDto(
                    Id: session.Id,
                    StepRunId: null,
                    Step: step,
                    Role: role,
                    Position: 0,
                    Label: label,
                    TaskTitle: title,
                    TaskInstructions: null,
                    Paths: [],
                    Provider: session.Provider,
                    Model: sessionUsage?.ActualModel ?? session.Model,
                    Effort: session.Effort,
                    Status: SessionStatusName(session.Status),
                    Attempt: 1,
                    StartedAt: sessionAt,
                    EndedAt: session.EndedAt,
                    ContextTokens: sessionUsage?.ContextUsedTokens,
                    ContextWindow: sessionUsage?.ContextWindow,
                    ContextPercent: sessionUsage?.ContextPercent,
                    InputTokens: sessionUsage?.InputTokens ?? 0,
                    OutputTokens: sessionUsage?.OutputTokens ?? 0,
                    CachedTokens: sessionUsage?.CacheReadTokens ?? 0,
                    TotalTokens: sessionUsage?.TotalTokens ?? 0,
                    EstimatedCostUsd: sessionUsage?.EstimatedCostUsd,
                    SessionId: session.Id,
                    Summary: null,
                    ChangedFiles: [],
                    Detail: session.StatusDetail),
            ]));
        }

        var orderedAgents = groups
            .OrderByDescending(g => g.SortAt)
            .SelectMany(g => g.Rows)
            .ToList();

        var totals = SumUsage([.. orderedAgents.Select(a => a.SessionId).OfType<string>().Distinct(StringComparer.Ordinal)], usageBySession);
        var (phase, workers) = ComputeWorkers(wf, stepRuns, agentsByRun);
        var switches = ComputeSwitches(switchRows, ticketSessions, usageBySession);

        return new TicketAgentsDto(
            ticketId,
            (int)wf.Revision,
            ParseColumn(wf.Col) ?? Column.Backlog,
            phase,
            workers,
            orderedAgents,
            totals,
            switches);
    }

    private static Dictionary<int, List<string>> ExtractWorkerQuestions(List<StepAgentRow> runAgents)
    {
        var map = new Dictionary<int, List<string>>();
        foreach (var agent in runAgents)
        {
            if (agent.Role != StepAgentRoles.Worker)
            {
                continue;
            }

            var question = StepContracts.Str(agent.Output?["question"]);
            if (string.IsNullOrWhiteSpace(question) && agent.Detail is { } d && d.StartsWith("Asked the Lead: ", StringComparison.Ordinal))
            {
                question = d["Asked the Lead: ".Length..].Trim();
            }

            if (string.IsNullOrWhiteSpace(question))
            {
                continue;
            }

            var pos = (int)agent.Position;
            if (!map.TryGetValue(pos, out var list))
            {
                list = [];
                map[pos] = list;
            }

            list.Add(question);
        }

        return map;
    }

    private static string? ResolveAgentTaskTitle(
        string role,
        Column step,
        int position,
        int attempt,
        JsonNode? task,
        JsonNode? output,
        Dictionary<int, List<string>> questionsByPosition)
    {
        if (role == StepAgentRoles.Clarify)
        {
            if (questionsByPosition.TryGetValue(position, out var questions) && attempt >= 1 && attempt <= questions.Count)
            {
                return "Asked the Lead: " + questions[attempt - 1];
            }

            var topic = StepContracts.Str(output?["topic"]);
            return string.IsNullOrWhiteSpace(topic) ? "Asked the Lead" : "Asked the Lead: " + topic;
        }

        if (role == StepAgentRoles.Split)
        {
            return step == Column.CodeReview ? "Divide review scope" : "Divide the plan";
        }

        return StepContracts.Str(task?["title"]);
    }

    private static (string Role, string Label) ResolveStandaloneRole(SessionDto session)
    {
        if (session.AgentRole == AgentRoles.Formal)
        {
            return ("formal", session.AgentLabel ?? "Formal verification");
        }

        if (session.AgentRole == AgentRoles.Evidence)
        {
            return ("browserQa", session.AgentLabel ?? "Browser QA");
        }

        if (session.AgentRole == AgentRoles.Reviewer)
        {
            return (AgentRoles.Reviewer, session.AgentLabel ?? "Reviewer");
        }

        if (session.AgentRole == AgentRoles.Worker)
        {
            return (AgentRoles.Worker, session.AgentLabel ?? "Worker");
        }

        return (AgentRoles.Lead, session.AgentLabel ?? "Lead");
    }

    private static TicketAgentsTotalsDto SumUsage(IReadOnlyCollection<string> sessionIds, IReadOnlyDictionary<string, SessionUsageSummaryDto> usageBySession)
    {
        var known = sessionIds.Select(usageBySession.GetValueOrDefault).OfType<SessionUsageSummaryDto>().ToList();
        return new TicketAgentsTotalsDto(
            sessionIds.Count,
            known.Sum(u => u.InputTokens),
            known.Sum(u => u.OutputTokens),
            known.Sum(u => u.CacheReadTokens),
            known.Sum(u => u.TotalTokens),
            known.Any(u => u.EstimatedCostUsd is not null) ? known.Sum(u => u.EstimatedCostUsd ?? 0m) : null);
    }

    private static (string? Phase, TicketWorkersCountDto Workers) ComputeWorkers(
        WorkflowRow wf,
        List<StepRunRow> stepRuns,
        ILookup<string, StepAgentRow> agentsByRun)
    {
        var configuredTeam = TeamSettings.Parse(wf.Team_Json);
        var teamRun = stepRuns.FirstOrDefault(r => agentsByRun[r.Id].Any());
        if (teamRun is not null)
        {
            var state = TeamRunState.Parse(teamRun.Team_State_Json);
            var stepTeam = teamRun.Step == "codeReview"
                ? (state.Team?.CodeReview ?? configuredTeam.CodeReview)
                : (state.Team?.Implementation ?? configuredTeam.Implementation);
            var used = agentsByRun[teamRun.Id]
                .Where(a => a.Role is StepAgentRoles.Worker or StepAgentRoles.Reviewer)
                .Select(a => a.Position)
                .Distinct()
                .Count();
            return (teamRun.Phase, new TicketWorkersCountDto(used, stepTeam.Limit()));
        }

        var activeTeam = wf.Col == "codeReview" ? configuredTeam.CodeReview : configuredTeam.Implementation;
        return (null, new TicketWorkersCountDto(0, activeTeam.Limit()));
    }

    private static List<TicketLeadSwitchDto> ComputeSwitches(
        List<LeadSwitchRow> newestFirst,
        IReadOnlyList<SessionDto> allSessions,
        IReadOnlyDictionary<string, SessionUsageSummaryDto> usageBySession)
    {
        if (newestFirst.Count == 0)
        {
            return [];
        }

        var leadSessions = allSessions
            .Where(IsLeadSession)
            .OrderBy(s => s.StartedAt ?? s.CreatedAt)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();

        var chronological = newestFirst.OrderBy(s => s.Created_At).ToList();
        var resultsById = new Dictionary<string, TicketLeadSwitchDto>(StringComparer.Ordinal);

        for (var i = 0; i < chronological.Count; i++)
        {
            var sw = chronological[i];
            var prevBoundary = i == 0 ? long.MinValue : chronological[i - 1].Created_At;
            var nextBoundary = i + 1 < chronological.Count ? chronological[i + 1].Created_At : long.MaxValue;

            var beforeList = new List<SessionDto>();
            var beforeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in leadSessions)
            {
                var start = s.StartedAt ?? s.CreatedAt;
                var isBefore = string.Equals(s.Id, sw.Busy_With, StringComparison.Ordinal)
                    || (start >= prevBoundary && IsBeforeSwitch(s, start, sw));
                if (isBefore && beforeIds.Add(s.Id))
                {
                    beforeList.Add(s);
                }
            }

            var afterList = new List<SessionDto>();
            if (sw.Status != "replaced")
            {
                var afterEnd = sw.Status == "failed" && sw.Settled_At is { } settled
                    ? Math.Min(settled, nextBoundary)
                    : nextBoundary;
                foreach (var s in leadSessions)
                {
                    if (beforeIds.Contains(s.Id))
                    {
                        continue;
                    }

                    var start = s.StartedAt ?? s.CreatedAt;
                    if (start < sw.Created_At || start > afterEnd || (nextBoundary < long.MaxValue && start >= nextBoundary))
                    {
                        continue;
                    }

                    if (sw.Status == "failed" && s.Provider != sw.To.Provider)
                    {
                        continue;
                    }

                    afterList.Add(s);
                }
            }

            resultsById[sw.Id] = new TicketLeadSwitchDto(
                sw.Id,
                sw.From,
                sw.To,
                sw.Status,
                sw.Detail,
                sw.Created_At,
                sw.Settled_At,
                AggregateSessions(beforeList, usageBySession),
                AggregateSessions(afterList, usageBySession));
        }

        return [.. newestFirst.Select(s => resultsById[s.Id])];
    }

    private static bool IsBeforeSwitch(SessionDto session, long start, LeadSwitchRow sw)
    {
        if (start < sw.Created_At)
        {
            return true;
        }

        if (start > sw.Created_At)
        {
            return false;
        }

        var matchesFrom = MatchesChoice(session, sw.From);
        var matchesTo = MatchesChoice(session, sw.To);
        if (matchesFrom && !matchesTo)
        {
            return true;
        }

        if (matchesTo && !matchesFrom)
        {
            return false;
        }

        return session.EndedAt is { } ended && ended < sw.Created_At;
    }

    private static bool MatchesChoice(SessionDto session, AgentChoiceDto choice)
    {
        if (session.Provider != choice.Provider)
        {
            return false;
        }

        if (choice.Model is not null && session.Model is not null
            && !string.Equals(session.Model, choice.Model, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (choice.Effort is not null && session.Effort is not null
            && !string.Equals(session.Effort, choice.Effort, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool IsLeadSession(SessionDto session)
    {
        if (session.AgentRole == AgentRoles.Lead)
        {
            return true;
        }

        if (session.AgentRole is not null)
        {
            return false;
        }

        return session.StepGroup is null
            && session.WorkflowStep is null or "explain" or "plan" or "implement";
    }

    private static TicketAgentsTotalsDto? AggregateSessions(List<SessionDto> sessions, IReadOnlyDictionary<string, SessionUsageSummaryDto> usageBySession) =>
        sessions.Count == 0 ? null : SumUsage([.. sessions.Select(s => s.Id)], usageBySession);

    private static string NormalizeStatus(string storedStatus, SessionStatus? sessionStatus)
    {
        if (storedStatus == "running" && sessionStatus == SessionStatus.AwaitingApproval)
        {
            return "awaitingApproval";
        }

        if (storedStatus == "running" && sessionStatus == SessionStatus.Queued)
        {
            return "queued";
        }

        return storedStatus;
    }

    private static string SessionStatusName(SessionStatus status) => status switch
    {
        SessionStatus.Queued => "queued",
        SessionStatus.Starting => "starting",
        SessionStatus.Running => "running",
        SessionStatus.AwaitingApproval => "awaitingApproval",
        SessionStatus.Idle => "idle",
        SessionStatus.Completed => "completed",
        SessionStatus.Failed => "failed",
        SessionStatus.Cancelled => "cancelled",
        SessionStatus.Interrupted => "interrupted",
        _ => "idle",
    };

    private static Column? ParseColumn(string? value) => value switch
    {
        "backlog" => Column.Backlog,
        "explain" => Column.Explain,
        "plan" or "planReview" => Column.Plan,
        "implement" => Column.Implement,
        "testing" => Column.Testing,
        "codeReview" => Column.CodeReview,
        "done" => Column.Done,
        _ => null,
    };

    private static ProviderKind? ParseProvider(string? value) =>
        !string.IsNullOrWhiteSpace(value) && ProviderWireNames.TryParse(value, out var kind) ? kind : null;
}
