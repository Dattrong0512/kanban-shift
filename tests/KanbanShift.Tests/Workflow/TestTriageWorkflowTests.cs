using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>D35 end to end with real Git and the fake CLI: every cause leads to its own next step, and existing tests are protected.</summary>
public sealed class TestTriageWorkflowTests
{
    private const string TestFile = "tests/login.cs";
    private const string Original = "Assert.Equal(401, response.Status);\n";
    private const string Weakened = "Assert.Equal(200, response.Status);\n";

    /// <summary>Gives each run the single tests a real report would have named. A run without an entry has no report.</summary>
    private sealed class FakeCollector : ITestRunCollector
    {
        private int _run = -1;

        public List<TestCaseDto[]> Runs { get; } = [];

        public Task<PreparedTestCommand> PrepareAsync(TestRunContext run, VerificationCommandDto command, int index, CancellationToken ct) =>
            Task.FromResult(new PreparedTestCommand(command.Command, null, run.EvidenceRoot));

        public Task<CollectedTests> CollectAsync(TestRunContext run, VerificationCommandDto command, PreparedTestCommand prepared, string output, CancellationToken ct)
        {
            var index = Interlocked.Increment(ref _run);
            return Task.FromResult(index < Runs.Count
                ? new CollectedTests([.. Runs[index].Select(c => new TestCaseRecord(c with { Id = $"{run.ResultId}-{c.Id}", CommandName = command.Name }, []))], [])
                : CollectedTests.Empty);
        }
    }

    private static TestCaseDto Case(string id, string status = "failed", bool regression = false, string? error = "Expected 401", string file = TestFile) =>
        new(id, "login > " + id, "Login " + id, "login", file, 1, null, status, regression, 5, status == "flaky" ? 1 : 0, "401", "200", error, [], ["AC-1"]);

    private static object Step(string match, object structured, Dictionary<string, string>? files = null, int delay = 0) => new
    {
        match,
        structured,
        writeFiles = files ?? [],
        delayMs = delay,
    };

    private static object Implement(string match, Dictionary<string, string>? files = null) =>
        Step(match, new { summary = "Done.", filesChanged = Array.Empty<string>(), findingResponses = Responses }, files);

    private static object Triage(params (string Id, string Cause)[] failures) => Step("Current step: TestTriage.", new
    {
        failures = failures.Select(f => new { id = f.Id, cause = f.Cause, reason = $"{f.Cause} reason" }).ToArray(),
    });

    private static object CodeReview(int delay = 0) => Step("Current step: CodeReview.", Review("approved", ("AC-1", "met"), ("AC-2", "met")), delay: delay);

