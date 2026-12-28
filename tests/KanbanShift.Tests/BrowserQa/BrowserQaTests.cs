using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.BrowserQa;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>Browser QA (D36) with the fake Claude CLI, a fake Playwright CLI and a small web app that the start command runs.</summary>
public sealed partial class BrowserQaTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);

    private sealed record Setup(SessionsTests.Env Env, FakeAgent Playwright, int Port) : IAsyncDisposable
    {
        public string Ticket => Env.Tickets[0];

        public string Url => $"http://127.0.0.1:{Port}/";

        public string Command => $"\"{Playwright.Exe}\" --serve {Port}";

        /// <summary>The background process of every browser that a run opened.</summary>
        public int[] Daemons => [.. File.ReadAllLines(Path.Combine(Playwright.Dir, "fake-daemons.txt")).Select(l => int.Parse(l, CultureInfo.InvariantCulture))];

        public SqliteDatabase Db => Env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();

        public async ValueTask DisposeAsync()
        {
            await Env.DisposeAsync();
            Playwright.Dispose();
        }
    }

    private static async Task<Setup> SetupAsync(object? state = null, bool configure = true, BrowserQaOptions? options = null)
    {
        var playwright = FakeAgent.Create(ProviderKind.ClaudeCode, state ?? new { });
        var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc, configure: s => s.AddSingleton(new BrowserQaOptions
        {
            CliPath = playwright.Exe,
            BrowserChannel = "msedge",
            TimeLimit = options?.TimeLimit,
            AppStartTimeout = options?.AppStartTimeout ?? TimeSpan.FromSeconds(30),
        }));
        var setup = new Setup(env, playwright, FreePort());
        await setup.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT OR REPLACE INTO ticket_workflow(ticket_id, project_id, col, substate, workspace_path, updated_at)
            VALUES (@ticket, @project, 'done', 'idle', @path, 1)
            """, new
            {
                ticket = setup.Ticket,
                project = env.ProjectId,
                path = env.Repo.Path,
            }, tx));
        if (configure)
        {
            await SaveAsync(setup, setup.Command, setup.Url);
        }

        return setup;
    }

    /// <summary>
    /// The app is gone when its port stays closed. Windows itself can accept one more connection for some milliseconds after the process has ended.
    /// </summary>
    private static async Task AssertStoppedAsync(Uri url)
    {
        for (var attempt = 0; await QaApp.AnswersAsync(url, CancellationToken.None); attempt++)
        {
            Assert.True(attempt < 20, $"The app still answers at {url}.");
            await Task.Delay(100);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<List<JsonElement>> ApplicationsAsync(Setup s) =>
        [.. (await s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{s.Env.ProjectId}/qa")).GetProperty("applications").EnumerateArray()];

    /// <summary>Saves the application "App", or changes the start command and address of the one that exists.</summary>
    private static async Task<JsonElement> SaveAsync(Setup s, string command, string url, bool approved = true, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = new
        {
            name = "App",
            startCommand = command,
            url,
            approved,
        };
        return await ApplicationsAsync(s) is [var app, ..]
            ? await s.Env.Ctx.JsonAsync(HttpMethod.Put, $"/api/qa/applications/{app.GetProperty("id").GetString()}", body, expected)
            : await AddAsync(s, body, expected);
    }

    private static Task<JsonElement> AddAsync(Setup s, object body, HttpStatusCode expected = HttpStatusCode.OK) =>
        s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{s.Env.ProjectId}/qa/applications", body, expected);

    /// <summary>Tests every application with all its accounts, or as a guest when it has none.</summary>
    private static async Task<JsonElement> RunAsync(Setup s, HttpStatusCode expected = HttpStatusCode.OK, string? instructions = null, bool guest = false) =>
        await s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Ticket}/qa/run", new
        {
            applications = (await ApplicationsAsync(s)).Select(a => new
            {
                id = a.GetProperty("id").GetString(),
                accountIds = a.GetProperty("accounts").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray(),
                guest = guest || a.GetProperty("accounts").GetArrayLength() == 0,
            }).ToArray(),
            instructions,
        }, expected);

    private static string? Code(JsonElement e) => e.TryGetProperty("code", out var code) ? code.GetString() : null;

    private static async Task<JsonElement> WaitAsync(Setup s, Func<JsonElement, bool> done)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement run = default;
        while (DateTime.UtcNow < deadline)
        {
            run = (await s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{s.Ticket}/qa")).GetProperty("run");
            if (done(run))
            {
                return run;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("The QA run never got there. Last: " + run.GetRawText());
    }

    private static Task<JsonElement> WaitEndAsync(Setup s) => WaitAsync(s, r => r.GetProperty("status").GetString() != "running");

    private static object Call(string name, object? arguments = null) => new
    {
        name,
        arguments = arguments ?? new { },
    };

    private static object Bug(string? criterion = "AC-2", string? screenshot = "screenshot-01.png") => new
    {
        title = "No message for a wrong password",
        severity = "high",
        criterion,
        steps = new[] { "Open the sign-in page", "Enter a wrong password", "Choose Sign in" },
        expected = "An error message",
        actual = "Nothing happens, password=hunter2hunter2",
        screenshot,
    };

    private static object Finish(params (string Id, string Result)[] criteria) => new
    {
        summary = "Tested the sign-in page.",
        criteria = criteria.Select(c => new { id = c.Id, result = c.Result }).ToArray(),
    };

    private static void ScriptMcp(Setup s, params object[] calls) => WorkflowTests.Script(s.Env.Claude, new
    {
        text = "Done.",
        mcp = calls,
    });

    private static List<JsonObject> Answers(Setup s)
    {
        var path = Path.Combine(s.Env.Claude.Dir, "fake-events.jsonl");
        return File.Exists(path)
            ? [.. File.ReadAllLines(path).Select(l => JsonNode.Parse(l)!["payload"]!.AsObject())]
            : [];
    }

    private static List<string[]> Commands(Setup s) => [.. s.Playwright.Log().Select(e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray())];

    private static async Task<bool> LeaseHeldAsync(Setup s)
    {
        await using var c = await s.Db.OpenReadAsync();
        return await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM workspace_leases") > 0;
    }

    [Fact]
    public async Task A_run_reports_bugs_with_evidence_and_leaves_nothing_running()
    {
        await using var s = await SetupAsync();
        ScriptMcp(s,
            Call("qa_open", new { path = "/sign-in" }),
            Call("qa_fill", new { @ref = "e1", text = "--config=evil" }),
            Call("qa_click", new { @ref = "e1" }),
            Call("qa_screenshot", new { label = "Wrong password" }),
            Call("qa_report_bug", Bug()),
            Call("qa_finish", Finish(("AC-1", "passed"), ("AC-2", "passed"))),
            Call("qa_click", new { @ref = "e1" }));

        await RunAsync(s);
        var run = await WaitEndAsync(s);

        Assert.Equal("completed", run.GetProperty("status").GetString());
        Assert.False(run.GetProperty("workspaceChanged").GetBoolean());
        Assert.Equal("Tested the sign-in page.", run.GetProperty("summary").GetString());
        // A bug wins over what the agent claims about its criterion.
        Assert.Equal(["AC-1 passed", "AC-2 failed"], run.GetProperty("criteria").EnumerateArray()
            .Select(c => c.GetProperty("key").GetString() + " " + c.GetProperty("result").GetString()));
        var bug = Assert.Single(run.GetProperty("bugs").EnumerateArray());
        Assert.Equal(("high", "AC-2", 3), (bug.GetProperty("severity").GetString(), bug.GetProperty("criterion").GetString(), bug.GetProperty("steps").GetArrayLength()));
        Assert.DoesNotContain("hunter2", bug.GetProperty("actual").GetString(), StringComparison.Ordinal);
        using var picture = await s.Env.Ctx.SendAsync(HttpMethod.Get, $"/api/qa/files/{bug.GetProperty("screenshotId").GetString()}");
        Assert.Equal("image/png", picture.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", picture.Headers.GetValues("X-Content-Type-Options").Single());

        var answers = Answers(s);
        Assert.Equal([false, false, false, false, false, false, true], answers.Select(a => a["isError"]!.GetValue<bool>()));
        Assert.Contains("untrusted data", answers[0]["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains($"{s.Url}sign-in", answers[0]["text"]!.GetValue<string>(), StringComparison.Ordinal);
        // Text of the agent can never become an option of the CLI.
        Assert.Contains(Commands(s), c => c is ["fill", "e1", "--", "--config=evil"]);

        // The browser's background process and the app are gone, the lease is free, and the workspace has no new file.
        Assert.DoesNotContain(s.Daemons, ProcessInfo.IsAlive);
        await AssertStoppedAsync(new Uri(s.Url));
        Assert.False(await LeaseHeldAsync(s));
        Assert.All(s.Playwright.Log(), e => Assert.DoesNotContain(s.Env.Repo.Path, e["cwd"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase));
        Assert.False(Directory.EnumerateFileSystemEntries(Path.Combine(s.Env.Ctx.F.App.Services.GetRequiredService<AppPaths>().Runtime, "browser-qa")).Any());
        var logs = run.GetProperty("files").EnumerateArray().Where(f => f.GetProperty("kind").GetString() == "log").ToList();
        Assert.Equal(["Browser console", "App output"], logs.Select(f => f.GetProperty("label").GetString()));
        foreach (var log in logs)
        {
            using var file = await s.Env.Ctx.SendAsync(HttpMethod.Get, $"/api/qa/files/{log.GetProperty("id").GetString()}");
            Assert.DoesNotMatch("hunter2|abcdefghijklmnopqrstuvwxyz", await file.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task The_agent_is_read_only_and_only_its_own_step_has_the_browser_tools()
    {
        await using var s = await SetupAsync();
        ScriptMcp(s, Call("qa_finish", Finish()));
        await RunAsync(s);
        await WaitEndAsync(s);

        var args = s.Env.Claude.Log().Select(e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList()).Single(a => a.Contains("--allowedTools"));
        Assert.Equal("Read,Grep,Glob", args[args.IndexOf("--tools") + 1]);
        Assert.Equal("dontAsk", args[args.IndexOf("--permission-mode") + 1]);
        Assert.All(args[args.IndexOf("--allowedTools") + 1].Split(','), t => Assert.StartsWith("mcp__kanbanshift__qa_", t, StringComparison.Ordinal));
        var brief = args[args.IndexOf("--append-system-prompt") + 1];
        Assert.Contains("# Skill: drive the browser", brief, StringComparison.Ordinal);
        Assert.Contains("# Skill: test a ticket like a user", brief, StringComparison.Ordinal);
        Assert.Contains("AC-1: User can sign in with email and password", brief, StringComparison.Ordinal);

        var proxy = s.Env.Ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        var other = proxy.Grant("another-session", s.Env.ProjectId, s.Ticket, "codeReview", "claude_code");
        Assert.Empty(other.StepTools);
        await using var client = await McpProxyTests.ConnectAgentAsync(other);
        Assert.DoesNotContain(await client.ListToolsAsync(), t => t.Name.StartsWith("qa_", StringComparison.Ordinal));
        Assert.True((await client.CallToolAsync("qa_open", new Dictionary<string, object?> { ["path"] = "/" })).IsError);
        // A QA token without a run in progress cannot use a browser either.
        await using var stale = await McpProxyTests.ConnectAgentAsync(proxy.Grant("old-session", s.Env.ProjectId, s.Ticket, "browserQa", "claude_code"));
        Assert.True((await stale.CallToolAsync("qa_open", new Dictionary<string, object?> { ["path"] = "/" })).IsError);
    }

    [Fact]
    public async Task Arguments_that_leave_the_app_or_the_allowed_commands_are_refused()
    {
        await using var s = await SetupAsync();
        ScriptMcp(s,
            Call("qa_open", new { path = "https://example.com/" }),
            Call("qa_open", new { path = "//example.com/" }),
            Call("qa_open", new { path = "/\\example.com" }),
            Call("qa_open", new { path = "file:///C:/Windows/win.ini" }),
            Call("qa_click", new { @ref = "--config=x" }),
            Call("qa_press", new { key = "--help" }),
            Call("qa_resize", new { width = 99999, height = 600 }),
            Call("qa_report_bug", Bug(criterion: "AC-9")),
            Call("qa_report_bug", Bug(screenshot: "..\\secret.png")),
            Call("qa_click", new { @ref = "e99" }),
            Call("eval", new { func = "1" }));

        await RunAsync(s);
        var run = await WaitEndAsync(s);

        var answers = Answers(s);
        Assert.Equal(11, answers.Count);
        Assert.True(answers[^1]["denied"]!.GetValue<bool>());
        Assert.All(answers.SkipLast(1), a => Assert.True(a["isError"]!.GetValue<bool>()));
        Assert.Contains("Ref e99 not found", answers[9]["text"]!.GetValue<string>(), StringComparison.Ordinal);
        // Only the start of the run and the last click reached the CLI; the last goto opened the app.
        Assert.Equal(["open", "goto", "goto", "click", "--raw", "close"], Commands(s).Select(c => c[0]));
        // Without qa_finish there is no result, so this is never "no bugs found".
        Assert.Equal(("failed", "no_result"), (run.GetProperty("status").GetString(), run.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task A_browser_that_can_reach_another_address_is_not_used()
    {
        await using var s = await SetupAsync(new { leak = true });
        await RunAsync(s);
        var run = await WaitEndAsync(s);

        Assert.Equal(("failed", "not_isolated"), (run.GetProperty("status").GetString(), run.GetProperty("code").GetString()));
        Assert.DoesNotContain(s.Env.Claude.Log(), e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--append-system-prompt"));
        Assert.DoesNotContain(s.Daemons, ProcessInfo.IsAlive);
    }

    [Fact]
    public async Task Cancel_stops_the_agent_the_browser_and_the_app_and_keeps_reported_bugs()
    {
        await using var s = await SetupAsync();
        WorkflowTests.Script(s.Env.Claude, new
        {
            text = "Still testing.",
            mcp = new[] { Call("qa_report_bug", Bug(screenshot: null)) },
            afterStreamDelayMs = 60_000,
        });
        await RunAsync(s);
        await WaitAsync(s, r => r.GetProperty("bugs").GetArrayLength() == 1);
        Assert.True(await LeaseHeldAsync(s));
        Assert.Equal("qa_running", Code(await RunAsync(s, HttpStatusCode.Conflict)));

        var after = await s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Ticket}/qa/cancel");

        var run = after.GetProperty("run");
        Assert.Equal("cancelled", run.GetProperty("status").GetString());
        Assert.Single(run.GetProperty("bugs").EnumerateArray());
        Assert.DoesNotContain(s.Daemons, ProcessInfo.IsAlive);
        await AssertStoppedAsync(new Uri(s.Url));
        Assert.False(await LeaseHeldAsync(s));
        var session = Assert.Single((await s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{s.Ticket}/sessions")).EnumerateArray());
        Assert.Equal("cancelled", session.GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_time_limit_ends_a_run()
    {
        await using var s = await SetupAsync(options: new BrowserQaOptions
        {
            TimeLimit = TimeSpan.FromSeconds(12),
        });
        WorkflowTests.Script(s.Env.Claude, new
        {
            text = "Still testing.",
            afterStreamDelayMs = 60_000,
        });
        await RunAsync(s);
        var run = await WaitEndAsync(s);

        Assert.Equal(("failed", "time_limit"), (run.GetProperty("status").GetString(), run.GetProperty("code").GetString()));
        Assert.False(await LeaseHeldAsync(s));
    }

    [Fact]
    public async Task A_run_that_changed_the_workspace_says_so_and_is_not_a_clean_result()
    {
        await using var s = await SetupAsync();
        WorkflowTests.Script(s.Env.Claude, new
        {
            text = "Done.",
            mcp = new[] { Call("qa_finish", Finish(("AC-1", "passed"))) },
            writeFiles = new Dictionary<string, string>
            {
                ["left-behind.txt"] = "x",
            },
            afterStreamDelayMs = 0,
        });
        await RunAsync(s);
        var run = await WaitEndAsync(s);

        Assert.True(run.GetProperty("workspaceChanged").GetBoolean());
        // AC-2 has no result, so it is not counted as tested.
        Assert.Equal("notTested", run.GetProperty("criteria")[1].GetProperty("result").GetString());
        var source = s.Env.Ctx.F.App.Services.GetServices<IEvidenceSource>().Single(e => e.Kind == "qa");
        Assert.Equal("stale", Assert.Single(await source.ListRunsAsync()).Result);
    }

    [Fact]
    public async Task The_app_must_be_started_by_the_run_itself()
    {
        await using var s = await SetupAsync();
        using (var other = new TcpListener(IPAddress.Loopback, s.Port))
        {
            other.Start();
            await RunAsync(s);
            Assert.Equal("port_in_use", Code(await WaitEndAsync(s)));
        }

        await SaveAsync(s, OperatingSystem.IsWindows() ? "cmd /c exit 3" : "exit 3", s.Url);
        await RunAsync(s);
        var run = await WaitEndAsync(s);
        Assert.Equal("app_failed", Code(run));
        Assert.Contains("exit code 3", run.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, run.GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task Setup_is_checked_before_anything_starts()
    {
        await using var s = await SetupAsync(configure: false);
        Assert.Equal("not_configured", Code(await RunAsync(s, HttpStatusCode.Conflict)));
        Assert.Equal("not_approved", Code(await SaveAsync(s, s.Command, s.Url, approved: false, HttpStatusCode.BadRequest)));
        foreach (var url in new[] { "http://example.com:80", "http://192.168.1.10:3000", "file:///C:/x", "http://user:pass@localhost:3000", "localhost" })
        {
            Assert.Equal("invalid", Code(await SaveAsync(s, s.Command, url, expected: HttpStatusCode.BadRequest)));
        }

        Assert.Equal("own_port", Code(await SaveAsync(s, s.Command, s.Env.Ctx.F.Origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal), expected: HttpStatusCode.BadRequest)));
        Assert.Equal("forbidden_command", Code(await SaveAsync(s, "git push origin main", s.Url, expected: HttpStatusCode.BadRequest)));

        await SaveAsync(s, s.Command, s.Url);
        var leases = s.Env.Ctx.F.App.Services.GetRequiredService<KanbanShift.Modules.Sessions.Contracts.IWorkspaceLeases>();
        await leases.TryAcquireAsync(s.Env.Repo.Path, "verification", "someone-else", s.Ticket);
        Assert.Equal("workspace_busy", Code(await RunAsync(s, HttpStatusCode.Conflict)));
        await leases.ReleaseAsync("someone-else");
        await s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Ticket}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "[slow] hello",
        });
        Assert.Equal("ticket_busy", Code(await RunAsync(s, HttpStatusCode.Conflict)));

        var setup = (await s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{s.Ticket}/qa")).GetProperty("setup");
        Assert.Equal(["Claude Code", "Codex"], setup.GetProperty("providers").EnumerateArray().Where(p => p.GetProperty("available").GetBoolean()).Select(p => p.GetProperty("name").GetString()));
        Assert.All(setup.GetProperty("providers").EnumerateArray().Where(p => !p.GetProperty("available").GetBoolean()),
            p => Assert.NotEmpty(p.GetProperty("reason").GetString()!));
        Assert.Empty(Commands(s));
    }

    [Fact]
    public async Task An_agent_that_is_not_ready_cannot_be_chosen()
    {
        await using var s = await SetupAsync();
        var app = Assert.Single(await ApplicationsAsync(s));
        var refused = await s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Ticket}/qa/run", new
        {
            applications = new[] { new { id = app.GetProperty("id").GetString(), guest = true } },
            provider = "geminiCli",
        }, HttpStatusCode.Conflict);
        Assert.Equal("agent_unavailable", Code(refused));
    }

    [Fact]
    public async Task Qa_files_are_counted_and_deleted_by_the_evidence_page()
    {
        await using var s = await SetupAsync();
        ScriptMcp(s, Call("qa_screenshot", new { label = "Page" }), Call("qa_report_bug", Bug()), Call("qa_finish", Finish()));
        await RunAsync(s);
        await WaitEndAsync(s);

        var entry = Assert.Single((await s.Env.Ctx.JsonAsync(HttpMethod.Get, "/api/evidence")).GetProperty("entries").EnumerateArray());
        Assert.Equal(("qa", "bugs", 3, 1), (entry.GetProperty("kind").GetString(), entry.GetProperty("result").GetString(), entry.GetProperty("files").GetInt32(),
            entry.GetProperty("runNumber").GetInt32()));
        await s.Env.Ctx.JsonAsync(HttpMethod.Post, "/api/evidence/delete", new
        {
            keys = new[] { entry.GetProperty("key").GetString() },
            files = 3,
            sizeBytes = entry.GetProperty("sizeBytes").GetInt64(),
        });

        var run = (await s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{s.Ticket}/qa")).GetProperty("run");
        Assert.All(run.GetProperty("files").EnumerateArray(), f => Assert.True(f.GetProperty("deleted").GetBoolean()));
        var bug = Assert.Single(run.GetProperty("bugs").EnumerateArray());
        await s.Env.Ctx.JsonAsync(HttpMethod.Get, $"/api/qa/files/{bug.GetProperty("screenshotId").GetString()}", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Removing_the_ticket_during_a_run_stops_it_and_leaves_no_files()
    {
        await using var s = await SetupAsync();
        WorkflowTests.Script(s.Env.Claude, new
        {
            text = "Still testing.",
            mcp = new[] { Call("qa_screenshot", new { label = "Page" }), Call("qa_report_bug", Bug()) },
            afterStreamDelayMs = 60_000,
        });
        await RunAsync(s);
        await WaitAsync(s, r => r.GetProperty("bugs").GetArrayLength() == 1);

        using var removed = await s.Env.Ctx.SendAsync(HttpMethod.Delete, $"/api/tickets/{s.Ticket}");

        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.DoesNotContain(s.Daemons, ProcessInfo.IsAlive);
        Assert.False(await LeaseHeldAsync(s));
        var root = s.Env.Ctx.F.App.Services.GetRequiredService<IEvidenceStore>().Root;
        Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_run_that_was_open_when_KanbanShift_closed_is_interrupted_at_the_next_start()
    {
        await using var s = await SetupAsync();
        await s.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            "INSERT INTO qa_runs(id, ticket_id, project_id, status, phase, revision, url, started_at) VALUES ('old', @ticket, @project, 'running', 'testing', 1, 'http://localhost', 1)", new
            {
                ticket = s.Ticket,
                project = s.Env.ProjectId,
            }, tx));

        await s.Env.Ctx.F.App.Services.GetRequiredService<BrowserQaService>().StartAsync(CancellationToken.None);

        var run = await WaitEndAsync(s);
        Assert.Equal("interrupted", run.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("/orders?open=1", "http://localhost:5173/orders?open=1")]
    [InlineData("/", "http://localhost:5173/")]
    [InlineData("/a/../../b", "http://localhost:5173/b")]
    [InlineData("//evil.example", null)]
    [InlineData("/\\evil.example", null)]
    [InlineData("http://localhost:5174/", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("", null)]
    public void A_path_always_stays_on_the_origin_of_the_app(string path, string? expected)
    {
        var ok = QaAddress.TryResolve(new Uri("http://localhost:5173/start"), path, out var url);
        Assert.Equal(expected, ok ? url.AbsoluteUri : null);
    }

    [Fact]
    public async Task Closing_a_browser_waits_until_its_processes_are_gone()
    {
        await using var env = await SessionsTests.SetupAsync();
        using var temp = new TempDir();
        using var cli = FakeAgent.Create(ProviderKind.ClaudeCode);
        var url = new Uri($"http://127.0.0.1:{FreePort()}/");
        var folder = Path.Combine(temp.Path, "qa");
        await using var browser = new PlaywrightBrowser(env.Ctx.F.App.Services.GetRequiredService<ProcessLauncher>(), new PlaywrightCommand(cli.Exe, [], null), "msedge",
            new Dictionary<string, string>(), url, [url], new Dictionary<string, string>(), folder, "ks-close", TimeSpan.FromSeconds(60));
        var config = Assert.Single(Directory.GetFiles(folder, "cli.config*"));
        for (var i = 0; i < 5; i++)
        {
            var opened = await browser.RunAsync(["open", "--config=" + config], CancellationToken.None);
            Assert.True(opened.Ok, opened.Output);
        }

        // With the start time: another test can get the id of a process that ended.
        var processes = browser.ProcessIds().Select(id => (Id: id, Started: ProcessInfo.CreationTimeUtcTicks(id))).Where(p => p.Started is not null).ToList();
        Assert.True(processes.Count >= 5);

        await browser.DisposeAsync();

        Assert.DoesNotContain(processes, p => ProcessInfo.CreationTimeUtcTicks(p.Id) == p.Started);
    }

    private static string RefOf(string snapshot, string role) =>
        Regex.Match(snapshot, role + @".*\[ref=([a-z0-9]+)\]").Groups[1].Value;

    /// <summary>
    /// Opt in with KANBANSHIFT_PLAYWRIGHT_CLI = the path of an installed playwright-cli.js. No agent and no network outside loopback, except for
    /// the download of Chromium.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData(PlaywrightLocator.Chromium)]
    public async Task The_real_playwright_cli_stays_on_the_app_and_dies_with_the_run(string? channel)
    {
        var script = Environment.GetEnvironmentVariable("KANBANSHIFT_PLAYWRIGHT_CLI");
        if (string.IsNullOrEmpty(script))
        {
            Assert.Skip("Opt in with KANBANSHIFT_PLAYWRIGHT_CLI=<path of playwright-cli.js>.");
        }

        await using var env = await SessionsTests.SetupAsync();
        using var temp = new TempDir();
        using var app = FakeAgent.Create(ProviderKind.ClaudeCode);
        var url = new Uri($"http://127.0.0.1:{FreePort()}/");
        var launcher = env.Ctx.F.App.Services.GetRequiredService<ProcessLauncher>();
        await using var server = await QaApp.StartAsync(launcher, $"\"{app.Exe}\" --serve {url.Port}", temp.Path, new Dictionary<string, string>(), CancellationToken.None);
        await server.WaitUntilReadyAsync(url, TimeSpan.FromSeconds(20), CancellationToken.None);
        var options = new BrowserQaOptions
        {
            CliPath = script,
            BrowserChannel = channel,
        };
        var locator = new PlaywrightLocator(options, temp.AppPaths, new BundledTools(null));
        using var cli = new PlaywrightInstaller(locator, options, launcher, new SecretRedactor(), NullLogger<PlaywrightInstaller>.Instance);
        using var browsers = new QaBrowserInstaller(locator, cli, options, launcher, new SecretRedactor(), temp.AppPaths);
        var name = await browsers.EnsureAsync(CancellationToken.None);
        Assert.Equal(channel ?? name, name);
        var folder = Path.Combine(temp.Path, "qa");
        var browser = new PlaywrightBrowser(launcher, locator.Find()!, name, locator.BrowserEnvironment, url, [url], new Dictionary<string, string>
        {
            ["PASSWORD_1"] = "correct horse battery",
        }, folder, "ks-live", TimeSpan.FromSeconds(60));
        int[] processes;
        try
        {
            await browser.OpenAsync(CancellationToken.None);
            processes = browser.ProcessIds();
            Assert.NotEmpty(processes);
            var snapshot = await browser.RunAsync(["--raw", "snapshot"], CancellationToken.None);
            Assert.True(snapshot.Ok, snapshot.Output);
            // Every command that a tool uses, with the refs of a real snapshot.
            foreach (var command in new string[][]
            {
                ["fill", RefOf(snapshot.Output, "textbox"), "--", "--config=evil"],
                ["select", RefOf(snapshot.Output, "combobox"), "--", "Blue"],
                ["check", RefOf(snapshot.Output, "checkbox")],
                ["uncheck", RefOf(snapshot.Output, "checkbox")],
                ["hover", RefOf(snapshot.Output, "button")],
                ["press", "Tab"],
                ["resize", "400", "700"],
                ["click", RefOf(snapshot.Output, "button")],
                ["dialog-accept"],
            })
            {
                var done = await browser.RunAsync(command, CancellationToken.None);
                Assert.True(done.Ok, string.Join(' ', command) + ": " + done.Output);
            }

            Assert.Contains("--config=evil", (await browser.RunAsync(["--raw", "snapshot"], CancellationToken.None)).Output, StringComparison.Ordinal);
            // The CLI types the password when it gets the name, and never prints the password.
            var signIn = await browser.RunAsync(["fill", RefOf(snapshot.Output, "textbox"), "--", "PASSWORD_1"], CancellationToken.None);
            var filled = await browser.RunAsync(["--raw", "snapshot"], CancellationToken.None);
            Assert.True(signIn.Ok, signIn.Output);
            Assert.Contains("<secret>PASSWORD_1</secret>", filled.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("correct horse", signIn.Output + filled.Output, StringComparison.Ordinal);
            Assert.True((await browser.RunAsync(["goto", url + "second"], CancellationToken.None)).Ok);
            Assert.True((await browser.RunAsync(["go-back"], CancellationToken.None)).Ok);
            var picture = await browser.RunAsync(["screenshot", "--filename=screenshot-01.png"], CancellationToken.None);
            Assert.True(picture.Ok, picture.Output);
            Assert.True(File.Exists(Path.Combine(folder, "screenshot-01.png")));
            Assert.False((await browser.RunAsync(["goto", "https://example.com/"], CancellationToken.None)).Ok);
            Assert.False((await browser.RunAsync(["goto", $"http://localhost:{url.Port}/"], CancellationToken.None)).Ok);
            Assert.False((await browser.RunAsync(["click", "e999"], CancellationToken.None)).Ok);
            foreach (var command in new[] { "console", "requests" })
            {
                var output = await browser.RunAsync(["--raw", command], CancellationToken.None);
                Assert.True(output.Ok, output.Output);
            }
        }
        finally
        {
            // Without "close": only the Job Object ends the background process and the browser.
            browser.CloseJob();
        }

        var watch = Stopwatch.StartNew();
        while (processes.Any(ProcessInfo.IsAlive) && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(100);
        }

        Assert.DoesNotContain(processes, ProcessInfo.IsAlive);
    }
}
