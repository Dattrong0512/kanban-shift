using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Team;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D38: the stored agents of a team run, and what the rest of the workflow does with them.</summary>
public sealed class StepAgentsTests
{
    private static readonly AgentChoiceDto Claude = new(ProviderKind.ClaudeCode, null, "sonnet", null);

    private static async Task<(TestDb Db, StepAgents Agents, ManualTime Time)> StoreAsync()
    {
        var t = await TestDb.CreateAsync();
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, updated_at) VALUES ('t1', 'p1', 'implement', 'running', 1);
            """, transaction: tx));
        await AddRunAsync(t.Db, "run-1", 1, 1000);
        var time = new ManualTime(DateTimeOffset.FromUnixTimeMilliseconds(2000));
        return (t, new StepAgents(t.Db, new OutboxSignal(), time), time);
    }

    private static Task<int> AddRunAsync(SqliteDatabase db, string id, int attempt, long startedAt) => db.WriteAsync((c, tx) => c.ExecuteAsync(
        """
        UPDATE step_runs SET status = 'interrupted' WHERE status = 'running';
        INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, status, started_at)
        VALUES (@id, 't1', 'implement', @attempt, 1, 1, 'running', @startedAt)
        """, new { id, attempt, startedAt }, tx));

    [Fact]
    public async Task An_agent_belongs_to_its_session_and_ends_only_once()
    {
        var (db, agents, time) = await StoreAsync();
        await using var _ = db;
        var worker = agents.New("run-1", "t1", StepAgentRoles.Worker, 1, 1, "API", Claude, """{"title":"The API"}""", @"C:\w1");
        var split = agents.New("run-1", "t1", StepAgentRoles.Split, 1, 1, "Lead", Claude);
        Assert.True(await agents.AdvanceAsync("run-1", TeamPhases.Workers, "abc", new TeamRunState { GitRunId = "run-1", SnapshotTree = "tree" }, [worker, split]));

        var found = (await agents.FindBySessionAsync(worker.Session_Id!))!;
        Assert.Equal((worker.Id, true, Claude, @"C:\w1"), (found.Id, found.IsRunning, found.Agent, found.Worktree_Path));
        Assert.Null(await agents.FindBySessionAsync("another session"));
        Assert.Equal(["split", "worker"], (await agents.ListAsync("run-1")).Select(a => a.Role));

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(await agents.FinishAsync(worker.Id, StepAgentStatus.Succeeded, output: JsonNode.Parse("""{"summary":"Done."}"""), resultCommit: "def"));
        Assert.False(await agents.FinishAsync(worker.Id, StepAgentStatus.Failed, "The same event again."));
        var dto = (await agents.ListAsync("run-1"))[1].ToDto();
        Assert.Equal(("succeeded", "The API", "Done.", null, 7000L), (dto.Status, dto.Title, dto.Summary, dto.Detail, dto.EndedAt));

        await using var c = await db.Db.OpenReadAsync();
        var events = (await c.QueryAsync<string>("SELECT payload_json FROM events WHERE type = 'WorkflowTeamChanged'")).ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(("t1", "run-1"), (JsonElement.Parse(e).GetProperty("ticketId").GetString(), JsonElement.Parse(e).GetProperty("stepRunId").GetString())));
        var run = await c.QuerySingleAsync<(string Phase, string Snapshot, string State)>("SELECT phase, snapshot_commit, team_state_json FROM step_runs");
        Assert.Equal(("workers", "abc", "tree"), (run.Phase, run.Snapshot, TeamRunState.Parse(run.State).SnapshotTree));
    }

    [Fact]
    public async Task A_closed_run_accepts_nothing_and_keeps_no_running_agent()
    {
        var (db, agents, _) = await StoreAsync();
        await using var __ = db;
        var first = agents.New("run-1", "t1", StepAgentRoles.Worker, 1, 1, "API", Claude);
        var second = agents.New("run-1", "t1", StepAgentRoles.Worker, 2, 1, "Web", Claude);
        await agents.AdvanceAsync("run-1", agents: [first, second]);
        await agents.FinishAsync(first.Id, StepAgentStatus.Succeeded);

        Assert.Equal(0, await db.Db.WriteAsync((c, tx) => StepAgents.CloseOrphansAsync(c, tx, "t1", StepAgentStatus.Cancelled, "Stopped.", 9)));
        await db.Db.WriteAsync((c, tx) => c.ExecuteAsync("UPDATE step_runs SET status = 'cancelled'", transaction: tx));
        Assert.Equal(0, await db.Db.WriteAsync((c, tx) => StepAgents.CloseOrphansAsync(c, tx, "t2", StepAgentStatus.Cancelled, "Stopped.", 9)));
        Assert.Equal(1, await db.Db.WriteAsync((c, tx) => StepAgents.CloseOrphansAsync(c, tx, null, StepAgentStatus.Cancelled, "Stopped.", 9)));
        Assert.Equal([("succeeded", null), ("cancelled", "Stopped.")], (await agents.ListAsync("run-1")).Select(a => (a.Status, a.Detail)));

        Assert.False(await agents.AdvanceAsync("run-1", TeamPhases.Finish, agents: [agents.New("run-1", "t1", StepAgentRoles.Worker, 3, 1, "Late", Claude)]));
        Assert.Equal(2, (await agents.ListAsync("run-1")).Count);
    }

    [Fact]
    public async Task Work_that_a_retry_takes_over_moves_with_its_session_and_is_not_counted_as_rework()
    {
        var (db, agents, time) = await StoreAsync();
        await using var _ = db;
        var done = agents.New("run-1", "t1", StepAgentRoles.Worker, 1, 1, "API", Claude);
        var failed = agents.New("run-1", "t1", StepAgentRoles.Worker, 2, 1, "Web", Claude);
        await agents.AdvanceAsync("run-1", agents: [done, failed]);
        await agents.FinishAsync(done.Id, StepAgentStatus.Succeeded);

        await AddRunAsync(db.Db, "run-2", 2, 5000);
        time.Advance(TimeSpan.FromSeconds(10));
        var again = agents.New("run-2", "t1", StepAgentRoles.Worker, 2, 1, "Web", Claude);
        await db.Db.WriteAsync(async (c, tx) =>
        {
            Assert.Equal(1, await StepAgents.MoveAsync(c, tx, [done.Id], "run-2"));
            await StepAgents.InsertAsync(c, tx, [again]);
        });
        Assert.Equal(["API", "Web"], (await agents.ListAsync("run-2")).Select(a => a.Label));
        Assert.Equal("Web", Assert.Single(await agents.ListAsync("run-1")).Label);

        var history = new StepRunHistory(db.Db);
        var spans = await history.ListBySessionsAsync([done.Session_Id!, failed.Session_Id!, again.Session_Id!, "chat"]);
        Assert.Equal([("run-2", 1, done.Session_Id!), ("run-1", 1, failed.Session_Id!), ("run-2", 2, again.Session_Id!)],
            spans.OrderBy(s => s.StartedAt).ThenBy(s => s.SessionId == failed.Session_Id).Select(s => (s.RunId, s.Attempt, s.SessionId)));
        Assert.All(spans, s => Assert.Equal("implement", s.Step));
        Assert.Null(Assert.Single(await history.ListBySessionsAsync([again.Session_Id!])).EndedAt);
        Assert.Empty(await history.ListBySessionsAsync(["chat"]));
    }

    /// <summary>The run of the step that started, once its session has an id.</summary>
    private static async Task<string> RunIdAsync(SessionsTests.Env env)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var runs = await StepRunsAsync(env);
            if (runs.Count > 0 && runs[0].GetProperty("sessionId").GetString() is not null)
            {
                return runs[0].GetProperty("id").GetString()!;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The step never got a session.");
    }

    [Fact]
    public async Task A_ticket_shows_the_agents_of_its_run_and_cancel_ends_them()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, new { match = "Current step: Explain.", waitFor = "go", structured = new { summary = "S", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } });
        Assert.Equal(JsonValueKind.Null, (await StartAsync(env)).GetProperty("teamRun").ValueKind);
        var runId = await RunIdAsync(env);
        var agents = env.Ctx.F.App.Services.GetRequiredService<StepAgents>();
        await agents.AdvanceAsync(runId, TeamPhases.Workers, state: new TeamRunState { Conflicts = ["src/app.txt"] },
            agents: [agents.New(runId, env.Tickets[0], StepAgentRoles.Worker, 1, 2, "API", Claude, """{"title":"The API"}""")]);

        var run = (await GetAsync(env)).GetProperty("teamRun");
        Assert.Equal((runId, "explain", "workers", "src/app.txt"), (run.GetProperty("stepRunId").GetString(), run.GetProperty("step").GetString(),
            run.GetProperty("phase").GetString(), run.GetProperty("conflicts")[0].GetString()));
        var agent = Assert.Single(run.GetProperty("agents").EnumerateArray());
        Assert.Equal(("worker", 1, 2, "API", "running", "The API"), (agent.GetProperty("role").GetString(), agent.GetProperty("position").GetInt32(),
            agent.GetProperty("attempt").GetInt32(), agent.GetProperty("label").GetString(), agent.GetProperty("status").GetString(), agent.GetProperty("title").GetString()));
        Assert.Equal("sonnet", agent.GetProperty("agent").GetProperty("model").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
        Assert.Equal("cancelled", Assert.Single(await agents.ListAsync(runId)).Status);
    }

    [Fact]
    public async Task No_chat_takes_the_ticket_between_two_sessions_of_a_team()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, new { match = "", text = "Hello." });
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var ticketId = env.Tickets[0];
        var chats = $"/api/tickets/{ticketId}/sessions";
        var chat = await env.Ctx.JsonAsync(HttpMethod.Post, chats, new { provider = "claudeCode", mode = "ask", text = "Hi" });
        var chatId = chat.GetProperty("id").GetString()!;
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{chatId}/stop");
        await db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, updated_at) VALUES (@ticketId, @projectId, 'implement', 'running', 1);
            INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, status, started_at, phase)
            VALUES ('run-1', @ticketId, 'implement', 1, 1, 1, 'running', 1, 'workers');
            """, new { ticketId, projectId = env.ProjectId }, tx));

        var refused = await env.Ctx.JsonAsync(HttpMethod.Post, chats, new { provider = "claudeCode", mode = "write", text = "Hi" }, HttpStatusCode.Conflict);
        Assert.Equal("ticket_busy", refused.GetProperty("code").GetString());

        // D43: a chat that only reads runs beside the team, and the team's next session does not wait for it.
        var reader = await env.Ctx.JsonAsync(HttpMethod.Post, chats, new { provider = "claudeCode", mode = "ask", text = "Hi" });
        Assert.Equal("reader", reader.GetProperty("agentRole").GetString());
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var next = await sessions.StartAsync(new StartSessionRequest(ticketId, ProviderKind.ClaudeCode, AgentMode.Ask, "Go on") { WorkflowStep = "implement" });
        Assert.Contains(await sessions.ListForTicketAsync(ticketId), s => s.Id == next.Id);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{next.Id}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{reader.GetProperty("id").GetString()}/stop");

        await db.WriteAsync((c, tx) => c.ExecuteAsync("UPDATE step_runs SET status = 'interrupted'", transaction: tx));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{chatId}/messages", new { text = "One more thing" });
    }

    [Fact]
    public async Task Agents_that_worked_when_the_app_closed_are_interrupted()
    {
        await using var first = await SessionsTests.SetupAsync(description: WithAc);
        Script(first.Claude, new { match = "Current step: Explain.", waitFor = "never" });
        await StartAsync(first);
        var runId = await RunIdAsync(first);
        var before = first.Ctx.F.App.Services.GetRequiredService<StepAgents>();
        await before.AdvanceAsync(runId, TeamPhases.Review, agents: [before.New(runId, first.Tickets[0], StepAgentRoles.Reviewer, 1, 1, "Security", Claude)]);

        var env = await first.RestartAsync();
        Assert.Equal("explain/interrupted", State(await GetAsync(env)));
        Assert.Equal("interrupted", Assert.Single(await env.Ctx.F.App.Services.GetRequiredService<StepAgents>().ListAsync(runId)).Status);
    }
}
