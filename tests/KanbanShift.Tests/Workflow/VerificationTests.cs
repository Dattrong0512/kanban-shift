using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>M5c (D10): KanbanShift runs the approved verification commands in the ticket's workspace and judges the result.</summary>
public sealed class VerificationTests
{
    private static object Explain => new
    {
        match = "Current step: Explain.",
        structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
    };

    private static object PlanStep => new { match = "Current step: Plan.", structured = Plan };

    private static object PlanReview => new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) };

    private static object Implement => new
    {
        match = "Current step: Implement.",
        structured = new { summary = "Done.", filesChanged = Array.Empty<string>() },
    };

    private static Task<JsonElement> AddCommandAsync(SessionsTests.Env env, string name, string command, int timeout = 600, bool required = true,
        string? cwd = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name,
            command = TestOs.Command(command),
            cwd,
            timeoutSeconds = timeout,
            required,
        }, expected);

    private static Task<JsonElement> ActionAsync(SessionsTests.Env env, string action) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/{action}");

    private static async Task<string?> PollAsync(Func<Task<string?>> read)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        string? value = null;
        while (DateTime.UtcNow < deadline)
        {
            value = await read();
            if (value is not null)
            {
                return value;
            }

            await Task.Delay(150);
        }

        return value;
    }

    private static async Task<JsonElement> WaitForTestAsync(SessionsTests.Env env, string status)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        JsonElement w = default;
        while (DateTime.UtcNow < deadline)
        {
            w = await GetAsync(env);
            var tests = w.GetProperty("tests");
            if (tests.GetArrayLength() > 0 && tests[0].GetProperty("status").GetString() == status)
            {
                return w;
            }

            if (NeedsPlanApproval(w))
            {
                await ApprovePlanAsync(env);
            }

            await Task.Delay(150);
        }

        throw new TimeoutException($"No test result became {status}. Last: {w.GetRawText()}");
    }

    [Fact]
    public async Task A_ticket_can_start_in_implement_and_skip_testing_and_done_says_so()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            Implement,
            new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            targetColumn = "implement",
            skip = true,
        });

        // No verification command is configured, so Testing cannot pass here.
        var blocked = await WaitAsync(env, "testing/blocked");
        Assert.Equal(["explain", "plan", "planReview"], blocked.GetProperty("skippedSteps").EnumerateArray().Select(s => s.GetString()));

        var refused = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "codeReview",
        }, HttpStatusCode.Conflict);
        Assert.Equal("forward_drag", refused.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/drag", new
        {
            column = "codeReview",
            skip = true,
        });

        var done = await WaitAsync(env, "done/idle");
        Assert.Equal(["explain", "plan", "planReview", "testing"], done.GetProperty("skippedSteps").EnumerateArray().Select(s => s.GetString()));
        Assert.DoesNotContain(done.GetProperty("tests").EnumerateArray(), t => t.GetProperty("status").GetString() == "passed");
    }

    [Fact]
    public async Task Failing_required_command_sends_its_output_back_to_implement_and_a_passing_run_moves_to_code_review_and_done()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await AddCommandAsync(env, "check", "if exist login.txt (echo found login) else (echo missing login.txt & exit /b 1)");
        var lint = await AddCommandAsync(env, "lint", "echo lint warnings & exit /b 3", required: false);
        Assert.Equal(("user", "approved", false), (lint.GetProperty("source").GetString(), lint.GetProperty("status").GetString(),
            lint.GetProperty("required").GetBoolean()));
        Script(env.Claude,
            new
            {
                match = "Current step: TestTriage.",
                structured = new { failures = new[] { new { id = "C1", cause = "codeBug", reason = "login.txt is missing." } } },
            },
            Explain,
            PlanStep,
            PlanReview,
            new
            {
                match = "missing login.txt",
                structured = new { summary = "Added the form.", filesChanged = new[] { "login.txt" } },
                writeFiles = new Dictionary<string, string> { ["login.txt"] = "form" },
            },
            Implement,
            new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "done/idle");

        var tests = w.GetProperty("tests").EnumerateArray().ToList();
        Assert.Equal(["passed", "failed"], tests.Select(t => t.GetProperty("status").GetString()));
        var failed = tests[1].GetProperty("commands").EnumerateArray().ToList();
        Assert.Equal([("check", 1), ("lint", 3)], failed.Select(c => (c.GetProperty("name").GetString(), c.GetProperty("exitCode").GetInt32())));
        Assert.Contains("missing login.txt", failed[0].GetProperty("output").GetString(), StringComparison.Ordinal);
        var passed = tests[0].GetProperty("commands").EnumerateArray().ToList();
        Assert.Equal(0, passed[0].GetProperty("exitCode").GetInt32());
        Assert.Contains("found login", passed[0].GetProperty("output").GetString(), StringComparison.Ordinal);
        Assert.Equal(3, passed[1].GetProperty("exitCode").GetInt32());
        Assert.False(passed[1].GetProperty("required").GetBoolean(), "an optional command failing does not fail the run");
        Assert.Equal(tests[0].GetProperty("fingerprintStart").GetString(), tests[0].GetProperty("fingerprintEnd").GetString());

        // The failure output is the feedback for the second Implement run; the loop spent one Testing attempt.
        var implementNotes = (await StepRunsAsync(env)).Where(s => s.GetProperty("step").GetString() == "implement")
            .Select(s => s.GetProperty("note").ValueKind == JsonValueKind.String ? s.GetProperty("note").GetString() : null).ToList();
        Assert.Equal(2, implementNotes.Count);
        Assert.Contains("missing login.txt", implementNotes[0], StringComparison.Ordinal);
        Assert.Equal(1, w.GetProperty("budget").GetProperty("testingUsed").GetInt32());
        var steps = (await StepRunsAsync(env)).Reverse().Select(s => (s.GetProperty("step").GetString(), s.GetProperty("status").GetString())).ToList();
        Assert.Equal(("testing", "rejected"), steps[4]);
        Assert.Equal(("testing", "succeeded"), steps[6]);
        Assert.Equal(("codeReview", "succeeded"), steps[7]);

        // UI guidelines: the board gets every card's workflow summary in one call.
        var cards = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
        var card = Assert.Single(cards.EnumerateArray());
        Assert.Equal(("done", "idle", "passed", "passed", "claudeCode"), (card.GetProperty("column").GetString(), card.GetProperty("substate").GetString(),
            card.GetProperty("lastTest").GetString(), card.GetProperty("lastCodeReview").GetString(), card.GetProperty("codeProvider").GetString()));
        Assert.StartsWith("PROJ-1", card.GetProperty("branch").GetString(), StringComparison.Ordinal);

        // D26: entering Done checks the workspace; the agent's file is not committed for the user.
        var delivery = await PollAsync(async () =>
        {
            var list = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
            var d = list[0].GetProperty("delivery");
            return d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        });
        Assert.Equal("uncommitted", delivery);

        // A commit made in a terminal outside the app changes no workspace file, only Git refs: the card still follows.
        var worktree = w.GetProperty("workspacePath").GetString()!;
        await GitTestRepo.RunAsync(worktree, "add", "login.txt");
        await GitTestRepo.RunAsync(worktree, "commit", "-m", "PROJ-1: sign-in form");
        delivery = await PollAsync(async () =>
        {
            var list = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows");
            var d = list[0].GetProperty("delivery");
            return d.ValueKind == JsonValueKind.String && d.GetString() != "uncommitted" ? d.GetString() : null;
        });
        Assert.Equal("committed", delivery);

        // KanbanShift, not the agent, ran the commands: no agent spawn has them.
        Assert.DoesNotContain(env.Claude.Log(), e => e.ToJsonString().Contains("lint warnings", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Final_review_blocks_on_old_test_evidence_and_manual_edits_after_done_reopen_testing()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await AddCommandAsync(env, "check", "echo ok");
        var review = new
        {
            match = "Current step: CodeReview.",
            delayMs = 3_000,
            structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
        };
        Script(env.Claude, Explain, PlanStep, PlanReview, Implement, review);

        // The verification config changes while the code review runs: the approval does not count (D27).
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        await WaitAsync(env, "codeReview/running");
        await AddCommandAsync(env, "lint", "echo lint");
        var w = await WaitAsync(env, "codeReview/blocked");
        Assert.Equal("testEvidenceStale", w.GetProperty("reason").GetString());
        Assert.Contains("verification commands changed", w.GetProperty("detail").GetString(), StringComparison.Ordinal);
        var stale = w.GetProperty("reviews")[0];
        Assert.Equal(("code", "stale"), (stale.GetProperty("kind").GetString(), stale.GetProperty("effective").GetString()));
        Assert.Contains("runTests", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        // Run tests again → Code Review on the new evidence → Done.
        await ActionAsync(env, "runTests");
        w = await WaitAsync(env, "done/idle");
        Assert.Equal(["passed", "passed"], w.GetProperty("tests").EnumerateArray().Select(t => t.GetProperty("status").GetString()));
        Assert.Equal("passed", w.GetProperty("reviews")[0].GetProperty("effective").GetString());

        // D7: a manual edit after Done invalidates the results and waits for the user; tests never start by themselves.
        var workspace = w.GetProperty("workspacePath").GetString()!;
        await File.WriteAllTextAsync(Path.Combine(workspace, "manual.txt"), "edited by hand");
        w = await WaitAsync(env, "testing/awaitingUser");
        Assert.Equal("manualChanges", w.GetProperty("reason").GetString());
        Assert.Equal("stale", w.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("stale", w.GetProperty("reviews")[0].GetProperty("effective").GetString());
        await Task.Delay(500);
        Assert.Equal(2, (await GetAsync(env)).GetProperty("tests").GetArrayLength());

        // Undoing the edit brings back exactly the verified code: the earlier results count again (D7 revert).
        File.Delete(Path.Combine(workspace, "manual.txt"));
        w = await WaitAsync(env, "done/idle");
        Assert.Equal("passed", w.GetProperty("tests")[0].GetProperty("status").GetString());
        Assert.Equal("passed", w.GetProperty("reviews")[0].GetProperty("effective").GetString());
        Assert.Equal(2, w.GetProperty("tests").GetArrayLength());

        // Another edit, then Run tests: a fresh run.
        await File.WriteAllTextAsync(Path.Combine(workspace, "manual.txt"), "edited again");
        await WaitAsync(env, "testing/awaitingUser");
        await ActionAsync(env, "runTests");
        w = await WaitAsync(env, "done/idle");
        Assert.Equal(3, w.GetProperty("tests").GetArrayLength());
    }

    [Fact]
    public async Task No_commands_or_a_timeout_blocks_and_cancel_stops_the_running_command()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Explain, PlanStep, PlanReview, Implement);
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "testing/blocked");
        Assert.Equal("noVerificationCommands", w.GetProperty("reason").GetString());
        Assert.Empty(w.GetProperty("tests").EnumerateArray());

        // A required command that runs past its timeout is killed and blocks: never a pass, never a loop back to Implement.
        var slow = await AddCommandAsync(env, "slow", "ping -n 30 127.0.0.1 >nul", timeout: 5);
        await ActionAsync(env, "retry");
        await WaitForTestAsync(env, "blocked");

        // The test result is saved just before the workflow leaves Testing/running; wait for the state too.
        w = await WaitAsync(env, "testing/blocked");
        Assert.Equal("verificationError", w.GetProperty("reason").GetString());
        Assert.Contains("timed out", w.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.True(w.GetProperty("tests")[0].GetProperty("commands")[0].GetProperty("timedOut").GetBoolean());

        // Cancel while a command runs: the run is aborted and the ticket waits for the user.
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/verification-commands/{slow.GetProperty("id").GetString()}", expected: HttpStatusCode.NoContent);
        await AddCommandAsync(env, "long", "ping -n 120 127.0.0.1 >nul");
        await ActionAsync(env, "retry");
        await WaitForTestAsync(env, "running");
        var cancelled = await ActionAsync(env, "cancel");
        Assert.Equal("testing/interrupted", State(cancelled));
        w = await WaitForTestAsync(env, "aborted");
        Assert.Equal("testing/interrupted", State(w));
        Assert.Equal("cancelled", w.GetProperty("steps")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Test_run_waits_for_the_workspace_writer_lease()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude, Explain, PlanStep, PlanReview, Implement);
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        var w = await WaitAsync(env, "testing/blocked");
        var workspace = w.GetProperty("workspacePath").GetString()!;

        // Someone else is writing in the ticket's workspace (D17): the run waits and records nothing yet.
        var leases = env.Ctx.F.App.Services.GetRequiredService<KanbanShift.Modules.Sessions.Contracts.IWorkspaceLeases>();
        Assert.Null(await leases.TryAcquireAsync(workspace, "session", "other-writer", null));
        await AddCommandAsync(env, "check", "echo ok");
        await ActionAsync(env, "retry");
        await Task.Delay(1500);
        w = await GetAsync(env);
        Assert.Equal("testing/running", State(w));
        Assert.Empty(w.GetProperty("tests").EnumerateArray());

        // The ticket says why it waits, on the workflow and on its board card.
        Assert.Equal("workspaceBusy", w.GetProperty("waiting").GetString());
        Assert.Contains("an agent session is writing", w.GetProperty("waitingDetail").GetString(), StringComparison.Ordinal);
        var card = Assert.Single((await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/workflows")).EnumerateArray());
        Assert.Equal("workspaceBusy", card.GetProperty("waiting").GetString());

        await leases.ReleaseAsync("other-writer");
        await WaitForTestAsync(env, "passed");
        Assert.Equal(JsonValueKind.Null, (await GetAsync(env)).GetProperty("waiting").ValueKind);
        // The result is visible before AfterTesting and the finally block that releases the lease.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await leases.HolderAsync(workspace) is { HolderKind: "verification" })
        {
            await Task.Delay(25, timeout.Token);
        }

        Assert.Null(await leases.HolderAsync(workspace));
    }

    [Fact]
    public async Task Test_run_cut_short_by_an_app_restart_is_aborted_and_never_counts_as_passed()
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        await AddCommandAsync(env, "long", "ping -n 120 127.0.0.1 >nul");
        Script(env.Claude, Explain, PlanStep, PlanReview, Implement);
        await StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
        await WaitForTestAsync(env, "running");

        // Crash recovery (D9): what a restart sees for a test run that was still going.
        await env.Ctx.F.App.Services.GetRequiredService<KanbanShift.Modules.Workflow.WorkflowEngine>().StartAsync(CancellationToken.None);

        var w = await GetAsync(env);
        Assert.Equal(("testing/interrupted", "appRestarted"), (State(w), w.GetProperty("reason").GetString()));
        var test = w.GetProperty("tests")[0];
        Assert.Equal("aborted", test.GetProperty("status").GetString());
        Assert.Contains("closed while the tests ran", test.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("retry", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task Detected_commands_stay_proposed_until_approved_and_bad_input_is_refused()
    {
        await using var env = await SessionsTests.SetupAsync();
        await File.WriteAllTextAsync(Path.Combine(env.Repo.Path, "package.json"), """
            { "name": "x", "scripts": { "test": "vitest run", "lint": "eslint ." } }
            """);
        await File.WriteAllTextAsync(Path.Combine(env.Repo.Path, "app.slnx"), "<Solution />");

        var detected = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification/detect");
        var commands = detected.EnumerateArray().ToList();
        Assert.Contains(commands, c => c.GetProperty("command").GetString() == "npm test");
        Assert.Contains(commands, c => c.GetProperty("command").GetString() == "dotnet test \"app.slnx\"");
        Assert.All(commands, c => Assert.Equal(("detected", "proposed"), (c.GetProperty("source").GetString(), c.GetProperty("status").GetString())));

        // Detecting again adds nothing twice.
        var again = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification/detect");
        Assert.Equal(commands.Count, again.GetArrayLength());

        var list = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/verification");
        var emptyHash = list.GetProperty("configHash").GetString();
        var npm = commands.First(c => c.GetProperty("command").GetString() == "npm test").GetProperty("id").GetString();
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/verification-commands/{npm}/approve", expected: HttpStatusCode.NoContent);
        list = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/verification");
        Assert.NotEqual(emptyHash, list.GetProperty("configHash").GetString());
        Assert.Equal("approved", list.GetProperty("commands").EnumerateArray().First(c => c.GetProperty("id").GetString() == npm).GetProperty("status").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/verification-commands/nope/approve", expected: HttpStatusCode.NotFound);
        await AddCommandAsync(env, "escape", "dir", cwd: "..\\other", expected: HttpStatusCode.BadRequest);
        await AddCommandAsync(env, "abs", "dir", cwd: TestOs.Rooted("C:\\Windows"), expected: HttpStatusCode.BadRequest);
        await AddCommandAsync(env, "fast", "dir", timeout: 1, expected: HttpStatusCode.BadRequest);
        await AddCommandAsync(env, "dup", "npm test", expected: HttpStatusCode.Conflict);
    }
}
