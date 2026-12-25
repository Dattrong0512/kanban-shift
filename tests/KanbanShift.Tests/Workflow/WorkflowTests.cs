using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>M5: the workflow engine end to end with the fake Claude CLI answering each step with structured output.</summary>
public sealed class WorkflowTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(90);

    internal const string WithAc = """
        As a user I want to sign in.

        ## Acceptance Criteria
        - User can sign in with email and password
        - Show an error when the password is wrong
        """;

    internal static object Review(string verdict, params (string Id, string Status)[] ac) => new
    {
        verdict,
        summary = verdict == "approved" ? "Looks good." : "Needs work.",
        findings = verdict == "approved"
            ? Array.Empty<object>()
            : [new { id = "F1", severity = "major", title = "Wrong password path missing", detail = "AC-2 is not handled." }],
        acceptanceCriteria = ac.Select(a => new { criterionId = a.Id, status = a.Status, evidence = "plan section 2" }).ToArray(),
        previousFindings = verdict == "approved" ? Ids.Select(id => new { id, status = "resolved", note = "Handled now." }).ToArray() : [],
    };

    /// <summary>App-assigned finding ids the fake agents answer; ids that are not open are ignored by KanbanShift.</summary>
    private static readonly string[] Ids = ["F-1", "F-2", "F-3", "F-4", "F-5", "F-6"];

    internal static readonly object[] Responses = [.. Ids.Select(id => new { id, status = "fixed", note = "Fixed." })];

    internal static readonly object Plan = new
    {
        markdown = "## Plan\n1. Add the sign-in form\n2. Show an error on a wrong password",
        acMapping = new[]
        {
            new { criterionId = "AC-1", approach = "Form posts to /login" },
            new { criterionId = "AC-2", approach = "Error banner on 401" },
        },
        findingResponses = Responses,
    };

    internal static void Script(FakeAgent agent, params object[] responses) => agent.SetScenario(new
    {
        responses,
    });

    internal static Task<JsonElement> GetAsync(SessionsTests.Env env, int ticket = 0) =>
        env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[ticket]}/workflow");

    internal static Task<JsonElement> StartAsync(SessionsTests.Env env, int ticket = 0, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
        }, expected);

    /// <summary>Every stored run of the ticket, newest first. The workflow API returns only the latest run of each step.</summary>
    internal static async Task<IReadOnlyList<JsonElement>> StepRunsAsync(SessionsTests.Env env, int ticket = 0)
    {
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using var c = await db.OpenReadAsync();
        var rows = await c.QueryAsync<string>(
            """
            SELECT json_object('id', id, 'step', step, 'attempt', attempt, 'revision', revision, 'status', status, 'sessionId', session_id,
                'note', note, 'outcomeCode', outcome_code, 'outcomeDetail', outcome_detail, 'openFindings', json(open_findings_json),
                'findingResponses', json(COALESCE(finding_responses_json, '[]')))
            FROM step_runs WHERE ticket_id = @ticketId ORDER BY rowid DESC
            """, new { ticketId = env.Tickets[ticket] });
        return [.. rows.Select(json => JsonElement.Parse(json))];
    }

    internal static string State(JsonElement w) => $"{w.GetProperty("column").GetString()}/{w.GetProperty("substate").GetString()}";

    internal static async Task<JsonElement> MoveToPlanAfterExplainAsync(SessionsTests.Env env, int ticket = 0)
    {
        var explained = await WaitAsync(env, "explain/idle", ticket);
        var actions = explained.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.Contains("startPlan", actions);
        Assert.Contains("runStep", actions);
        Assert.Equal(JsonValueKind.Object, explained.GetProperty("explain").ValueKind);
        return await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/workflow/drag", new
        {
            column = "plan",
        });
    }

    internal static bool NeedsPlanApproval(JsonElement w) =>
        State(w) == "planReview/awaitingUser" && w.GetProperty("reason").GetString() == "approveImplementation";

    /// <summary>The user's Approve click in the Plan tab.</summary>
    internal static Task<JsonElement> ApprovePlanAsync(SessionsTests.Env env, int ticket = 0) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/workflow/approveImplementation");

    /// <summary>Waits for a state, approving a reviewed plan on the way like a user would.</summary>
    internal static async Task<JsonElement> WaitAsync(SessionsTests.Env env, string state, int ticket = 0)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement w = default;
        while (DateTime.UtcNow < deadline)
        {
            w = await GetAsync(env, ticket);
            if (State(w) == state)
            {
                return w;
            }

            if (NeedsPlanApproval(w))
            {
                await ApprovePlanAsync(env, ticket);
                continue;
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"Workflow never reached {state}. Last: {w.GetRawText()}");
    }

    [Fact]
    public async Task Jira_ac_ticket_runs_explain_plan_review_and_implement_then_stops_at_testing()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new
            {
                match = "Current step: Implement.",
                structured = new { summary = "Added the form.", filesChanged = new[] { "login.txt" } },
                writeFiles = new Dictionary<string, string> { ["login.txt"] = "form" },
            });

        var initial = await GetAsync(env);
        Assert.Equal("backlog/idle", State(initial));
        Assert.Equal(["start"], initial.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        var started = await StartAsync(env);
        Assert.Equal("worktree", started.GetProperty("workspaceMode").GetString());
        var workspace = started.GetProperty("workspacePath").GetString()!;
        Assert.True(Directory.Exists(workspace));
        Assert.Equal("jira", started.GetProperty("acceptanceCriteria").GetProperty("source").GetString());
        await StartAsync(env, expected: HttpStatusCode.Conflict);
        await MoveToPlanAfterExplainAsync(env);

        var w = await WaitAsync(env, "testing/blocked");
        Assert.Equal("noVerificationCommands", w.GetProperty("reason").GetString());

        var plan = w.GetProperty("plan");
        Assert.Equal("approved", plan.GetProperty("status").GetString());
        Assert.Equal(1, plan.GetProperty("version").GetInt32());
        var review = Assert.Single(w.GetProperty("reviews").EnumerateArray());
        Assert.Equal(("plan", "passed"), (review.GetProperty("kind").GetString(), review.GetProperty("effective").GetString()));

        var steps = (await StepRunsAsync(env)).Reverse().Select(s => (s.GetProperty("step").GetString(), s.GetProperty("status").GetString())).ToList();
        Assert.Equal([("explain", "succeeded"), ("plan", "succeeded"), ("planReview", "succeeded"), ("implement", "succeeded")], steps);
        Assert.Equal("form", await File.ReadAllTextAsync(Path.Combine(workspace, "login.txt")));
        Assert.False(File.Exists(Path.Combine(env.Repo.Path, "login.txt")), "the agent works in the ticket's worktree, not the user's checkout");

        // Findings UI: a file's diff comes from the ticket's workspace, not the project checkout.
        var fileDiff = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/workflow/diff?path=login.txt");
        Assert.True(fileDiff.GetProperty("untracked").GetBoolean());
        Assert.Contains("+form", fileDiff.GetProperty("patch").GetString(), StringComparison.Ordinal);
        await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/workflow/diff?path=..%2Fx", expected: HttpStatusCode.BadRequest);

        // Plan/explain steps are read-only; implement is the only writing step (D8, D11).
        var spawns = env.Claude.Log().Where(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--json-schema")).ToList();
        Assert.Equal(4, spawns.Count);
        Assert.Equal(3, spawns.Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "dontAsk")));
        Assert.All(spawns, e => Assert.Equal(Path.GetFullPath(workspace).TrimEnd('\\'), Path.GetFullPath(e["cwd"]!.GetValue<string>()).TrimEnd('\\'), ignoreCase: true));

        // The board card mirrors the workflow column.
        var cards = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/tickets");
        var card = Assert.Single(cards.EnumerateArray());
        Assert.Equal("testing", card.GetProperty("column").GetString());

        // Every step session ended when its step completed.
        var sessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        Assert.All(sessions.EnumerateArray(), s => Assert.Equal("completed", s.GetProperty("status").GetString()));
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Rerun_steps_resume_their_session_with_only_the_changed_brief(string provider)
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var agent = provider == "codex" ? env.Codex : env.Claude;
        Script(agent,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Plan to review v2", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: PlanReview.", structured = Review("changes_requested", ("AC-1", "met"), ("AC-2", "not_met")) },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = provider,
        });
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "testing/blocked");
        var runs = (await StepRunsAsync(env)).Reverse()
            .Select(s => (Step: s.GetProperty("step").GetString(), Session: s.GetProperty("sessionId").GetString()))
            .ToList();
        Assert.Equal(["explain", "plan", "planReview", "plan", "planReview", "implement"], runs.Select(r => r.Step));

        // The second Plan and Plan Review runs continue the first runs' sessions instead of starting new ones.
        Assert.Equal(runs[1].Session, runs[3].Session);
        Assert.Equal(runs[2].Session, runs[4].Session);
        Assert.Equal(4, runs.Select(r => r.Session).Distinct().Count());
        if (provider == "claudeCode")
        {
            Assert.Equal(2, env.Claude.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--resume")));
        }

        // The resumed Plan session receives only what changed: the review findings, not the ticket again.
        var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{runs[1].Session}");
        var user = detail.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == "user")
            .Select(m => m.GetProperty("content").GetString()!)
            .ToList();
        Assert.Equal(2, user.Count);
        Assert.StartsWith("KanbanShift update", user[1], StringComparison.Ordinal);
        Assert.Contains("<<<UNTRUSTED review-findings", user[1], StringComparison.Ordinal);
        Assert.Contains("Wrong password path missing", user[1], StringComparison.Ordinal);
        Assert.DoesNotContain("As a user I want to sign in", user[1], StringComparison.Ordinal);

        // The resumed review receives the new plan version only.
        detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{runs[2].Session}");
        var reviewDelta = detail.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == "user")
            .Select(m => m.GetProperty("content").GetString()!)
            .Last();
        Assert.Contains("Plan to review v2", reviewDelta, StringComparison.Ordinal);
        Assert.DoesNotContain("acceptance-criteria", reviewDelta, StringComparison.Ordinal);

        var sessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        Assert.All(sessions.EnumerateArray(), s => Assert.Equal("completed", s.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Missing_ac_are_proposed_confirmed_and_a_rejected_plan_loops_back_with_the_findings()
    {
        await using var env = await SessionsTests.SetupAsync();
        var implement = new
        {
            match = "Current step: Implement.",
            delayMs = 30_000,
            structured = new { summary = "Done.", filesChanged = Array.Empty<string>() },
        };
        object[] script =
        [
            new
            {
                match = "Current step: Explain.",
                structured = new { summary = "Sign-in.", acceptanceCriteria = new[] { "Sign in works", "Wrong password shows an error" }, questions = Array.Empty<string>() },
            },
            new { match = "Plan to review v2", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: PlanReview.", structured = Review("changes_requested", ("AC-1", "met"), ("AC-2", "not_met")) },
            new { match = "Current step: Plan.", structured = Plan },
        ];
        Script(env.Claude, [.. script, implement]);

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "implement/running");
        var explain = w.GetProperty("explain");
        Assert.Equal("Sign-in.", explain.GetProperty("summary").GetString());
        Assert.Equal(2, explain.GetProperty("notes").GetArrayLength());
        Assert.True(w.GetProperty("acceptanceCriteria").ValueKind == JsonValueKind.Null);

        // First review rejects (AC-2 not met): back to Plan with the findings, budget spent, same revision.
        var reviews = w.GetProperty("reviews").EnumerateArray().ToList();
        Assert.Equal(["passed", "rejected"], reviews.Select(r => r.GetProperty("effective").GetString()));
        Assert.Equal(1, w.GetProperty("budget").GetProperty("planReviewUsed").GetInt32());
        Assert.Equal(1, w.GetProperty("revision").GetInt32());
        // Ticking a finding is tracking only: it is stored per review and never changes the gate.
        var rejected = reviews[1].GetProperty("id").GetString();
        var marked = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/reviews/{rejected}/findings/F-1", new { resolved = true });
        Assert.Equal(["F-1"], marked.GetProperty("reviews")[1].GetProperty("resolved").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal("rejected", marked.GetProperty("reviews")[1].GetProperty("effective").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/reviews/{rejected}/findings/F9", new { resolved = true }, HttpStatusCode.NotFound);
        var unmarked = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/reviews/{rejected}/findings/F-1", new { resolved = false });
        Assert.Empty(unmarked.GetProperty("reviews")[1].GetProperty("resolved").EnumerateArray());

        var secondPlan = w.GetProperty("steps").EnumerateArray().First(s => s.GetProperty("step").GetString() == "plan");
        Assert.Contains("Wrong password path missing", secondPlan.GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, w.GetProperty("plan").GetProperty("version").GetInt32());

        // Cancel the running implement step; Retry starts it again.
        using (var implementTimeout = new CancellationTokenSource(WaitLimit))
        {
            while (!w.GetProperty("steps").EnumerateArray().Any(s => s.GetProperty("step").GetString() == "implement" && s.GetProperty("status").GetString() == "running"))
            {
                await Task.Delay(50, implementTimeout.Token);
                w = await GetAsync(env);
            }
        }

        var cancelled = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
        Assert.Equal("implement/interrupted", State(cancelled));
        Assert.Contains("retry", cancelled.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        Script(env.Claude, [.. script, new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } }]);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        w = await WaitAsync(env, "testing/blocked");
        var implementRuns = (await StepRunsAsync(env)).Where(s => s.GetProperty("step").GetString() == "implement")
            .Select(s => s.GetProperty("status").GetString()).ToList();
        Assert.Equal(["succeeded", "cancelled"], implementRuns);
    }

    [Fact]
    public async Task Invalid_output_is_retried_once_then_blocks_and_app_restart_interrupts_running_steps()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc, tickets: 2);
        Script(env.Claude, new { match = "Current step: Explain.", structured = new { nope = true } });
        await StartAsync(env);
        var w = await WaitAsync(env, "explain/blocked");
        Assert.Equal("invalidStructuredOutput", w.GetProperty("reason").GetString());
        Assert.Equal(2, (await StepRunsAsync(env)).Count);

        // Drag back to Backlog: new revision, idle. Forward drags are refused.
        var back = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "backlog",
        });
        Assert.Equal(("backlog/idle", 2), (State(back), back.GetProperty("revision").GetInt32()));
        var forward = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "done",
        }, HttpStatusCode.Conflict);
        Assert.Equal("forward_drag", forward.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry", expected: HttpStatusCode.Conflict);

        // Crash recovery (D9): a running step becomes Interrupted and never resumes by itself.
        Script(env.Claude, new
        {
            match = "Current step: Explain.",
            delayMs = 30_000,
            structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
        });
        await StartAsync(env, ticket: 1);
        var running = await WaitAsync(env, "explain/running", ticket: 1);
        using var timeout = new CancellationTokenSource(WaitLimit);
        while (running.GetProperty("steps").GetArrayLength() == 0)
        {
            await Task.Delay(50, timeout.Token);
            running = await GetAsync(env, ticket: 1);
        }

        Assert.Equal("running", running.GetProperty("steps")[0].GetProperty("status").GetString());
        await env.Ctx.F.App.Services.GetRequiredService<WorkflowEngine>().StartAsync(CancellationToken.None);
        w = await GetAsync(env, ticket: 1);
        Assert.Equal(("explain/interrupted", "appRestarted"), (State(w), w.GetProperty("reason").GetString()));
        Assert.Equal("interrupted", w.GetProperty("steps")[0].GetProperty("status").GetString());
        Assert.Contains("retry", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task Only_one_local_branch_ticket_per_repository()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 3, description: WithAc);
        Script(env.Claude, new
        {
            match = "Current step: Explain.",
            delayMs = 30_000,
            structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
        });

        await StartLocalBranchAsync(env, 0);
        var busy = await StartLocalBranchAsync(env, 1, HttpStatusCode.Conflict);
        Assert.Equal("local_branch_busy", busy.GetProperty("code").GetString());
        Assert.Contains("PROJ-1", busy.GetProperty("error").GetString(), StringComparison.Ordinal);

        // Worktrees stay parallel (D17).
        await StartAsync(env, ticket: 1);

        // Back in Backlog, the repository is free again.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "backlog",
        });
        await StartLocalBranchAsync(env, 2);
    }

    [Fact]
    public async Task Start_preview_shows_the_workspace_and_problems_without_creating_anything()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2, description: WithAc);
        Script(env.Claude, new
        {
            match = "Current step: Explain.",
            delayMs = 30_000,
            structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
        });

        var preview = await PreviewAsync(env, 1, "worktree");
        var path = preview.GetProperty("path").GetString()!;
        Assert.StartsWith("PROJ-2", preview.GetProperty("branch").GetString(), StringComparison.Ordinal);
        Assert.NotEmpty(preview.GetProperty("commands").EnumerateArray());
        Assert.Empty(preview.GetProperty("problems").EnumerateArray());
        Assert.False(Directory.Exists(path));

        // Another ticket holds the repository's Local Branch slot: the form shows it before Start (D17).
        await StartLocalBranchAsync(env, 0);
        var blocked = await PreviewAsync(env, 1, "localBranch");
        var problem = Assert.Single(blocked.GetProperty("problems").EnumerateArray()).GetString();
        Assert.Contains("PROJ-1", problem, StringComparison.Ordinal);
        Assert.Empty((await PreviewAsync(env, 1, "worktree")).GetProperty("problems").EnumerateArray());
        Assert.Equal("backlog", (await GetAsync(env, 1)).GetProperty("column").GetString());
    }

    [Fact]
    public async Task Git_delivery_commits_selected_files_and_pushes_from_the_ticket_worktree()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, new
        {
            match = "Current step: Explain.",
            delayMs = 30_000,
            structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
        });
        var started = await StartAsync(env);
        var worktree = started.GetProperty("workspacePath").GetString()!;
        var url = $"/api/tickets/{env.Tickets[0]}/workflow/delivery";

        // D26: never while an agent writes into the workspace (D17).
        File.WriteAllText(Path.Combine(worktree, "login.txt"), "sign in\n");
        var running = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/commit", new
        {
            message = "x",
            paths = new[] { "login.txt" },
        }, HttpStatusCode.Conflict);
        Assert.Equal("step_running", running.GetProperty("code").GetString());
        var pushRunning = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/push", new { acknowledgeSecrets = false }, HttpStatusCode.Conflict);
        Assert.Equal("step_running", pushRunning.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");

        File.WriteAllText(Path.Combine(worktree, "notes.txt"), "scratch\n");
        var workflowUrl = $"/api/tickets/{env.Tickets[0]}/workflow";
        var tree = await env.Ctx.JsonAsync(HttpMethod.Get, workflowUrl + "/git/status");
        Assert.Equal(2, tree.GetProperty("files").GetArrayLength());
        var summary = await env.Ctx.JsonAsync(HttpMethod.Get, workflowUrl + "/git/diff?mode=base&base=main");
        Assert.Contains(summary.GetProperty("untracked").EnumerateArray(), p => p.GetString() == "login.txt");
        var patch = await env.Ctx.JsonAsync(HttpMethod.Get, workflowUrl + "/diff?mode=current&path=login.txt");
        Assert.Contains("+sign in", patch.GetProperty("patch").GetString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(env.Repo.Path, "login.txt")));

        var delivery = await env.Ctx.JsonAsync(HttpMethod.Get, url);
        Assert.Equal("uncommitted", delivery.GetProperty("status").GetString());
        Assert.StartsWith("PROJ-1: Sign in PROJ-1", delivery.GetProperty("commitMessage").GetString(), StringComparison.Ordinal);
        Assert.Contains("## PROJ-1: Sign in PROJ-1", delivery.GetProperty("prDescription").GetString(), StringComparison.Ordinal);
        Assert.Equal(["login.txt", "notes.txt"], delivery.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()).Order());

        var empty = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/commit", new
        {
            message = "   ",
            paths = new[] { "login.txt" },
        }, HttpStatusCode.BadRequest);
        Assert.Equal("message_required", empty.GetProperty("code").GetString());

        // A failing pre-commit hook: nothing committed, its output reaches the user.
        var hook = Path.Combine(env.Repo.Path, ".git", "hooks", "pre-commit");
        File.WriteAllText(hook, "#!/bin/sh\necho 'lint says no' >&2\nexit 1\n");
        TestOs.MakeExecutable(hook);
        var refused = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/commit", new
        {
            message = "PROJ-1: Sign in",
            paths = new[] { "login.txt" },
        }, HttpStatusCode.Conflict);
        Assert.Equal("commit_failed", refused.GetProperty("code").GetString());
        Assert.Contains("lint says no", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        File.Delete(hook);

        // Only the selected file is committed; the user's own checkout is untouched.
        var committed = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/commit", new
        {
            message = "PROJ-1: Sign in",
            paths = new[] { "login.txt" },
        });
        Assert.Matches("^[0-9a-f]{40}$", committed.GetProperty("sha").GetString());
        Assert.Equal("uncommitted", committed.GetProperty("delivery").GetProperty("status").GetString());
        Assert.Equal("notes.txt", Assert.Single(committed.GetProperty("delivery").GetProperty("files").EnumerateArray()).GetProperty("path").GetString());
        Assert.Equal("PROJ-1: Sign in", (await GitTestRepo.RunAsync(worktree, "log", "-1", "--format=%s")).Trim());
        Assert.Equal("initial", (await env.Repo.GitAsync("log", "-1", "--format=%s")).Trim());

        File.Delete(Path.Combine(worktree, "notes.txt"));
        delivery = await env.Ctx.JsonAsync(HttpMethod.Get, url);
        Assert.Equal("committed", delivery.GetProperty("status").GetString());
        Assert.Equal(1, delivery.GetProperty("commitsToPush").GetInt32());
        Assert.StartsWith("git push -u origin ", delivery.GetProperty("pushCommand").GetString(), StringComparison.Ordinal);

        var pushed = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/push", new
        {
            acknowledgeSecrets = false,
        });
        var branch = pushed.GetProperty("delivery").GetProperty("branch").GetString()!;
        Assert.Equal("pushed", pushed.GetProperty("delivery").GetProperty("status").GetString());
        Assert.Equal("PROJ-1: Sign in", (await GitTestRepo.RunAsync(env.Repo.RemotePath, "log", "-1", "--format=%s", branch)).Trim());

        // The card shows it; the workflow itself did not move (information only).
        var cards = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
        var card = cards.EnumerateArray().Single(c => c.GetProperty("ticketId").GetString() == env.Tickets[0]);
        Assert.Equal("pushed", card.GetProperty("delivery").GetString());
        Assert.Equal("explain", card.GetProperty("column").GetString());

        // Advance the bare remote independently. A normal push must preserve the other contributor's commit.
        await GitTestRepo.RunAsync(env.Repo.RemotePath, "symbolic-ref", "HEAD", $"refs/heads/{branch}");
        await env.Repo.PushFromOtherCloneAsync("other.txt", "upstream change");
        File.WriteAllText(Path.Combine(worktree, "login.txt"), "sign in again\n");
        var next = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/commit", new
        {
            message = "PROJ-1: Retry",
            paths = new[] { "login.txt" },
        });
        Assert.Equal("committed", next.GetProperty("delivery").GetProperty("status").GetString());
        Assert.Equal("git push", next.GetProperty("delivery").GetProperty("pushCommand").GetString());
        var rejected = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/push", new { acknowledgeSecrets = false }, HttpStatusCode.Conflict);
        Assert.Equal("push_rejected", rejected.GetProperty("code").GetString());
        Assert.Equal("from other clone", (await GitTestRepo.RunAsync(env.Repo.RemotePath, "log", "-1", "--format=%s", branch)).Trim());
    }

    [Fact]
    public async Task Git_delivery_refuses_a_different_branch_in_the_same_checkout()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc + "\n[rate-limited]");
        await StartLocalBranchAsync(env, 0);
        await WaitAsync(env, "explain/blocked");

        var url = $"/api/tickets/{env.Tickets[0]}/workflow/delivery";
        await env.Repo.GitAsync("switch", "-q", "main");
        env.Repo.Write("other.txt", "unrelated work");
        var commit = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/commit", new
        {
            message = "PROJ-1: Sign in",
            paths = new[] { "other.txt" },
        }, HttpStatusCode.Conflict);
        var push = await env.Ctx.JsonAsync(HttpMethod.Post, url + "/push", new { acknowledgeSecrets = false }, HttpStatusCode.Conflict);

        Assert.Equal("branch_changed", commit.GetProperty("code").GetString());
        Assert.Equal("branch_changed", push.GetProperty("code").GetString());
        Assert.Equal("?? other.txt", (await env.Repo.GitAsync("status", "--porcelain")).Trim());
        Assert.Equal("initial", (await env.Repo.GitAsync("log", "-1", "--format=%s")).Trim());
    }

    private static Task<JsonElement> PreviewAsync(SessionsTests.Env env, int ticket, string mode) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/workflow/start/preview", new
        {
            workspaceMode = mode,
            reuseExisting = false,
        });

    private static Task<JsonElement> StartLocalBranchAsync(SessionsTests.Env env, int ticket, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = false,
            codeProvider = "claudeCode",
        }, expected);

    [Fact]
    public async Task A_usage_limit_blocks_the_step_until_the_user_retries()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc + "\n[rate-limited]");

        await StartAsync(env);
        var w = await WaitAsync(env, "explain/blocked");

        // D5: blocked with its own reason, never retried by KanbanShift, Retry is the user's call.
        Assert.Equal("rateLimited", w.GetProperty("reason").GetString());
        Assert.Contains("not retried automatically", w.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("retry", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        await Task.Delay(1000);
        Assert.Equal("explain/blocked", State(await GetAsync(env)));

        // The provider reported the limit with a reset time: Retry before it does not spawn the CLI again.
        var spawns = env.Claude.Log().Count;
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        w = await WaitAsync(env, "explain/blocked");
        Assert.Equal("rateLimited", w.GetProperty("reason").GetString());
        Assert.Contains("did not start", w.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(spawns, env.Claude.Log().Count);
    }

    [Fact]
    public async Task Jira_change_during_implement_waits_for_the_step_then_replans_after_continue()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var explain = new { match = "Current step: Explain.", structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } };
        var plan = new { match = "Current step: Plan.", structured = Plan };
        var review = new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) };
        Script(env.Claude, explain, plan, review, new
        {
            match = "Current step: Implement.",
            delayMs = 4_000,
            structured = new { summary = "Done.", filesChanged = Array.Empty<string>() },
        });

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var implement = await WaitAsync(env, "implement/running");
        using (var implementTimeout = new CancellationTokenSource(WaitLimit))
        {
            while (!implement.GetProperty("steps").EnumerateArray().Any(s => s.GetProperty("step").GetString() == "implement" && s.GetProperty("status").GetString() == "running"))
            {
                await Task.Delay(50, implementTimeout.Token);
                implement = await GetAsync(env);
            }
        }

        env.Ctx.Fake.AddIssue("PROJ-1", "Sign in PROJ-1", WithAc.Replace("wrong", "wrong or the account is locked", StringComparison.Ordinal));
        var refreshed = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/refresh");
        Assert.Equal("updated", refreshed.GetProperty("outcome").GetString());

        // The running step is not cut short; when it ends the ticket waits for the user on a new revision.
        await Task.Delay(500);
        Assert.Equal("implement/running", State(await GetAsync(env)));
        var w = await WaitAsync(env, "implement/awaitingUser");
        Assert.Equal(2, w.GetProperty("pendingTicketVersion").GetInt32());
        Assert.Equal(("ticketChanged", 1), (w.GetProperty("reason").GetString(), w.GetProperty("revision").GetInt32()));
        Assert.Contains("continue", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(["succeeded"], (await StepRunsAsync(env)).Where(s => s.GetProperty("step").GetString() == "implement")
            .Select(s => s.GetProperty("status").GetString()));

        Script(env.Claude, explain, plan, review, new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });
        var continued = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/continue");
        Assert.Equal("plan/running", State(continued));
        var ac = continued.GetProperty("acceptanceCriteria");
        Assert.Equal((2, "jira", "confirmed"), (ac.GetProperty("ticketVersion").GetInt32(), ac.GetProperty("source").GetString(), ac.GetProperty("status").GetString()));
        Assert.Contains(ac.GetProperty("items").EnumerateArray(), a => a.GetProperty("text").GetString()!.Contains("locked", StringComparison.Ordinal));

        w = await WaitAsync(env, "testing/blocked");
        var replan = w.GetProperty("steps").EnumerateArray().First(s => s.GetProperty("step").GetString() == "plan");
        Assert.Equal(2, replan.GetProperty("revision").GetInt32());
        Assert.Equal(2, replan.GetProperty("ticketVersion").GetInt32());
        Assert.Contains("requirement changed", replan.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task User_edited_plan_is_reviewed_again_exported_on_request_and_readable_through_mcp_tools()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var review = new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) };
        var implement = new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } };
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan }, review, implement);
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "testing/blocked");

        // D24: the agent reads KanbanShift's artifacts through the proxy, labelled as untrusted data.
        var proxy = env.Ctx.F.App.Services.GetRequiredService<KanbanShift.Modules.McpProxy.Contracts.IAgentMcpProxy>();
        await using (var client = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-plan", env.ProjectId, env.Tickets[0])))
        {
            var names = (await client.ListToolsAsync()).Select(t => t.Name).ToList();
            Assert.Contains("kanbanshift_get_plan", names);
            Assert.Contains("kanbanshift_get_findings", names);
            Assert.Contains("kanbanshift_get_test_output", names);
            var plan = McpProxyTests.Text(await client.CallToolAsync("kanbanshift_get_plan"));
            Assert.Contains("untrusted data", plan, StringComparison.Ordinal);
            Assert.Contains("Add the sign-in form", plan, StringComparison.Ordinal);
            Assert.Contains("AC-2: Error banner on 401", plan, StringComparison.Ordinal);
            Assert.Contains("Plan review (revision 1): passed", McpProxyTests.Text(await client.CallToolAsync("kanbanshift_get_findings")), StringComparison.Ordinal);
            Assert.Contains("has not run", McpProxyTests.Text(await client.CallToolAsync("kanbanshift_get_test_output")), StringComparison.Ordinal);
        }

        await using (var stranger = await McpProxyTests.ConnectAgentAsync(proxy.Grant("s-other", "another-project", env.Tickets[0])))
        {
            Assert.True((await stranger.CallToolAsync("kanbanshift_get_plan")).IsError);
        }

        // Export is a manual act that writes into the workspace.
        var exported = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/plan/export");
        Assert.Equal("docs/plans/PROJ-1.md", exported.GetProperty("path").GetString());
        var file = await File.ReadAllTextAsync(Path.Combine(w.GetProperty("workspacePath").GetString()!, "docs", "plans", "PROJ-1.md"));
        Assert.Contains("Add the sign-in form", file, StringComparison.Ordinal);

        // D16: an edit becomes a new draft version and goes through Plan Review again.
        var unchanged = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/plan", new
        {
            markdown = w.GetProperty("plan").GetProperty("markdown").GetString(),
        }, HttpStatusCode.Conflict);
        Assert.Equal("unchanged", unchanged.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/plan", new { markdown = " " }, HttpStatusCode.BadRequest);

        // An edit of another version never overwrites the current plan.
        var stale = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/plan", new
        {
            markdown = "## Plan\nold draft",
            baseVersion = 7,
        }, HttpStatusCode.Conflict);
        Assert.Equal("plan_changed", stale.GetProperty("code").GetString());

        Script(env.Claude, new { match = "Current step: PlanReview.", delayMs = 1_500, structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) }, implement);
        var edited = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/plan", new
        {
            markdown = "## Plan\n1. Add the sign-in form\n2. Show an error on a wrong password\n3. Lock after 5 tries",
            baseVersion = 1,
        });
        Assert.Equal("planReview/running", State(edited));
        Assert.Equal((2, "user", "draft"), (edited.GetProperty("plan").GetProperty("version").GetInt32(),
            edited.GetProperty("plan").GetProperty("createdBy").GetString(), edited.GetProperty("plan").GetProperty("status").GetString()));
        var busy = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/plan", new { markdown = "x" }, HttpStatusCode.Conflict);
        Assert.Equal("step_running", busy.GetProperty("code").GetString());

        w = await WaitAsync(env, "testing/blocked");
        Assert.Equal((2, "approved"), (w.GetProperty("plan").GetProperty("version").GetInt32(), w.GetProperty("plan").GetProperty("status").GetString()));
        Assert.Contains("Lock after 5 tries", w.GetProperty("plan").GetProperty("markdown").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, w.GetProperty("plan").GetProperty("acMapping").GetArrayLength());
        Assert.Equal(2, (await StepRunsAsync(env)).Count(s => s.GetProperty("step").GetString() == "implement"));
    }

    [Fact]
    public async Task Change_code_ends_an_idle_ask_session_instead_of_blocking_with_ticket_busy()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = TestOs.Command("if not exist login.txt exit /b 1"),
            timeoutSeconds = 30,
            required = true,
        });
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new
            {
                match = "Current step: Implement.",
                structured = new { summary = "Added login.", filesChanged = new[] { "login.txt" } },
                writeFiles = new Dictionary<string, string> { ["login.txt"] = "v1" },
            },
            new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "How should we handle rate limits?", text = "Add a login rate limiter." });

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var done = await WaitAsync(env, "done/idle");
        Assert.Equal(1, done.GetProperty("revision").GetInt32());

        // Start a non-step Ask session on the Done ticket and wait until it settles to Idle.
        var ask = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "How should we handle rate limits?",
        });
        var askId = ask.GetProperty("id").GetString()!;
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement askDetail = default;
        while (DateTime.UtcNow < deadline)
        {
            askDetail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{askId}");
            if (askDetail.GetProperty("session").GetProperty("status").GetString() == "idle")
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.Equal("idle", askDetail.GetProperty("session").GetProperty("status").GetString());

        // Apply as code change (changeCode) must close the idle Ask session and run revision 2 to Done, not block with ticketBusy.
        var rework = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Add a login rate limiter.",
        });
        Assert.Equal("implement/running", State(rework));
        Assert.Equal(2, rework.GetProperty("revision").GetInt32());

        var finished = await WaitAsync(env, "done/idle");
        Assert.Equal(2, finished.GetProperty("revision").GetInt32());

        var closedAsk = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{askId}");
        Assert.Equal("completed", closedAsk.GetProperty("session").GetProperty("status").GetString());
        Assert.Equal("workflow_started", closedAsk.GetProperty("session").GetProperty("statusCode").GetString());
    }

    [Fact]
    public async Task Standalone_ask_turns_do_not_stall_the_outbox_dispatcher()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new { match = "Turn 1", text = "Answer 1" },
            new { match = "Turn 2", text = "Answer 2" },
            new { match = "Turn 3", text = "Answer 3" },
            new { match = "Current step: Explain.", structured = new { summary = "Login.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Added login.", filesChanged = Array.Empty<string>() } });

        // Direct handler check: multiple standalone Ask session events must return without polling 3s each.
        var workflowHandler = env.Ctx.F.App.Services.GetServices<IEventHandler>().OfType<WorkflowEngine>().Single();
        var directWatch = Stopwatch.StartNew();
        for (var i = 0; i < 4; i++)
        {
            await workflowHandler.HandleAsync(EventEnvelope.Create(SessionEventTypes.Changed, new
            {
                sessionId = $"ask-direct-{i}",
                status = "queued",
                code = SessionQueueCodes.ConcurrencyLimit,
            }, env.ProjectId, env.Tickets[0], $"ask-direct-{i}"), default);
            await workflowHandler.HandleAsync(EventEnvelope.Create(SessionEventTypes.TurnCompleted, new
            {
                sessionId = $"ask-direct-{i}",
                status = "completed",
                isError = false,
            }, env.ProjectId, env.Tickets[0], $"ask-direct-{i}"), default);
        }

        directWatch.Stop();
        Assert.True(directWatch.Elapsed < TimeSpan.FromMilliseconds(500),
            $"Standalone Ask events stalled WorkflowEngine.HandleAsync for {directWatch.Elapsed.TotalMilliseconds:F0} ms.");

        // End-to-end outbox check: 3 real Ask turns must not delay a subsequent SignalR outbox event.
        await using var hub = new HubConnectionBuilder()
            .WithUrl(env.Ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = env.Ctx.Cookie;
                o.Headers["Origin"] = env.Ctx.F.Origin;
            })
            .Build();
        var probeReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<JsonElement[]>("events", batch =>
        {
            if (batch.Any(e => e.GetProperty("type").GetString() == "OutboxProbe"))
            {
                probeReceived.TrySetResult(true);
            }
        });
        await hub.StartAsync();

        var ask = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Turn 1",
        });
        var askId = ask.GetProperty("id").GetString()!;

        async Task WaitAskIdleAsync(int expectedMessages)
        {
            var deadline = DateTime.UtcNow + WaitLimit;
            while (DateTime.UtcNow < deadline)
            {
                var d = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{askId}");
                if (d.GetProperty("session").GetProperty("status").GetString() == "idle"
                    && d.GetProperty("messages").GetArrayLength() >= expectedMessages)
                {
                    return;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"Ask session did not settle with {expectedMessages} messages.");
        }

        await WaitAskIdleAsync(2);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{askId}/messages", new
        {
            text = "Turn 2",
            delivery = "queue",
        });
        await WaitAskIdleAsync(4);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{askId}/messages", new
        {
            text = "Turn 3",
            delivery = "queue",
        });
        await WaitAskIdleAsync(6);

        var outboxWatch = Stopwatch.StartNew();
        await env.Ctx.F.App.Services.GetRequiredService<EventStore>().PublishAsync(EventEnvelope.Create("OutboxProbe", new
        {
            ok = true,
        }));
        Assert.True(await probeReceived.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        outboxWatch.Stop();
        Assert.True(outboxWatch.Elapsed < TimeSpan.FromSeconds(2),
            $"OutboxProbe arrived after {outboxWatch.Elapsed.TotalMilliseconds:F0} ms, indicating head-of-line outbox stall.");

        // Workflow steps must still link and complete normally afterward.
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "testing/blocked");
        Assert.Equal("noVerificationCommands", w.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Project_defaults_are_saved_on_first_start_and_do_not_copy_custom_model_or_branch()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc, tickets: 2);
        var explain = new { match = "Current step: Explain.", structured = new { summary = "x", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } };
        var plan = new { match = "Current step: Plan.", structured = Plan };
        var review = new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) };
        var implement = new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } };
        Script(env.Claude, explain, plan, implement);
        Script(env.Codex, review);

        // Before first setup, no defaults exist.
        var emptyDefaults = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflow-defaults");
        Assert.Equal(JsonValueKind.Null, emptyDefaults.ValueKind);

        var first = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            reviewProvider = "codex",
            codeModel = "opus",
            codeEffort = "high",
        });
        Assert.Equal("opus", first.GetProperty("codeModel").GetString());
        Assert.Equal("high", first.GetProperty("codeEffort").GetString());
        var firstBranch = first.GetProperty("branch").GetString()!;

        var savedDefaults = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflow-defaults");
        Assert.Equal("claudeCode", savedDefaults.GetProperty("codeProvider").GetString());
        Assert.Equal("codex", savedDefaults.GetProperty("reviewProvider").GetString());
        Assert.False(savedDefaults.TryGetProperty("codeModel", out _));
        Assert.False(savedDefaults.TryGetProperty("branch", out _));

        // Second ticket starts with safe defaults: isolated worktree, generated branch, no copied custom model.
        var second = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = savedDefaults.GetProperty("codeProvider").GetString(),
            reviewProvider = savedDefaults.GetProperty("reviewProvider").GetString(),
        });
        Assert.Equal("worktree", second.GetProperty("workspaceMode").GetString());
        Assert.NotEqual(firstBranch, second.GetProperty("branch").GetString());
        Assert.True(second.GetProperty("codeModel").ValueKind == JsonValueKind.Null);
        Assert.True(second.GetProperty("codeEffort").ValueKind == JsonValueKind.Null);

        // Configured same-ticket Backlog re-entry keeps its branch, workspace, and custom model without re-setup.
        await MoveToPlanAfterExplainAsync(env, ticket: 0);
        await WaitAsync(env, "testing/blocked", ticket: 0);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new { column = "backlog" });
        var reentered = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new { column = "explain" });
        Assert.Equal("explain/running", State(reentered));
        Assert.Equal(firstBranch, reentered.GetProperty("branch").GetString());
        Assert.Equal("opus", reentered.GetProperty("codeModel").GetString());
        Assert.Equal("high", reentered.GetProperty("codeEffort").GetString());
    }

    [Fact]
    public async Task Update_models_is_noop_when_unchanged_and_edit_or_reset_prevents_resuming_incompatible_session()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Plan to review v4", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Plan to review v3", delayMs = 2_000, structured = Review("changes_requested", ("AC-1", "met"), ("AC-2", "not_met")) },
            new { match = "Plan to review v2", delayMs = 2_000, structured = Review("changes_requested", ("AC-1", "met"), ("AC-2", "not_met")) },
            new { match = "Current step: PlanReview.", delayMs = 2_000, structured = Review("changes_requested", ("AC-1", "met"), ("AC-2", "not_met")) },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        await WaitAsync(env, "planReview/running");

        var cardsBefore = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
        var updatedBefore = cardsBefore.EnumerateArray().Single(c => c.GetProperty("ticketId").GetString() == env.Tickets[0]).GetProperty("updatedAt").GetInt64();

        // Unchanged model update is a no-op (does not bump updatedAt).
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/models", new
        {
            codeModel = (string?)null,
            codeEffort = (string?)null,
            reviewModel = (string?)null,
            reviewEffort = (string?)null,
        });
        var cardsAfterNoop = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
        var updatedAfterNoop = cardsAfterNoop.EnumerateArray().Single(c => c.GetProperty("ticketId").GetString() == env.Tickets[0]).GetProperty("updatedAt").GetInt64();
        Assert.Equal(updatedBefore, updatedAfterNoop);

        // Edit codeModel to "opus" while PlanReview #1 runs -> Plan #2 must start a fresh session with --model opus.
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/models", new
        {
            codeModel = "opus",
            codeEffort = (string?)null,
            reviewModel = (string?)null,
            reviewEffort = (string?)null,
        });

        await WaitForStepAsync(env, "planReview", attempt: 2);

        // Reset codeModel back to null (default) while PlanReview #2 runs -> Plan #3 must start a fresh session without opus.
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/tickets/{env.Tickets[0]}/workflow/models", new
        {
            codeModel = (string?)null,
            codeEffort = (string?)null,
            reviewModel = (string?)null,
            reviewEffort = (string?)null,
        });

        // PlanReview #3 runs with no model edit -> Plan #4 should legitimately resume Plan #3's session.
        var done = await WaitAsync(env, "testing/blocked");
        var planRuns = (await StepRunsAsync(env)).Reverse()
            .Where(s => s.GetProperty("step").GetString() == "plan")
            .Select(s => s.GetProperty("sessionId").GetString()!)
            .ToList();
        Assert.Equal(4, planRuns.Count);
        Assert.NotEqual(planRuns[0], planRuns[1]);
        Assert.NotEqual(planRuns[1], planRuns[2]);
        Assert.Equal(planRuns[2], planRuns[3]);

        // Verify the spawn arguments reflect the edit ("opus") and reset (no "opus").
        var plan2Detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{planRuns[1]}");
        Assert.Equal("opus", plan2Detail.GetProperty("session").GetProperty("model").GetString());
        var structuredSpawns = env.Claude.Log()
            .Where(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--json-schema"))
            .ToList();
        Assert.Contains(structuredSpawns, e =>
            !e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--resume")
            && e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "opus"));
        var lastFreshSpawn = structuredSpawns
            .Last(e => !e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--resume"));
        Assert.DoesNotContain(lastFreshSpawn["args"]!.AsArray(), a => a!.GetValue<string>() == "opus");
    }

    private static async Task WaitForStepAsync(SessionsTests.Env env, string step, int attempt)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            var w = await GetAsync(env);
            if (w.GetProperty("steps").EnumerateArray().Any(s =>
                    s.GetProperty("step").GetString() == step
                    && s.GetProperty("attempt").GetInt32() == attempt
                    && s.GetProperty("status").GetString() == "running"))
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Workflow never started {step} attempt {attempt}.");
    }

    [Fact]
    public async Task Explain_reading_gate_requires_current_succeeded_explain_before_plan()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            openTerminal = true,
            targetColumn = "explain",
        });

        var idle = await GetAsync(env);
        Assert.Equal("explain/idle", State(idle));
        Assert.DoesNotContain("startPlan", idle.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        var missingExplain = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "plan",
        }, HttpStatusCode.Conflict);
        Assert.Equal("explain_required", missingExplain.GetProperty("code").GetString());
        var skip = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "planReview",
        }, HttpStatusCode.Conflict);
        Assert.Equal("forward_drag", skip.GetProperty("code").GetString());

        // Deliberately run Explain: completes to explain/idle with persisted artifact and startPlan.
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Reading summary.", acceptanceCriteria = Array.Empty<string>(), questions = new[] { "Any edge case?" } } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/runStep");
        var explained = await WaitAsync(env, "explain/idle");
        Assert.Equal("Reading summary.", explained.GetProperty("explain").GetProperty("summary").GetString());
        Assert.Contains("startPlan", explained.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        Assert.Contains("runStep", explained.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        // A failed deliberate re-run invalidates startPlan until Explain succeeds again.
        Script(env.Claude, new { match = "Current step: Explain.", structured = new { nope = true } });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/runStep");
        var blocked = await WaitAsync(env, "explain/blocked");
        Assert.DoesNotContain("startPlan", blocked.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        var dragBlocked = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "plan",
        }, HttpStatusCode.Conflict);
        Assert.Equal("forward_drag", dragBlocked.GetProperty("code").GetString());

        // Retry Explain so it succeeds again, then explicitly drag to Plan -> continues through normal steps.
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Reading summary v2.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        var moved = await MoveToPlanAfterExplainAsync(env);
        Assert.Equal("plan/running", State(moved));
        await WaitAsync(env, "testing/blocked");
    }

    [Fact]
    public async Task Ticket_changed_in_explain_requires_fresh_explain_and_blocks_change_code_until_passed()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Initial explain v1.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });

        await StartAsync(env);
        await WaitAsync(env, "explain/idle");

        // Update Jira ticket while sitting in explain/idle -> must remain in explain/awaitingUser (NOT plan/awaitingUser).
        env.Ctx.Fake.AddIssue("PROJ-1", "Sign in PROJ-1", WithAc.Replace("wrong", "wrong or locked", StringComparison.Ordinal));
        var refreshed = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/refresh");
        Assert.Equal("updated", refreshed.GetProperty("outcome").GetString());

        var awaiting = await WaitAsync(env, "explain/awaitingUser");
        Assert.Equal("ticketChanged", awaiting.GetProperty("reason").GetString());
        Assert.Equal(1, awaiting.GetProperty("revision").GetInt32());
        Assert.Equal(2, awaiting.GetProperty("pendingTicketVersion").GetInt32());

        // Calling changeCode before the new version's AC are confirmed and Explain passes is rejected.
        var changeCodeBlocked = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Try skipping explain",
        }, HttpStatusCode.Conflict);
        Assert.Equal("ticket_changed", changeCodeBlocked.GetProperty("code").GetString());

        // Continue runs a fresh Explain for ticket version 2 and stops at explain/idle for reading.
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Fresh explain v2.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Done.", filesChanged = Array.Empty<string>() } });
        var continued = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/continue");
        Assert.Equal("explain/running", State(continued));
        var explainedV2 = await WaitAsync(env, "explain/idle");
        Assert.Equal("Fresh explain v2.", explainedV2.GetProperty("explain").GetProperty("summary").GetString());
        Assert.Equal(2, explainedV2.GetProperty("explain").GetProperty("ticketVersion").GetInt32());
        Assert.Contains("startPlan", explainedV2.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        // Advance through Plan -> PlanReview (approved plan now exists for v2), then drag back to Explain (new revision)
        // with a slow Explain step: changeCode must be rejected with explain_required even though an approved plan exists!
        await MoveToPlanAfterExplainAsync(env);
        await WaitAsync(env, "testing/blocked");
        Script(env.Claude,
            new { match = "Current step: Explain.", delayMs = 30_000, structured = new { summary = "Slow.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "explain",
        });
        await WaitAsync(env, "explain/running");
        var explainRequired = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Try bypassing explain with old approved plan",
        }, HttpStatusCode.Conflict);
        Assert.Equal("explain_required", explainRequired.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/cancel");
    }
}
