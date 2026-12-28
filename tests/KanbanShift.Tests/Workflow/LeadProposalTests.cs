using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.LeadChatTests;
using static KanbanShift.Tests.TeamScript;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D45: a change that the Lead proposes in the side chat happens only after the user approved exactly that change, once, at a safe point.</summary>
public sealed class LeadProposalTests
{
    private static object Change(string kind = "code", string summary = "Test a lost network.") => new
    {
        kind,
        summary,
        instructions = "Add the test Sign_in_without_network. " + summary,
        impact = "One more test. The step takes a little longer.",
        unchanged = "The sign-in form stays as it is.",
    };

    private static object Proposes(string kind = "code", string summary = "Test a lost network.", int? times = 1) =>
        Answer("I can do that when you approve it.", Change(kind, summary), times);

    private static List<JsonElement> Proposals(JsonElement chat) => [.. chat.GetProperty("proposals").EnumerateArray()];

    private static async Task<JsonElement> ProposalAsync(SessionsTests.Env env, string state) =>
        Proposals(await UntilAsync(env, c => Proposals(c) is { Count: > 0 } all && Text(all[^1], "state") == state, "the proposal is " + state))[^1];

    private static async Task<JsonElement> ProposeAsync(SessionsTests.Env env, string text = "Add a check for a lost network", string state = "pending")
    {
        await AskAsync(env, text);
        await MessageAsync(env, "answered");
        return await ProposalAsync(env, state);
    }

