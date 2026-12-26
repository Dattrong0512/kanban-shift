using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.FormalVerification;
using KanbanShift.Modules.FormalVerification.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>Formal verification (D37) with the fake Claude CLI and a fake solver. The tests with "real" need z3.exe in KANBANSHIFT_Z3.</summary>
public sealed class FormalVerificationTests
{
    private const string Model = "; model: ((define-fun premium () Bool false) (define-fun exported () Bool true))";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);

    private sealed record Setup(SessionsTests.Env Env, FakeAgent Solver) : IAsyncDisposable
    {
        public string Ticket => Env.Tickets[0];

        public T Get<T>()
            where T : notnull => Env.Ctx.F.App.Services.GetRequiredService<T>();

        public async ValueTask DisposeAsync()
        {
            await Env.DisposeAsync();
            Solver.Dispose();
        }
    }

    private static async Task<Setup> SetupAsync(string column = "done")
    {
        var solver = FakeAgent.Create(ProviderKind.ClaudeCode);
        var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc, configure: s => s.AddSingleton(new FormalVerificationOptions
        {
            SolverPath = solver.Exe,
        }));
        var setup = new Setup(env, solver);
        await setup.Get<SqliteDatabase>().WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT OR REPLACE INTO ticket_workflow(ticket_id, project_id, col, substate, workspace_path, updated_at)
            VALUES (@ticket, @project, @column, 'idle', @path, 1)
            """, new
            {
                ticket = setup.Ticket,
                project = env.ProjectId,
                column,
                path = env.Repo.Path,
            }, tx));
        return setup;
    }

    private static object Check(string title, string solver, string explanation = "", string criterion = "AC-1", string claim = "(=> exported premium)") => new
    {
        title,
        criterion,
        rule = "Only a premium user can export.",
        source = "export.ts:12",
        declarations = $"; z3: {solver}\n{Model}\n(declare-const premium Bool)\n(declare-const exported Bool)",
        assumptions = "(assert exported) ; export.ts:12",
        claim,
        explanation,
    };

    private static object Answer(string match, params object[] checks) => new
    {
        match,
        structured = new
        {
            summary = "Checked who can export. password=hunter2hunter2",
            checks,
        },
    };

    private static Task<JsonElement> StartAsync(Setup s, HttpStatusCode expected = HttpStatusCode.OK) =>
        s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Ticket}/formal/run", expected: expected);

    private static Task<JsonElement> GetAsync(Setup s) => s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{s.Ticket}/formal");

    private static async Task<JsonElement> WaitEndAsync(Setup s)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if ((await GetAsync(s)).GetProperty("run") is { ValueKind: JsonValueKind.Object } run && run.GetProperty("status").GetString() != "running")
            {
                return run;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("The formal run never ended. Last: " + (await GetAsync(s)).GetRawText());
    }

    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    [Fact]
    public async Task A_counterexample_goes_back_to_the_agent_and_stays_when_the_code_allows_it()
    {
        await using var s = await SetupAsync();
        WorkflowTests.Script(s.Env.Claude,
            Answer("Write the formal checks", Check("Export", "sat sat"), Check("Limit", "sat unsat", criterion: "AC-99")),
            Answer("Z3 checked your models", Check("Export", "sat sat", "A default user opens the export link directly."), Check("Limit", "sat unsat", criterion: "AC-99")));

        await StartAsync(s);
        var run = await WaitEndAsync(s);

        Assert.True(Text(run, "status") == "completed", run.GetRawText());
        Assert.DoesNotContain("hunter2", Text(run, "summary"), StringComparison.Ordinal);
        Assert.False(run.GetProperty("stale").GetBoolean());
        var checks = run.GetProperty("checks").EnumerateArray().ToList();
        Assert.Equal([("Export", "violated", "AC-1"), ("Limit", "holds", null)], checks.Select(c => (Text(c, "title"), Text(c, "result"), Text(c, "criterion"))));
        Assert.Equal([("premium", "false"), ("exported", "true")], checks[0].GetProperty("counterexample").EnumerateArray().Select(v => (Text(v, "name"), Text(v, "value"))));
        Assert.Equal("A default user opens the export link directly.", Text(checks[0], "explanation"));
        Assert.Contains("(check-sat)", Text(checks[0], "script"), StringComparison.Ordinal);

        // Browser QA gets the case, as long as the code is the same.
        var found = Assert.Single(await s.Get<IFormalVerification>().CounterexamplesAsync(s.Ticket));
        Assert.Equal("premium = false, exported = true. A default user opens the export link directly.", found.Case);
        await File.WriteAllTextAsync(Path.Combine(s.Env.Repo.Path, "export.ts"), "changed");
        Assert.True((await GetAsync(s)).GetProperty("run").GetProperty("stale").GetBoolean());
        Assert.Empty(await s.Get<IFormalVerification>().CounterexamplesAsync(s.Ticket));

        // The agent can only read, and its place is free again.
        var args = s.Env.Claude.Log().Select(e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList()).Single(a => a.Contains("--json-schema"));
        Assert.Equal("Read,Grep,Glob", args[args.IndexOf("--tools") + 1]);
        Assert.Equal(0, (await s.Get<KanbanShift.Modules.Sessions.Contracts.IAgentSlotCoordinator>().GetSnapshotAsync()).ActiveTotal);
    }

    [Fact]
    public async Task A_corrected_model_keeps_a_note_about_its_first_counterexample()
    {
        await using var s = await SetupAsync();
        WorkflowTests.Script(s.Env.Claude,
            Answer("Write the formal checks", Check("Export", "sat sat")),
            Answer("Z3 checked your models", Check("Export", "sat unsat", "The route checks the plan first (routes.ts:8).")));

        await StartAsync(s);
        var check = Assert.Single((await WaitEndAsync(s)).GetProperty("checks").EnumerateArray());

        Assert.Equal("holds", Text(check, "result"));
        Assert.Equal("The AI corrected its model after this counterexample: premium = false, exported = true.", Text(check, "note"));
    }

    [Fact]
    public async Task A_model_that_proves_nothing_is_never_a_pass()
    {
        await using var s = await SetupAsync();
        object[] checks =
        [
            Check("Contradiction", "unsat unsat"),
            Check("Error", "(error)"),
            Check("Slow", "sat unknown"),
            Check("Command", "sat unsat", claim: "true) (check-sat) (exit"),
        ];
        WorkflowTests.Script(s.Env.Claude, Answer("Write the formal checks", checks), Answer("Z3 checked your models", checks));

        await StartAsync(s);
        var run = await WaitEndAsync(s);

        Assert.Equal(["invalid", "invalid", "unknown", "invalid"], run.GetProperty("checks").EnumerateArray().Select(c => Text(c, "result")));
        Assert.All(run.GetProperty("checks").EnumerateArray(), c => Assert.NotNull(Text(c, "note")));
    }

    [Fact]
    public async Task A_run_can_be_cancelled_and_a_second_one_is_refused()
    {
        await using var s = await SetupAsync();
        WorkflowTests.Script(s.Env.Claude, new
        {
            text = "Reading.",
            afterStreamDelayMs = 60_000,
        });

        await StartAsync(s);
        Assert.Equal("formal_running", Text(await StartAsync(s, HttpStatusCode.Conflict), "code"));
        var cancelled = await s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Ticket}/formal/cancel");

        Assert.Equal("cancelled", Text(cancelled.GetProperty("run"), "status"));
        Assert.Equal(0, (await s.Get<KanbanShift.Modules.Sessions.Contracts.IAgentSlotCoordinator>().GetSnapshotAsync()).ActiveTotal);
    }

    [Fact]
    public async Task A_failed_agent_and_a_ticket_without_workspace_are_reported()
    {
        await using var s = await SetupAsync();
        WorkflowTests.Script(s.Env.Claude, new
        {
            exitCode = 3,
        });
        await StartAsync(s);
        var run = await WaitEndAsync(s);
        Assert.Equal("failed", Text(run, "status"));
        Assert.NotNull(Text(run, "detail"));

        await s.Get<SqliteDatabase>().WriteAsync((c, tx) => c.ExecuteAsync("UPDATE ticket_workflow SET workspace_path = NULL", transaction: tx));
        Assert.Equal("no_workspace", Text(await StartAsync(s, HttpStatusCode.Conflict), "code"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task It_starts_with_the_testing_step_only_when_the_project_wants_that(bool automatic)
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{env.ProjectId}/formal/settings", new
        {
            automatic,
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "check",
            command = TestOs.Command("if not exist login.txt exit /b 1"),
            timeoutSeconds = 30,
            required = true,
        });
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new
            {
                match = "Current step: Implement.",
                structured = new { summary = "Added the form.", filesChanged = new[] { "login.txt" } },
                writeFiles = new Dictionary<string, string> { ["login.txt"] = "form" },
            },
            new { match = "Current step: CodeReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            Answer("Write the formal checks", Check("Export", "sat unsat")));
        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        await WorkflowTests.WaitAsync(env, "done/idle");

        await using var c = await env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync();
        Assert.Equal(automatic ? 1 : 0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM formal_runs"));
    }

    [Theory]
    [InlineData("(declare-const a Bool)", "(assert a)", "(=> a a)", true)]
    [InlineData("(declare-const |a (b| Bool) ; (exit)", "(assert |a (b|)", "|a (b|", true)]
    [InlineData("(set-option :regular-output-channel \"C:/x\")", "", "true", false)]
    [InlineData("", "(assert true) (get-info :all)", "true", false)]
    [InlineData("", "", "(assert false)", false)]
    [InlineData("", "", "true) (exit", false)]
    [InlineData("", "", "true false", false)]
    [InlineData("(declare-const a Bool", "", "a", false)]
    public void Only_declarations_and_assertions_reach_the_solver(string declarations, string assumptions, string claim, bool allowed) =>
        Assert.Equal(allowed, SmtScript.Problem(declarations, assumptions, claim) is null);

    [Fact]
    public void Extract_checks_the_hash_and_takes_only_the_solver()
    {
        var root = Directory.CreateTempSubdirectory("ks-z3-").FullName;
        try
        {
            var archive = Path.Combine(root, "z3.zip");
            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                foreach (var name in new[] { "z3/bin/" + TestOs.Exe("z3"), "z3/bin/vcruntime140.dll", "z3/bin/libz3.dll", "z3/LICENSE.txt", "z3/bin/python/evil.py" })
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write(name);
                }
            }

            Assert.Throws<InvalidDataException>(() => Z3.Extract(archive, Path.Combine(root, "refused")));
            Assert.False(Directory.Exists(Path.Combine(root, "refused")));

            Z3.Extract(archive, Path.Combine(root, "z3"), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archive))));
            Assert.Equal(["LICENSE.txt", "vcruntime140.dll", TestOs.Exe("z3")], Directory.GetFiles(Path.Combine(root, "z3")).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_solver_of_the_installer_needs_no_download()
    {
        await using var s = await SetupAsync();
        using var temp = new TempDir();
        var app = Path.Combine(temp.Path, "app");
        var folder = Directory.CreateDirectory(Path.Combine(app, "tools", "z3", Z3.Version)).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, TestOs.Exe("z3")), "");

        using var without = new Z3(new FormalVerificationOptions(), temp.AppPaths, new BundledTools(null), s.Get<ProcessLauncher>(), NullLogger<Z3>.Instance);
        using var with = new Z3(new FormalVerificationOptions(), temp.AppPaths, new BundledTools(app), s.Get<ProcessLauncher>(), NullLogger<Z3>.Instance);

        Assert.Equal((false, true), (without.IsInstalled, with.IsInstalled));
    }

    [Fact]
    public async Task The_real_solver_proves_and_refutes()
    {
        var path = Environment.GetEnvironmentVariable("KANBANSHIFT_Z3");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Set KANBANSHIFT_Z3 to a z3.exe.");
        await using var s = await SetupAsync();
        using var solver = new Z3(new FormalVerificationOptions
        {
            SolverPath = path,
        }, s.Get<AppPaths>(), new BundledTools(null), s.Get<ProcessLauncher>(), NullLogger<Z3>.Instance);
        const string Declarations = "(declare-datatypes ((Role 0)) (((Default) (Premium))))\n(declare-const role Role)\n(declare-const rows Int)\n(declare-const allowed Bool)";
        var ct = TestContext.Current.CancellationToken;

        var holds = await solver.CheckAsync(Declarations, "(assert (= allowed (and (= role Premium) (<= rows 100))))", "(=> allowed (<= rows 100))", ct);
        var violated = await solver.CheckAsync(Declarations, "(assert (= allowed (<= rows (- 5)))) (assert (= role Default))", "(=> allowed (= role Premium))", ct);
        var contradiction = await solver.CheckAsync(Declarations, "(assert allowed) (assert (not allowed))", "false", ct);
        var broken = await solver.CheckAsync(Declarations, "(assert missing)", "true", ct);

        Assert.Equal(("holds", "violated", "invalid", "invalid"), (holds.Result, violated.Result, contradiction.Result, broken.Result));
        var values = violated.Values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        Assert.Equal(("Default", "true"), (values["role"], values["allowed"]));
        Assert.True(int.Parse(values["rows"], CultureInfo.InvariantCulture) <= -5);
        Assert.Contains("missing", broken.Problem, StringComparison.Ordinal);
    }
}