    /// <summary>Triage answers come first: the prompt repeats texts that the other steps match.</summary>
    private static void Answers(SessionsTests.Env env, params object[] responses) => Script(env.Claude,
    [
        .. responses,
        Step("Current step: Explain.", new { summary = "Sign-in.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() }),
        Step("Current step: Plan.", Plan),
        CodeReview(),
    ]);

    private static async Task<(SessionsTests.Env Env, FakeCollector Collector)> SetupAsync(string command, Action<WorkflowOptions>? configure = null)
    {
        var collector = new FakeCollector();
        var options = new WorkflowOptions { FormalRequired = false };
        configure?.Invoke(options);
        var env = await SessionsTests.SetupAsync(description: WithAc, configure: s =>
        {
            s.AddSingleton(options);
            s.AddSingleton<ITestRunCollector>(collector);
        });
        env.Repo.Write(TestFile, Original);
        await env.Repo.GitAsync("add", "-A");
        await env.Repo.GitAsync("commit", "-q", "-m", "existing test");
        await env.Repo.GitAsync("push", "-q");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new { name = "unit", command = TestOs.Command(command), timeoutSeconds = 60, required = true });
        return (env, collector);
    }

    private static async Task StartToTestsAsync(SessionsTests.Env env)
    {
        await WorkflowTests.StartAsync(env);
        await MoveToPlanAfterExplainAsync(env);
    }

    private static async Task<JsonElement> WaitReasonAsync(SessionsTests.Env env, string state, string reason)
    {
        var w = await WaitAsync(env, state);
        Assert.Equal(reason, w.GetProperty("reason").GetString());
        return w;
    }

    private static Task<JsonElement> SendAsync(SessionsTests.Env env, HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(method, $"/api/tickets/{env.Tickets[0]}/workflow/{path}", body, expected);

    private static Task<JsonElement> ChangesAsync(SessionsTests.Env env) => SendAsync(env, HttpMethod.Get, "test-changes");

    private static Task<JsonElement> ProtectAsync(SessionsTests.Env env, bool protectTests) =>
        env.Ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{env.ProjectId}/workflow-settings", new { requirePlanApproval = true, protectTests });

    /// <summary>The first test of a run, in full. The workflow payload carries only the tests of the latest run.</summary>
    private static async Task<JsonElement> FirstCaseAsync(SessionsTests.Env env, JsonElement run)
    {
        var rows = await SendAsync(env, HttpMethod.Get, $"tests/{Text(run, "id")}/cases");
        return (await SendAsync(env, HttpMethod.Get, $"test-cases/{Text(rows[0], "id")}")).GetProperty("case");
    }

    private static int Used(JsonElement w) => w.GetProperty("budget").GetProperty("testingUsed").GetInt32();

    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static int TriageCount(SessionsTests.Env env) => env.Claude.Log().Count(e => e.ToJsonString().Contains("TestTriage", StringComparison.Ordinal));

    private static async Task<string> LastImplementNoteAsync(SessionsTests.Env env) =>
        (await StepRunsAsync(env)).First(s => Text(s, "step") == "implement").GetProperty("note").GetString()!;

    [Theory]
    [InlineData(false, "codeBug")]
    [InlineData(true, "regression")]
    public async Task Code_bugs_and_regressions_are_fixed_automatically(bool regression, string cause)
    {
        var (env, collector) = await SetupAsync("if exist fixed.txt (exit /b 0) else (echo broken & exit /b 1)");
        await using var _ = env;
        collector.Runs.Add([Case("a", regression: regression)]);
        Answers(env, Triage(("T1", "codeBug")), Implement("These verification commands failed", new() { ["fixed.txt"] = "1" }), Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitAsync(env, "done/idle");

        Assert.Equal(1, Used(w));
        var failed = w.GetProperty("tests")[1];
        Assert.Equal((cause, "agent"), (Text(failed, "cause"), Text(failed, "causeSource")));
        var test = await FirstCaseAsync(env, failed);
        Assert.Equal((cause, "codeBug reason"), (Text(test, "cause"), Text(test, "causeDetail")));
        Assert.Contains("Do not change, skip or delete existing tests", await LastImplementNoteAsync(env), StringComparison.Ordinal);

        // The agent that looked at the failure could not write, and its session belongs to the Testing run.
        var testing = (await StepRunsAsync(env)).Last(s => Text(s, "step") == "testing");
        var session = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{Text(testing, "sessionId")}")).GetProperty("session");
        Assert.Equal(("review", "completed", "testing"), (Text(session, "mode"), Text(session, "status"), Text(session, "workflowStep")));
    }

    [Fact]
    public async Task An_outdated_test_waits_and_the_approved_update_is_not_asked_about_twice()
    {
        var (env, collector) = await SetupAsync(OperatingSystem.IsWindows() ? $"findstr 200 {TestFile.Replace('/', '\\')}" : $"grep 200 {TestFile}");
        await using var _ = env;
        collector.Runs.Add([Case("a")]);
        Answers(env, Triage(("T1", "testOutdated")), Implement("allows you to update", new() { [TestFile] = Weakened }), Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitReasonAsync(env, "testing/awaitingUser", "testOutdated");
        Assert.Equal(0, Used(w));
        Assert.Contains("fixTests", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        var result = Text(w.GetProperty("tests")[0], "id");

        await SendAsync(env, HttpMethod.Post, "test-decision", new { action = "updateTest", resultId = "older" }, HttpStatusCode.Conflict);
        await SendAsync(env, HttpMethod.Post, "test-decision", new { action = "updateTest", resultId = result });
        w = await WaitAsync(env, "done/idle");
        Assert.Equal(0, Used(w));
        var changes = await ChangesAsync(env);
        Assert.Equal(("approved", "testUpdate"), (Text(changes, "status"), Text(changes, "approvedSource")));
        Assert.Contains("+" + Weakened.Trim(), Text(changes.GetProperty("files")[0], "patch"), StringComparison.Ordinal);
        Assert.Equal("user", Text(await FirstCaseAsync(env, w.GetProperty("tests")[1]), "causeSource"));
    }

    [Fact]
    public async Task The_permission_to_update_one_test_does_not_cover_another_one()
    {
        var (env, collector) = await SetupAsync("exit /b 1");
        await using var _ = env;
        collector.Runs.Add([Case("a", file: "tests/other.cs")]);
        Answers(env, Triage(("T1", "testOutdated")), Implement("allows you to update", new() { [TestFile] = Weakened }), Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitReasonAsync(env, "testing/awaitingUser", "testOutdated");
        await SendAsync(env, HttpMethod.Post, "test-decision", new { action = "updateTest", resultId = Text(w.GetProperty("tests")[0], "id") });
        await WaitUntilAsync(env, x => Text(x, "reason") == "testProtection");
        Assert.Equal("needsApproval", Text(await ChangesAsync(env), "status"));
    }

    [Fact]
    public async Task An_environment_error_blocks_without_an_agent_or_a_retry()
    {
        var (env, collector) = await SetupAsync("echo Error: listen EADDRINUSE: address already in use :::3000 & exit /b 1");
        await using var _ = env;
        collector.Runs.Add([]);
        Answers(env, Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitReasonAsync(env, "testing/blocked", "testEnvironment");
        Assert.Contains("Port 3000", Text(w, "detail"), StringComparison.Ordinal);
        Assert.Equal((0, 0), (Used(w), TriageCount(env)));
        var command = w.GetProperty("tests")[0].GetProperty("commands")[0];
        Assert.Equal(("environment", "rule"), (Text(command, "cause"), Text(command, "causeSource")));
        Assert.Contains("runTests", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
    }

    /// <summary>D34: the user never has to install the browsers of the project's own Playwright.</summary>
    [Theory]
    [InlineData("node_modules/playwright-core/cli.js", 0, "done/idle")]
    [InlineData("web/node_modules/@playwright/test/cli.js", 0, "done/idle")]
    [InlineData("node_modules/playwright-core/cli.js", 1, "testing/blocked")]
    public async Task Missing_Playwright_browsers_are_installed_and_the_tests_run_again(string cli, int installExit, string state)
    {
        using var temp = new TempDir();
        string At(string name) => JsonSerializer.Serialize(Path.Combine(temp.Path, name));
        var (env, _) = await SetupAsync("node check.js");
        await using var owned = env;
        env.Repo.Write("check.js", $$"""
            const fs = require('fs')
            fs.appendFileSync({{At("runs")}}, 'x')
            if (!fs.existsSync({{At("browser")}})) {
              console.log("browserType.launch: Executable doesn't exist at /x/ms-playwright/chromium_headless_shell-1200/shell")
              console.log("Looks like Playwright was just installed or updated.")
              process.exit(1)
            }
            """);
        env.Repo.Write(cli, $$"""
            const fs = require('fs')
            fs.appendFileSync({{At("installs")}}, process.argv.slice(2).join(' ') + ';')
            if ({{installExit}} === 0) fs.writeFileSync({{At("browser")}}, '')
            process.exit({{installExit}})
            """);
        await env.Repo.GitAsync("add", "-A", "-f");
        await env.Repo.GitAsync("commit", "-q", "-m", "playwright");
        await env.Repo.GitAsync("push", "-q");
        Answers(env, Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitAsync(env, state);
        Assert.Equal("install chromium;", await File.ReadAllTextAsync(Path.Combine(temp.Path, "installs"), TestContext.Current.CancellationToken));
        Assert.Equal(installExit == 0 ? "xx" : "x", await File.ReadAllTextAsync(Path.Combine(temp.Path, "runs"), TestContext.Current.CancellationToken));
        if (installExit != 0)
        {
            Assert.Contains("could not be downloaded", Text(w, "detail"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_weakened_test_stops_before_the_tests_run_until_the_user_approves_exactly_that_change()
    {
        var (env, _) = await SetupAsync("exit /b 0");
        await using var owned = env;
        Answers(env, Implement("make it 201", new() { [TestFile] = "Assert.Equal(201, response.Status);\n" }),
            Implement("Current step: Implement.", new() { [TestFile] = Weakened }));
        await StartToTestsAsync(env);
        var w = await WaitReasonAsync(env, "testing/awaitingUser", "testProtection");
        Assert.Contains(TestFile, Text(w, "detail"), StringComparison.Ordinal);
        Assert.Empty(w.GetProperty("tests").EnumerateArray());

        var changes = await ChangesAsync(env);
        Assert.Equal("needsApproval", Text(changes, "status"));
        var file = Assert.Single(changes.GetProperty("files").EnumerateArray());
        Assert.Equal((TestFile, "modified"), (Text(file, "path"), Text(file, "status")));
        Assert.Contains("-" + Original.Trim(), Text(file, "patch"), StringComparison.Ordinal);

        // Running the tests again does not get around the question, and only the shown change can be approved.
        await SendAsync(env, HttpMethod.Post, "runTests");
        w = await WaitReasonAsync(env, "testing/awaitingUser", "testProtection");
        Assert.Empty(w.GetProperty("tests").EnumerateArray());
        await SendAsync(env, HttpMethod.Post, "test-changes/approve", new { hash = "something else" }, HttpStatusCode.Conflict);
        await SendAsync(env, HttpMethod.Post, "test-changes/approve", new { hash = Text(changes, "hash") });
        await WaitAsync(env, "done/idle");
        Assert.Equal(("approved", "user"), (Text(await ChangesAsync(env), "status"), Text(await ChangesAsync(env), "approvedSource")));

        // Another edit of the same test is a new change and needs a new approval.
        await SendAsync(env, HttpMethod.Post, "changeCode", new { text = "make it 201" });
        await WaitUntilAsync(env, x => Text(x, "reason") == "testProtection");
        Assert.NotEqual(Text(changes, "hash"), Text(await ChangesAsync(env), "hash"));

        // Every check is in the hook log.
        var log = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/automation")).GetProperty("runs").EnumerateArray()
            .Where(r => Text(r, "name") == "protect-tests").Select(r => Text(r, "status")).Reverse();
        Assert.Equal(["failed", "failed", "passed", "failed"], log);
    }

    [Fact]
    public async Task A_refused_test_change_goes_back_to_the_agent_and_costs_no_retry()
    {
        var (env, _) = await SetupAsync("exit /b 0");
        await using var owned = env;
        Answers(env, Implement("did not accept these changes", new() { [TestFile] = Original }), Implement("Current step: Implement.", new() { [TestFile] = Weakened }));
        await StartToTestsAsync(env);
        await WaitReasonAsync(env, "testing/awaitingUser", "testProtection");
        await SendAsync(env, HttpMethod.Post, "test-changes/reject", new { hash = Text(await ChangesAsync(env), "hash") });
        var w = await WaitAsync(env, "done/idle");
        Assert.Equal((0, 0), (Used(w), w.GetProperty("budget").GetProperty("implementationUsed").GetInt32()));
        Assert.Contains("-" + Original.Trim(), await LastImplementNoteAsync(env), StringComparison.Ordinal);
        Assert.Equal("clean", Text(await ChangesAsync(env), "status"));
    }

    [Fact]
    public async Task An_unknown_cause_waits_and_the_user_can_correct_it_and_start_the_fix()
    {
        var (env, collector) = await SetupAsync("if exist fixed.txt (exit /b 0) else (exit /b 1)");
        await using var _ = env;
        collector.Runs.Add([Case("a"), Case("b")]);
        Answers(env, Triage(("T1", "codeBug"), ("T2", "unknown")), Implement("The user decided that the tests are right", new() { ["fixed.txt"] = "1" }),
            Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitReasonAsync(env, "testing/awaitingUser", "testCauseUnknown");
        var result = w.GetProperty("tests")[0];
        var unknown = result.GetProperty("cases").EnumerateArray().Single(c => Text(c, "cause") == "unknown");

        await SendAsync(env, HttpMethod.Put, "test-cause", new { resultId = Text(result, "id"), caseId = Text(unknown, "id"), cause = "passed" }, HttpStatusCode.BadRequest);
        w = await SendAsync(env, HttpMethod.Put, "test-cause", new { resultId = Text(result, "id"), caseId = Text(unknown, "id"), cause = "codeBug" });
        Assert.Equal(("testing/awaitingUser", "testsFailed"), (State(w), Text(w, "reason")));
        Assert.Equal(("codeBug", "user"), (Text(w.GetProperty("tests")[0], "cause"), Text(w.GetProperty("tests")[0], "causeSource")));

        await SendAsync(env, HttpMethod.Post, "test-decision", new { action = "fixCode", resultId = Text(result, "id") });
        w = await WaitAsync(env, "done/idle");
        Assert.Equal(0, Used(w));
    }

    [Fact]
    public async Task Mixed_failures_wait_for_the_outdated_test_before_anything_is_fixed()
    {
        var (env, collector) = await SetupAsync("exit /b 1");
        await using var _ = env;
        collector.Runs.Add([Case("a"), Case("b")]);
        Answers(env, Triage(("T1", "codeBug"), ("T2", "testOutdated")), Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitReasonAsync(env, "testing/awaitingUser", "testOutdated");
        Assert.Equal(0, Used(w));
        Assert.Equal(["codeBug", "testOutdated"], w.GetProperty("tests")[0].GetProperty("cases").EnumerateArray().Select(c => Text(c, "cause")));
    }

    [Fact]
    public async Task Flaky_tests_are_a_warning_and_the_ticket_goes_on()
    {
        var (env, collector) = await SetupAsync("exit /b 0");
        await using var _ = env;
        collector.Runs.Add([Case("a", "flaky", error: null)]);
        Answers(env, Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitAsync(env, "done/idle");
        Assert.Equal(("passed", "flaky"), (Text(w.GetProperty("tests")[0], "status"), Text(w.GetProperty("tests")[0].GetProperty("cases")[0], "cause")));
        Assert.Equal(0, TriageCount(env));
    }

    [Fact]
    public async Task Cancel_stops_the_agent_that_looks_at_the_failure_and_keeps_the_results()
    {
        var (env, collector) = await SetupAsync("exit /b 1");
        await using var _ = env;
        collector.Runs.Add([Case("a")]);
        Answers(env, Step("Current step: TestTriage.", new { failures = Array.Empty<object>() }, delay: 60_000), Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var testing = await WaitForTriageAsync(env);
        var w = await SendAsync(env, HttpMethod.Post, "cancel");
        Assert.Equal("testing/interrupted", State(w));
        Assert.Equal("failed", Text(w.GetProperty("tests")[0], "status"));
        await WaitSessionAsync(env, Text(testing, "sessionId")!, "cancelled");
        await Task.Delay(500);
        Assert.Equal("testing/interrupted", State(await GetAsync(env)));
        Assert.Contains("retry", w.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task A_restart_during_the_triage_interrupts_the_step_and_keeps_the_results()
    {
        var (env, collector) = await SetupAsync("exit /b 1");
        await using var _ = env;
        collector.Runs.Add([Case("a")]);
        Answers(env, Step("Current step: TestTriage.", new { failures = Array.Empty<object>() }, delay: 60_000), Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        await WaitForTriageAsync(env);
        await env.Ctx.F.App.Services.GetRequiredService<WorkflowEngine>().StartAsync(CancellationToken.None);
        var w = await GetAsync(env);
        Assert.Equal(("testing/interrupted", "appRestarted"), (State(w), Text(w, "reason")));
        Assert.Equal("failed", Text(w.GetProperty("tests")[0], "status"));
    }

    [Fact]
    public async Task An_agent_that_takes_too_long_means_the_cause_is_unknown()
    {
        var (env, collector) = await SetupAsync("exit /b 1", o => o.TriageTimeout = TimeSpan.FromSeconds(1));
        await using var _ = env;
        collector.Runs.Add([Case("a")]);
        Answers(env, Step("Current step: TestTriage.", new { failures = Array.Empty<object>() }, delay: 60_000), Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitReasonAsync(env, "testing/awaitingUser", "testCauseUnknown");
        Assert.Contains("did not answer in time", Text(w, "detail"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Done_checks_the_approval_again()
    {
        var (env, _) = await SetupAsync("exit /b 0");
        await using var owned = env;
        await ProtectAsync(env, false);
        Answers(env, CodeReview(delay: 4_000), Implement("Current step: Implement.", new() { [TestFile] = Weakened }));
        await StartToTestsAsync(env);

        // The tests ran while protection was off. Turned on before the review ends, the change still cannot become Done.
        await WaitAsync(env, "codeReview/running");
        await ProtectAsync(env, true);
        var w = await WaitReasonAsync(env, "testing/awaitingUser", "testProtection");
        Assert.Equal("stale", Text(w.GetProperty("reviews")[0], "effective"));
        await SendAsync(env, HttpMethod.Post, "test-changes/approve", new { hash = Text(await ChangesAsync(env), "hash") });
        await WaitAsync(env, "done/idle");
    }

    [Fact]
    public async Task Undoing_a_manual_edit_does_not_bring_back_an_unapproved_test_change()
    {
        var (env, _) = await SetupAsync("exit /b 0");
        await using var owned = env;
        await ProtectAsync(env, false);
        Answers(env, Implement("Current step: Implement.", new() { [TestFile] = Weakened, ["app.txt"] = "1" }));
        await StartToTestsAsync(env);
        var w = await WaitAsync(env, "done/idle");
        var app = Path.Combine(Text(w, "workspacePath")!, "app.txt");
        var engine = env.Ctx.F.App.Services.GetRequiredService<WorkflowEngine>();

        await ProtectAsync(env, true);
        await File.WriteAllTextAsync(app, "2");
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        await WaitReasonAsync(env, "testing/awaitingUser", "manualChanges");
        await File.WriteAllTextAsync(app, "1");
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        Assert.Equal("testing/awaitingUser", State(await GetAsync(env)));

        await ProtectAsync(env, false);
        await engine.CheckManualChangesAsync(env.Tickets[0]);
        Assert.Equal("done/idle", State(await GetAsync(env)));
    }

    [Fact]
    public async Task A_ticket_without_a_recorded_base_says_unknown_and_asks()
    {
        var (env, _) = await SetupAsync("exit /b 0");
        await using var owned = env;
        Answers(env, Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        await WaitAsync(env, "done/idle");
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await db.WriteAsync((c, tx) => c.ExecuteAsync("UPDATE ticket_workflow SET base_sha = NULL", transaction: tx));

        await SendAsync(env, HttpMethod.Post, "runTests");
        await WaitReasonAsync(env, "testing/awaitingUser", "testProtection");
        var changes = await ChangesAsync(env);
        Assert.Equal("unknown", Text(changes, "status"));
        await SendAsync(env, HttpMethod.Post, "test-changes/approve", new { hash = Text(changes, "hash") });
        await WaitAsync(env, "done/idle");
    }

    [Fact]
    public async Task A_confirmed_criterion_counts_only_for_the_code_and_ticket_version_the_user_saw()
    {
        var (env, _) = await SetupAsync("exit /b 0");
        await using var owned = env;
        Answers(env, Implement("Current step: Implement."));
        await StartToTestsAsync(env);
        var w = await WaitAsync(env, "done/idle");
        var state = await SendAsync(env, HttpMethod.Get, "acceptance");
        Assert.Empty(state.GetProperty("confirmations").EnumerateArray());
        var fingerprint = Text(state, "fingerprint");

        await SendAsync(env, HttpMethod.Put, "acceptance/AC-1", new { confirmed = true, fingerprint = "old", ticketVersion = 1 }, HttpStatusCode.Conflict);
        await SendAsync(env, HttpMethod.Put, "acceptance/AC-9", new { confirmed = true, fingerprint, ticketVersion = 1 }, HttpStatusCode.NotFound);
        state = await SendAsync(env, HttpMethod.Put, "acceptance/AC-1", new { confirmed = true, fingerprint, ticketVersion = 1 });
        Assert.True(Assert.Single(state.GetProperty("confirmations").EnumerateArray()).GetProperty("current").GetBoolean());

        await File.WriteAllTextAsync(Path.Combine(Text(w, "workspacePath")!, "app.txt"), "changed");
        state = await SendAsync(env, HttpMethod.Get, "acceptance");
        Assert.False(Assert.Single(state.GetProperty("confirmations").EnumerateArray()).GetProperty("current").GetBoolean());
        state = await SendAsync(env, HttpMethod.Put, "acceptance/AC-1", new { confirmed = false, fingerprint = (string?)null, ticketVersion = 1 });
        Assert.Empty(state.GetProperty("confirmations").EnumerateArray());
    }

    private static async Task<JsonElement> WaitUntilAsync(SessionsTests.Env env, Func<JsonElement, bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        JsonElement w = default;
        while (DateTime.UtcNow < deadline)
        {
            w = await GetAsync(env);
            if (done(w))
            {
                return w;
            }

            if (NeedsPlanApproval(w))
            {
                await ApprovePlanAsync(env);
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"The ticket did not get there. Last: {w.GetRawText()}");
    }

    /// <summary>The Testing run whose agent is at work.</summary>
    private static async Task<JsonElement> WaitForTriageAsync(SessionsTests.Env env)
    {
        await WaitUntilAsync(env, w => State(w) == "testing/running" && TriageCount(env) > 0);
        return (await StepRunsAsync(env)).First(s => Text(s, "step") == "testing");
    }

    private static async Task WaitSessionAsync(SessionsTests.Env env, string id, string status)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = Text((await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}")).GetProperty("session"), "status");
            if (last == status)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"The session is {last}, not {status}.");
    }
}