    private static Task<JsonElement> DecideAsync(SessionsTests.Env env, JsonElement proposal, string action, HttpStatusCode expected = HttpStatusCode.OK, int ticket = 0) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/lead-chat/proposals/{Text(proposal, "id")}/{action}",
            new { contentHash = Text(proposal, "contentHash") }, expected);

    private static List<string?> Events(JsonElement proposal) => [.. proposal.GetProperty("events").EnumerateArray().Select(e => Text(e, "type"))];

    // ================================================================ LEAD-04

    [Fact]
    public async Task Nothing_happens_before_the_user_approves_even_when_the_cli_approves_by_itself()
    {
        await using var env = await TwoWorkersAsync(Proposes(), Proposes("scope", "Sign in with a phone number."));
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{env.ProjectId}/approval-modes/claudeCode", new { approvalMode = "fullAccess", confirmFullAccess = true });
        var agents = await AgentsAsync(env);
        var workflow = await GetAsync(env);

        var small = await ProposeAsync(env);
        await AskAsync(env, "Use a phone number instead");
        var chat = await UntilAsync(env, c => Proposals(c).Count == 2, "the second proposal");
        var large = Proposals(chat)[1];

        Assert.Equal(("code", "Test a lost network.", "pending"), (Text(small, "kind"), Text(small, "summary"), Text(small, "state")));
        Assert.Equal(("One more test. The step takes a little longer.", "The sign-in form stays as it is."), (Text(small, "impact"), Text(small, "unchanged")));
        Assert.Contains("Lead", Text(small, "handling"), StringComparison.Ordinal);
        Assert.Equal(("scope", "pending"), (Text(large, "kind"), Text(large, "state")));
        Assert.Contains("plan", Text(large, "handling"), StringComparison.Ordinal);
        Assert.NotEqual(Text(small, "contentHash"), Text(large, "contentHash"));
        Assert.Equal(["proposed"], Events(small));
        var basis = small.GetProperty("basis");
        Assert.Equal((env.ProjectId, workflow.GetProperty("revision").GetInt32(), Text(Assert.Single(await StepRunsAsync(env)), "id")),
            (Text(basis, "projectId"), basis.GetProperty("revision").GetInt32(), Text(basis, "stepRunId")));
        Assert.Equal(Text(small, "id"), Text(chat.GetProperty("messages")[0], "proposalId"));

        Assert.Equal(agents.Select(a => a.GetRawText()), (await AgentsAsync(env)).Select(a => a.GetRawText()));
        Assert.Equal(State(workflow), State(await GetAsync(env)));
        Assert.All((await SessionsAsync(env)).Where(s => Text(s, "workflowStep") == "leadChat"), s => Assert.Equal("readOnly", Text(s, "approvalMode")));
        env.Claude.Release("one");
        env.Claude.Release("two");
        await WaitAsync(env, "testing/blocked");
        Assert.Single(await StepRunsAsync(env));
    }

    // ================================================================ LEAD-05

    [Fact]
    public async Task Keeping_the_old_plan_ends_the_proposal()
    {
        await using var env = await StandingStillAsync(1, Proposes(), Answer("Fine, as you like."));
        var proposal = await ProposeAsync(env);

        // Only the button decides. A message is a message.
        await AskAsync(env, "OK, do it");
        await UntilAsync(env, c => c.GetProperty("messages").GetArrayLength() == 2 && Text(c.GetProperty("messages")[1], "state") == "answered", "the second answer");
        Assert.Equal("pending", Text(await ProposalAsync(env, "pending"), "state"));

        await DecideAsync(env, proposal, "reject");
        var kept = await ProposalAsync(env, "rejected");
        Assert.Equal(["proposed", "rejected"], Events(kept));
        await DecideAsync(env, proposal, "reject");
        Assert.Equal("proposal_rejected", Text(await DecideAsync(env, proposal, "approve", HttpStatusCode.Conflict), "code"));
        Assert.Equal(["proposed", "rejected"], Events(await ProposalAsync(env, "rejected")));
        Assert.Single(await StepRunsAsync(env));
        Assert.Equal("testing/blocked", State(await GetAsync(env)));
    }

    [Fact]
    public async Task A_proposal_waits_through_a_restart_and_nothing_is_sent_again()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Proposes(), Finish(times: 1, waitFor: "implement"), Finish());
        await TeamScript.StartAsync(env, null);
        await WaitForTurnsAsync(env, "finish");
        var proposal = await ProposeAsync(env);

        var again = await env.RestartAsync();
        Assert.Equal("implement/interrupted", State(await GetAsync(again)));
        Assert.Equal(Text(proposal, "contentHash"), Text(await ProposalAsync(again, "pending"), "contentHash"));
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        Assert.Single(await StepRunsAsync(again));
        Assert.Single(again.Claude.Scripted("side-chat"));

        await DecideAsync(again, proposal, "approve");
        await ProposalAsync(again, "applied");
        await WaitAsync(again, "testing/blocked");
        Assert.Equal(2, (await StepRunsAsync(again)).Count);
    }

    [Fact]
    public async Task Time_never_approves()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc,
            configure: s => s.AddSingleton(new WorkflowOptions { FormalRequired = false, LeadProposalLifetime = TimeSpan.Zero }));
        Script(env.Claude, Proposes(), Finish());
        await TeamScript.StartAsync(env, null);
        await WaitAsync(env, "testing/blocked");
        var proposal = await ProposeAsync(env, state: "expired");
        Assert.Equal("proposal_expired", Text(await DecideAsync(env, proposal, "approve", HttpStatusCode.Conflict), "code"));
        Assert.Single(await StepRunsAsync(env));
    }

    // ================================================================ LEAD-06

    [Fact]
    public async Task An_approved_change_waits_for_the_workers_and_is_made_once()
    {
        await using var env = await TwoWorkersAsync(Proposes());
        var agents = await AgentsAsync(env);
        var proposal = await ProposeAsync(env);

        await Task.WhenAll(DecideAsync(env, proposal, "approve"), DecideAsync(env, proposal, "approve"), DecideAsync(env, proposal, "approve"));
        await ProposalAsync(env, "waitingSafePoint");
        await UntilWriterAsync(env, "the team of agents");
        Assert.Equal(agents.Select(a => a.GetRawText()), (await AgentsAsync(env)).Select(a => a.GetRawText()));

        env.Claude.Release("one");
        await WaitForAgentsAsync(env, ("Worker 1", "succeeded"), ("Worker 2", "running"));
        Assert.Equal("waitingSafePoint", Text(await ProposalAsync(env, "waitingSafePoint"), "state"));
        Assert.Single(await StepRunsAsync(env));

        env.Claude.Release("two");
        var applied = await ProposalAsync(env, "applied");
        await WaitAsync(env, "testing/blocked");
        var runs = (await StepRunsAsync(env)).Where(r => Text(r, "step") == "implement").ToList();
        Assert.Equal(["succeeded", "succeeded"], runs.Select(r => Text(r, "status")));
        Assert.Contains("Add the test Sign_in_without_network.", Text(runs[0], "note"), StringComparison.Ordinal);
        Assert.Equal(runs[0].GetProperty("revision").GetInt32(), applied.GetProperty("appliedRevision").GetInt32());
        Assert.Equal(["proposed", "approved", "waitingSafePoint", "applied"], Events(applied));
        Assert.Equal("user", Text(applied, "decidedBy"));
        Assert.Equal(["worker-1", "worker-2"], env.Claude.Scripted("worker-1").Select(_ => "worker-1").Concat(env.Claude.Scripted("worker-2").Select(_ => "worker-2")));

        // The response got lost, so the client approves again.
        await DecideAsync(env, proposal, "approve");
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Equal(2, (await StepRunsAsync(env)).Count(r => Text(r, "step") == "implement"));
        Assert.Equal(1, await ScalarAsync<int>(env, "SELECT COUNT(*) FROM lead_proposal_events WHERE type = 'applied'"));
    }

    private static async Task UntilWriterAsync(SessionsTests.Env env, string waitingFor)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (Text(await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/writer"), "waitingFor") != waitingFor)
        {
            Assert.True(DateTime.UtcNow < deadline, "The writer never waited for " + waitingFor);
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task An_approved_change_of_scope_still_needs_an_approved_plan()
    {
        await using var env = await StandingStillAsync(1, Proposes("scope", "Sign in with a phone number."),
            new { match = "Current step: Plan.", structured = Plan });
        var proposal = await ProposeAsync(env);
        await DecideAsync(env, proposal, "approve");
        await ProposalAsync(env, "applied");

        await UntilAsync(env, c => Text(c, "column") == "plan" && Text(c, "substate") == "awaitingUser", "the new plan waits for the user");
        Assert.True(NeedsPlanApproval(await GetAsync(env)));
        Assert.Equal(["plan", "implement"], (await StepRunsAsync(env)).Select(r => Text(r, "step")));
    }

    // ================================================================ LEAD-07

    [Fact]
    public async Task A_proposal_counts_only_for_the_plan_the_ticket_and_the_text_it_was_written_for()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc, tickets: 2);
        Script(env.Claude, Proposes(), Proposes("scope"), new { match = "Current step: Plan.", structured = Plan });
        await TeamScript.StartAsync(env, null, "plan");
        await UntilAsync(env, c => Text(c, "column") == "plan" && Text(c, "substate") == "awaitingUser", "the plan waits for the user");
        var proposal = await ProposeAsync(env);
        Assert.Equal(1, proposal.GetProperty("basis").GetProperty("planVersion").GetInt32());

        await DecideAsync(env, proposal, "approve", HttpStatusCode.NotFound, ticket: 1);
        var url = $"/api/tickets/{env.Tickets[0]}/lead-chat/proposals/{Text(proposal, "id")}/approve";
        await env.Ctx.JsonAsync(HttpMethod.Post, url, new { }, HttpStatusCode.BadRequest);
        Assert.Equal("proposal_changed", Text(await env.Ctx.JsonAsync(HttpMethod.Post, url, new { contentHash = "other" }, HttpStatusCode.Conflict), "code"));
        Assert.Equal("pending", Text(await ProposalAsync(env, "pending"), "state"));

        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/plan", new { markdown = "## Plan\n1. Something else", baseVersion = 1 });
        Assert.Equal("proposal_stale", Text(await DecideAsync(env, proposal, "approve", HttpStatusCode.Conflict), "code"));
        Assert.Equal(["proposed", "stale"], Events(await ProposalAsync(env, "stale")));
        Assert.Equal("proposal_stale", Text(await DecideAsync(env, proposal, "retry", HttpStatusCode.Conflict), "code"));
        Assert.Single(await StepRunsAsync(env));

        // The Lead looks at the new plan, and that proposal counts.
        var fresh = await ProposeAsync(env, "Look at it again");
        Assert.Equal(2, fresh.GetProperty("basis").GetProperty("planVersion").GetInt32());
    }

    [Fact]
    public async Task A_proposal_ends_with_the_run_it_was_written_for()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Proposes(), Finish(waitFor: "implement"));
        await TeamScript.StartAsync(env, null);
        await WaitForTurnsAsync(env, "finish");
        var proposal = await ProposeAsync(env);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
        await ProposalAsync(env, "stale");
        Assert.Equal("proposal_stale", Text(await DecideAsync(env, proposal, "approve", HttpStatusCode.Conflict), "code"));
        Assert.Single(await StepRunsAsync(env));
    }

    [Fact]
    public async Task An_agent_cannot_approve()
    {
        await using var env = await StandingStillAsync(1, Proposes());
        var proposal = await ProposeAsync(env);
        var access = env.Ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>().Grant("worker-session", env.ProjectId, env.Tickets[0], "implement", "claudeCode");
        await using (var agent = await McpProxyTests.ConnectAgentAsync(access))
        {
            Assert.DoesNotContain(await agent.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken), t =>
                t.Name.Contains("proposal", StringComparison.OrdinalIgnoreCase) || t.Name.Contains("approve", StringComparison.OrdinalIgnoreCase));
        }

        using var http = env.Ctx.F.Client();
        using var request = env.Ctx.F.Post($"/api/tickets/{env.Tickets[0]}/lead-chat/proposals/{Text(proposal, "id")}/approve",
            new { contentHash = Text(proposal, "contentHash") });
        request.Headers.Add("Authorization", "Bearer " + access.BearerToken);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.Equal(["proposed"], Events(await ProposalAsync(env, "pending")));
        Assert.Single(await StepRunsAsync(env));
    }

    // ================================================================ LEAD-08

    /// <summary>The checkpoints of the app, on a disk that can be full.</summary>
    private sealed class Disk
    {
        public volatile bool Full;
    }

    private sealed class DiskCheckpoints(ICheckpoints real, Disk disk) : ICheckpoints
    {
        public Task<CheckpointDto> SaveAsync(string ticketId, string workspacePath, CheckpointReason reason, string? label, CancellationToken ct = default) =>
            disk.Full ? throw new IOException("The disk is full.") : real.SaveAsync(ticketId, workspacePath, reason, label, ct);

        public Task<IReadOnlyList<CheckpointDto>> ListAsync(string ticketId, CancellationToken ct = default) => real.ListAsync(ticketId, ct);

        public Task<CheckpointDto> RestoreAsync(string ticketId, string checkpointId, CancellationToken ct = default) => real.RestoreAsync(ticketId, checkpointId, ct);

        public Task DeleteForTicketAsync(string ticketId, CancellationToken ct = default) => real.DeleteForTicketAsync(ticketId, ct);
    }

    [Fact]
    public async Task Without_a_checkpoint_nothing_changes_and_the_user_can_try_again()
    {
        var disk = new Disk { Full = true };
        await using var env = await SessionsTests.SetupAsync(description: WithAc,
            configure: s => s.AddSingleton<ICheckpoints>(sp => new DiskCheckpoints(sp.GetRequiredService<Checkpoints>(), disk)));
        Script(env.Claude, Proposes(), Finish(times: 1, waitFor: "implement"), Finish());
        await TeamScript.StartAsync(env, null);
        await WaitForTurnsAsync(env, "finish");
        var proposal = await ProposeAsync(env);
        await DecideAsync(env, proposal, "approve");
        await ProposalAsync(env, "waitingSafePoint");
        env.Claude.Release("implement");

        var failed = await ProposalAsync(env, "failed");
        Assert.Equal("The disk is full.", Text(failed, "problem"));
        Assert.Equal(["proposed", "approved", "waitingSafePoint", "failed"], Events(failed));
        // The workflow goes on with the work it had.
        await WaitAsync(env, "testing/blocked");
        Assert.DoesNotContain(await StepRunsAsync(env), r => (Text(r, "note") ?? "").Contains("Sign_in_without_network", StringComparison.Ordinal));
        Assert.Equal(0, await ScalarAsync<int>(env, "SELECT COUNT(*) FROM workspace_leases"));

        // An approval is not a retry.
        await DecideAsync(env, proposal, "approve");
        Assert.Equal("failed", Text(await ProposalAsync(env, "failed"), "state"));
        disk.Full = false;
        await DecideAsync(env, proposal, "retry");
        await ProposalAsync(env, "applied");
        await WaitAsync(env, "testing/blocked");
        Assert.Single(await StepRunsAsync(env), r => (Text(r, "note") ?? "").Contains("Sign_in_without_network", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Another_writer_keeps_the_folder_and_an_approval_is_not_lost_in_a_restart()
    {
        await using var env = await StandingStillAsync(1, Proposes());
        var proposal = await ProposeAsync(env);
        var workspace = Text(await GetAsync(env), "workspacePath")!;
        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        Assert.Null(await leases.TryAcquireAsync(workspace, "session", "terminal:t1", env.Tickets[0], TestContext.Current.CancellationToken));

        await DecideAsync(env, proposal, "approve");
        await UntilWriterAsync(env, "an agent in a terminal");
        Assert.Equal("waitingSafePoint", Text(await ProposalAsync(env, "waitingSafePoint"), "state"));
        Assert.Equal("terminal:t1", (await leases.HolderAsync(workspace, TestContext.Current.CancellationToken))!.HolderId);
        Assert.Single(await StepRunsAsync(env));

        // The user stops the waiting. That is not a success.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/writer/cancel-takeover", new { });
        Assert.NotNull(Text(await ProposalAsync(env, "failed"), "problem"));
        await DecideAsync(env, proposal, "retry");
        await UntilWriterAsync(env, "an agent in a terminal");

        // Leases end with the app. The approval stays, and only the user starts it again.
        var again = await env.RestartAsync();
        Assert.NotNull(Text(await ProposalAsync(again, "approved"), "problem"));
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        Assert.Single(await StepRunsAsync(again));
        await DecideAsync(again, proposal, "retry");
        await ProposalAsync(again, "applied");
        await WaitAsync(again, "testing/blocked");
        Assert.Equal(2, (await StepRunsAsync(again)).Count);
        Assert.Equal(1, await ScalarAsync<int>(again, "SELECT COUNT(*) FROM lead_proposal_events WHERE type = 'applied'"));
    }

    private static Task<int> ChangeProposalAsync(SessionsTests.Env env, JsonElement proposal, string set) =>
        env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().WriteAsync((c, tx) =>
            c.ExecuteAsync($"UPDATE lead_proposals SET {set} WHERE id = @id", new { id = Text(proposal, "id") }, tx));

    [Fact]
    public async Task The_step_of_an_applied_change_starts_even_when_the_safe_point_ends_late()
    {
        await using var env = await StandingStillAsync(1, Proposes());
        var proposal = await ProposeAsync(env);
        await ChangeProposalAsync(env, proposal, "state = 'waitingSafePoint'");
        var chat = env.Ctx.F.App.Services.GetRequiredService<LeadChat>();
        var writer = env.Ctx.F.App.Services.GetRequiredService<WorkspaceWriter>();

        // The new step decides whether it may start while the safe point is still held.
        string? reason = null;
        var result = await writer.RunAtSafePointAsync(env.Tickets[0], "proposal:late", async ct =>
        {
            var applied = await chat.ApplyProposalNowAsync(env.Tickets[0], Text(proposal, "id")!, Text(proposal, "contentHash")!, ct);
            while ((await StepRunsAsync(env)).Count == 1 && reason != "pausedForChat")
            {
                await Task.Delay(20, ct);
                reason = Text(await GetAsync(env), "reason");
            }

            return applied;
        }, TestContext.Current.CancellationToken);

        Assert.Equal((true, null), (result.Applied, result.Problem));
        Assert.NotEqual("pausedForChat", reason);
        await WaitAsync(env, "testing/blocked");
        Assert.Equal(["succeeded", "succeeded"], (await StepRunsAsync(env)).Select(r => Text(r, "status")));
        Assert.Equal(0, await ScalarAsync<int>(env, "SELECT COUNT(*) FROM workspace_leases"));
    }

    [Fact]
    public async Task The_workflow_goes_on_when_the_approved_change_expired_before_the_safe_point()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Proposes(), Finish(times: 1, waitFor: "implement"), Finish());
        await TeamScript.StartAsync(env, null);
        await WaitForTurnsAsync(env, "finish");
        var proposal = await ProposeAsync(env);
        await DecideAsync(env, proposal, "approve");
        await UntilWriterAsync(env, "the running step");
        await ChangeProposalAsync(env, proposal, "expires_at = 0");
        env.Claude.Release("implement");

        await ProposalAsync(env, "expired");
        await WaitAsync(env, "testing/blocked");
        Assert.Single(await StepRunsAsync(env));
    }
}
