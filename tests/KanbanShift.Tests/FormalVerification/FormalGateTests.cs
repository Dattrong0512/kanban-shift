using System.Net;
using System.Text.Json;
using KanbanShift.Modules.FormalVerification;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D37: after a passed code review, a ticket is Done only when Z3 breaks no rule, or when the user says why that does not apply.</summary>
public sealed class FormalGateTests
{
    private sealed record Setup(SessionsTests.Env Env, FakeAgent Solver) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Env.DisposeAsync();
            Solver.Dispose();
        }
    }

    private static Task<Setup> SetupAsync(params object[] formalAnswers) => SetupAsync("implement", formalAnswers);

    private static async Task<Setup> SetupAsync(string column, object[] formalAnswers)
    {
        var solver = FakeAgent.Create(ProviderKind.ClaudeCode);
        var env = await SessionsTests.SetupAsync(description: WithAc, configure: s =>
        {
            s.AddSingleton(new FormalVerificationOptions
            {
                SolverPath = solver.Exe,
                SlotPollInterval = TimeSpan.FromMilliseconds(100),
            });
            s.AddSingleton(new WorkflowOptions());
        });
        await TeamScript.VerifyAsync(env, "login.txt");
        Script(env.Claude,
        [
            .. formalAnswers,
            .. TeamScript.BeforeImplement,
            TeamScript.Finish(new Dictionary<string, string> { ["login.txt"] = "form" }),
            TeamScript.CodeReview(TeamScript.Approved),
        ]);
        await TeamScript.StartAsync(env, null, column);
        if (column == "explain")
        {
            await MoveToPlanAfterExplainAsync(env);
        }

        return new Setup(env, solver);
    }

    /// <param name="solver">What the fake solver answers: is the model possible, and is there a case that breaks the rule?</param>
    private static object Rule(string solver, string explanation = "") => new
    {
        title = "Lock after failures",
        criterion = "AC-2",
        rule = "The account locks after three failures.",
        source = "login.txt:1",
        declarations = $"; z3: {solver}\n; model: ((define-fun failures () Int 3))\n(declare-const failures Int)",
        assumptions = "(assert (>= failures 0))",
        claim = "(< failures 3)",
        explanation,
    };

    private static object Rules(string? waitFor, int? times, params object[] checks) => new
    {
        match = "Goal: FormalVerification",
        name = "formal",
        waitFor,
        times,
        structured = new { summary = "Read the sign-in rules.", checks },
    };

    private static Task<JsonElement> PostAsync(Setup s, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Env.Tickets[0]}/{path}", body, expected);

    private static Task<JsonElement> FormalAsync(Setup s) => s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{s.Env.Tickets[0]}/formal");

    private static async Task<string> ReportAsync(Setup s)
    {
        using var response = await s.Env.Ctx.SendAsync(HttpMethod.Get, $"/api/tickets/{s.Env.Tickets[0]}/workflow/verification-report?format=md");
        return await response.Content.ReadAsStringAsync();
    }

    private static string[] Actions(JsonElement w) => [.. w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()!)];

    private static string? Review(JsonElement w) =>
        w.GetProperty("reviews").EnumerateArray().First(r => r.GetProperty("kind").GetString() == "code").GetProperty("effective").GetString();

    [Fact]
    public async Task Rules_without_a_counterexample_lead_to_done_and_the_ticket_waits_without_asking_anybody()
    {
        await using var s = await SetupAsync(Rules("go", null, Rule("sat unsat")));
        var waiting = await WaitAsync(s.Env, "codeReview/idle");
        Assert.Equal(("formalRunning", "passed"), (waiting.GetProperty("reason").GetString(), Review(waiting)));
        s.Env.Claude.Release("go");

        await WaitAsync(s.Env, "done/idle");
        var formal = await FormalAsync(s);
        Assert.Equal("passed", formal.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, formal.GetProperty("waiver").ValueKind);
        Assert.Single(s.Env.Claude.Scripted("review"));
        Assert.Equal(["codeReview", "testing", "implement"], (await StepRunsAsync(s.Env)).Select(r => r.GetProperty("step").GetString()));
    }

    [Fact]
    public async Task A_counterexample_stops_the_ticket_until_the_code_is_fixed()
    {
        var broken = Rules(null, 2, Rule("sat sat", "The third failure does not lock."));
        await using var s = await SetupAsync(broken, Rules(null, null, Rule("sat unsat")));
        var stopped = await WaitAsync(s.Env, "codeReview/awaitingUser");
        Assert.Equal(("formalDecision", "passed"), (stopped.GetProperty("reason").GetString(), Review(stopped)));
        Assert.Contains("Lock after failures", stopped.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("waiveFormal", Actions(stopped));
        Assert.Contains("changeCode", Actions(stopped));
        Assert.Contains("| Lock after failures | violated | failures = 3 |", await ReportAsync(s), StringComparison.Ordinal);

        // New code makes the old result count no more, so the rules are checked again.
        Script(s.Env.Claude, Rules(null, null, Rule("sat unsat")),
            TeamScript.Finish(new Dictionary<string, string> { ["login.txt"] = "form with a lock" }), TeamScript.CodeReview(TeamScript.Approved));
        await PostAsync(s, "workflow/changeCode", new { text = "Lock the account after the third failure." });
        await WaitAsync(s.Env, "done/idle");
        Assert.Equal("passed", (await FormalAsync(s)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task No_rules_need_the_users_reason_once_for_a_ticket_version()
    {
        await using var s = await SetupAsync(Rules(null, null));
        var asked = await WaitAsync(s.Env, "codeReview/awaitingUser");
        Assert.Contains("found no rule", asked.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("invalid_reason", (await PostAsync(s, "workflow/waiveFormal", new { reason = " " }, HttpStatusCode.Conflict)).GetProperty("code").GetString());

        var done = await PostAsync(s, "workflow/waiveFormal", new { reason = "Only a text changed." });
        Assert.Equal("done/idle", State(done));
        var formal = await FormalAsync(s);
        Assert.Equal(("waived", "Only a text changed."), (formal.GetProperty("state").GetString(), formal.GetProperty("waiver").GetProperty("reason").GetString()));
        Assert.Contains("Does not apply. The user's reason: Only a text changed.", await ReportAsync(s), StringComparison.Ordinal);
        Assert.Equal("not_awaiting_formal", (await PostAsync(s, "workflow/waiveFormal", new { reason = "Again" }, HttpStatusCode.Conflict)).GetProperty("code").GetString());

        // The next change of the same requirement has no rules either: the user is not asked twice.
        Script(s.Env.Claude, Rules(null, null), TeamScript.Finish(new Dictionary<string, string> { ["login.txt"] = "new text" }), TeamScript.CodeReview(TeamScript.Approved));
        await PostAsync(s, "workflow/changeCode", new { text = "Another text." });
        await WaitAsync(s.Env, "done/idle");
    }

    [Fact]
    public async Task A_check_that_failed_is_not_a_pass_and_can_run_again()
    {
        await using var s = await SetupAsync(new { match = "Goal: FormalVerification", times = 1, exitCode = 3 }, Rules(null, null, Rule("sat unsat")));
        var stopped = await WaitAsync(s.Env, "codeReview/awaitingUser");
        Assert.Contains("could not be checked", stopped.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("unchecked", (await FormalAsync(s)).GetProperty("state").GetString());

        await PostAsync(s, "formal/run");
        await WaitAsync(s.Env, "done/idle");
        Assert.Single(s.Env.Claude.Scripted("review"));
    }

    [Fact]
    public async Task Closing_the_app_during_the_check_asks_the_user_to_run_it_again()
    {
        await using var s = await SetupAsync(Rules("never", 1, Rule("sat unsat")), Rules(null, null, Rule("sat unsat")));
        await WaitAsync(s.Env, "codeReview/idle");
        await TeamScript.WaitForTurnsAsync(s.Env, "formal");
        var again = s with { Env = await s.Env.RestartAsync() };
        var stopped = await WaitAsync(again.Env, "codeReview/awaitingUser");
        Assert.Equal("formalDecision", stopped.GetProperty("reason").GetString());
        await PostAsync(again, "formal/run");
        await WaitAsync(again.Env, "done/idle");
    }

    [Fact]
    public async Task Files_that_change_while_the_rules_are_checked_never_reach_done()
    {
        await using var s = await SetupAsync("explain", [Rules("go", null, Rule("sat unsat"))]);
        var workspace = (await WaitAsync(s.Env, "codeReview/idle")).GetProperty("workspacePath").GetString()!;
        await File.WriteAllTextAsync(Path.Combine(workspace, "login.txt"), "changed by the user");
        s.Env.Claude.Release("go");
        var w = await WaitAsync(s.Env, "testing/awaitingUser");
        Assert.Equal("manualChanges", w.GetProperty("reason").GetString());

        // Undone: the review counts again, but the rules must still be checked.
        await File.WriteAllTextAsync(Path.Combine(workspace, "login.txt"), "form");
        await WaitAsync(s.Env, "done/idle");
        Assert.Equal("passed", (await FormalAsync(s)).GetProperty("state").GetString());
    }
}
