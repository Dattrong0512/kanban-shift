using System.Diagnostics;
using System.Text.Json;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

public sealed class BrowserWorkflowTest
{
    [Fact]
    public async Task Browser_imports_and_delivers_a_ticket_without_pushing()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_E2E") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_E2E=1 after building web and installing Playwright Chromium.");
        }

        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        env.Ctx.Fake.AddIssue("PROJ-2", "Add email validation", WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification",
            new { name = "check", command = TestOs.Command("if not exist login.txt exit /b 1"), timeoutSeconds = 30, required = true });
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = Plan },
            new { match = "Current step: PlanReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new
            {
                match = "Current step: Implement.",
                structured = new { summary = "Added the form.", filesChanged = new[] { "login.txt" } },
                writeFiles = new Dictionary<string, string> { ["login.txt"] = "validate email" },
            },
            new { match = "Current step: CodeReview.", structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        env.Repo.Write("README.md", "# test\nChanged in the project repository.\n");

        var errors = await RunNodeAsync("e2e/workflow.mjs", new
        {
            origin = env.Ctx.F.Origin,
            token = env.Ctx.F.IssueToken(),
            projectId = env.ProjectId,
            projectRoot = env.Repo.Path,
        });

        Assert.True(errors is null, errors);
        Assert.Equal("initial", (await env.Repo.GitAsync("log", "-1", "--format=%s")).Trim());
        Assert.Equal("main", (await GitTestRepo.RunAsync(env.Repo.RemotePath, "branch", "--format=%(refname:short)")).Trim());
    }

    [Fact]
    public async Task Browser_ticket_first_no_ac_linked_context_and_realtime_explain()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_E2E") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_E2E=1 after building web and installing Playwright Chromium.");
        }

        await using var env = await SessionsTests.SetupAsync();
        env.Ctx.Fake.Issues["PROJ-30"] = new
        {
            key = "PROJ-30",
            fields = new
            {
                summary = "Wire login view to OIDC",
                description = "Update the login view to use the shared OIDC auth service.",
                status = new { name = "To Do" },
                comment = new { total = 1 },
                issuelinks = new object[]
                {
                    new { type = new { outward = "depends on" }, outwardIssue = new { key = "PROJ-31", fields = new { summary = "Fallback" } } },
                },
            },
        };
        env.Ctx.Fake.AddIssue("PROJ-31", "Shared Auth Service", "Use OIDC with PKCE for login (OIDC-PKCE-LINK-9472).", "In Progress");
        env.Ctx.Fake.Comments["PROJ-30"] =
        [
            new
            {
                id = "comment-1",
                author = new { displayName = "Test reviewer" },
                created = "2026-12-18T10:00:00Z",
                body = """
                    Request: {"orderId":"ord-42","retry":true}

                    Response: {"status":"ok","error":null}

                    ![Synthetic screenshot](https://assets.example.test/kanban-fixture.png)
                    """,
            },
        ];

        Script(env.Claude,
            new
            {
                // Match the unique marker injected only via one-hop linked issue description so this test proves prompt delivery.
                match = "OIDC-PKCE-LINK-9472",
                streamChunkSize = 18,
                streamDelayMs = 150,
                afterStreamDelayMs = 2_500,
                text = "```json\n{\"summary\":\"Linked OIDC auth service with PKCE from PROJ-31.\",\"acceptanceCriteria\":[],\"questions\":[\"Should PKCE state persist across tabs?\"]}\n```",
                structured = new
                {
                    summary = "Linked OIDC auth service with PKCE from PROJ-31.",
                    acceptanceCriteria = Array.Empty<string>(),
                    questions = new[] { "Should PKCE state persist across tabs?" },
                },
            },
            new
            {
                match = "Current step: Plan.",
                delayMs = 30_000,
                structured = new
                {
                    markdown = "## Plan\n- Wire login view to PROJ-31 OIDC helper",
                    acMapping = Array.Empty<object>(),
                    findingResponses = Array.Empty<object>(),
                },
            });

        var errors = await RunNodeAsync("e2e/ticket-first.mjs", new
        {
            origin = env.Ctx.F.Origin,
            token = env.Ctx.F.IssueToken(),
        });

        Assert.True(errors is null, errors);
    }

    [Fact]
    public async Task Interactive_guide_supports_keyboard_and_diagram_navigation()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_E2E") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_E2E=1 after installing Playwright Chromium.");
        }

        var errors = await RunNodeAsync("e2e/guide.mjs", new { ready = true });
        Assert.True(errors is null, errors);
    }

    [Fact]
    public async Task Interactive_demo_works_offline()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_E2E") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_E2E=1 after installing Playwright Chromium.");
        }

        var errors = await RunNodeAsync("e2e/demo.mjs", new { ready = true });
        Assert.True(errors is null, errors);
    }

    /// <summary>Runs a Playwright script from frontend/ with a JSON line on stdin; returns its stderr when it fails, otherwise null.</summary>
    internal static async Task<string?> RunNodeAsync(string script, object input)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "kanban-shift.slnx")))
        {
            root = root.Parent;
        }

        var start = new ProcessStartInfo("node", script)
        {
            WorkingDirectory = Path.Combine(root!.FullName, "frontend"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            KillOnParentExit = true,
        };
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input));
        process.StandardInput.Close();
        try
        {
            var deadline = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KANBANSHIFT_E2E_INSPECT_UNTIL"))
                ? TimeSpan.FromMinutes(3)
                : TimeSpan.FromMinutes(10);
            await process.WaitForExitAsync().WaitAsync(deadline);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(await output);
        return process.ExitCode == 0 ? null : await errors;
    }

    /// <summary>
    /// Browser captures (opt-in): KANBANSHIFT_SCREENSHOTS=&lt;folder&gt; seeds a board with tickets in several states through the API,
    /// then e2e/readme.mjs saves screenshots and a video of one ticket running from Backlog to Done. Fake Jira and agents only.
    /// </summary>
    [Fact]
    public async Task Capture_board_and_workflow_media()
    {
        var output = Environment.GetEnvironmentVariable("KANBANSHIFT_SCREENSHOTS");
        if (string.IsNullOrEmpty(output))
        {
            Assert.Skip("Set KANBANSHIFT_SCREENSHOTS to a folder to capture application screenshots.");
        }

        Directory.CreateDirectory(output);
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        var titles = new[]
        {
            "Sign in with email and password",
            "Show an error banner on a wrong password",
            "Lock the account after repeated failed sign-ins",
            "Remember me on the sign-in form",
            "Send a password reset email",
            "Log administrator sign-ins",
        };
        for (var i = 0; i < titles.Length; i++)
        {
            env.Ctx.Fake.AddIssue($"PROJ-{i + 1}", titles[i], WithAc);
        }

        var imported = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/tickets/import", new
        {
            issueKeys = Enumerable.Range(1, titles.Length).Select(i => $"PROJ-{i}").ToArray(),
        });
        var ids = imported.EnumerateArray().Select(t => t.GetProperty("ticketId").GetString()!).ToArray();
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification",
            new { name = "unit tests", command = TestOs.Command("if not exist src\\login.ts exit /b 1"), timeoutSeconds = 30, required = true });

        // PROJ-1 runs the whole workflow and is committed from the app.
        Script(env.Claude, Steps(0));
        await StartTicketAsync(env, ids[0], "claudeCode");
        await WaitTicketAsync(env, ids[0], w => State(w) == "explain/idle");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ids[0]}/workflow/drag", new { column = "plan" });
        await ApprovePlanAsync(env, ids[0]);
        await WaitTicketAsync(env, ids[0], w => State(w) == "done/idle");
        var delivery = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ids[0]}/workflow/delivery");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ids[0]}/workflow/delivery/commit", new
        {
            message = delivery.GetProperty("commitMessage").GetString(),
            paths = delivery.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()).ToArray(),
        });

        // PROJ-2 is implementing; PROJ-3 waits for the one Claude subscription session (D5, D17).
        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/settings/concurrency", new { maxConcurrentAgents = 4, maxPerSubscription = 1 });
        Script(env.Claude, Steps(600_000));
        await StartTicketAsync(env, ids[1], "claudeCode");
        await WaitTicketAsync(env, ids[1], w => State(w) == "explain/idle");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ids[1]}/workflow/drag", new { column = "plan" });
        await ApprovePlanAsync(env, ids[1]);
        await WaitTicketAsync(env, ids[1], w => State(w) == "implement/running");
        await StartTicketAsync(env, ids[2], "claudeCode");
        await WaitTicketAsync(env, ids[2], w => w.GetProperty("waiting").ValueKind == JsonValueKind.String);

        // PROJ-4 is started from the browser with Codex and recorded on its way to Done.
        Script(env.Codex, Steps(1_500));
        var errors = await RunNodeAsync("e2e/readme.mjs", new
        {
            origin = env.Ctx.F.Origin,
            tokens = Enumerable.Range(0, 3).Select(_ => env.Ctx.F.IssueToken()).ToArray(),
            output,
        });
        Assert.True(errors is null, errors);
    }

    private static object[] Steps(int implementDelayMs)
    {
        return
        [
            new
            {
                match = "Current step: Explain.",
                delayMs = Math.Min(implementDelayMs, 1_500),
                text = "The ticket asks for a sign-in form. Both acceptance criteria are testable; no open questions.",
                structured = new { summary = "Sign-in form with an error on a wrong password.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() },
            },
            new
            {
                match = "Current step: Plan.",
                delayMs = Math.Min(implementDelayMs, 1_500),
                text = "## Plan\n1. Add `src/login.ts` with the form handler\n2. Show an error banner on HTTP 401",
                structured = Plan,
            },
            new
            {
                match = "Current step: PlanReview.",
                delayMs = Math.Min(implementDelayMs, 1_500),
                text = "The plan covers AC-1 and AC-2. Approved.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            },
            new
            {
                match = "Current step: Implement.",
                delayMs = implementDelayMs,
                text = "Added `src/login.ts`: the form posts to `/login` and shows an error banner when the server answers 401.",
                structured = new { summary = "Added the sign-in form.", filesChanged = new[] { "src/login.ts" }, findingResponses = Array.Empty<object>() },
                writeFiles = new Dictionary<string, string>
                {
                    ["src/login.ts"] = "export async function signIn(email: string, password: string) {\n  const res = await fetch('/login', { method: 'POST', body: JSON.stringify({ email, password }) })\n  if (res.status === 401) {\n    showBanner('Wrong email or password')\n  }\n}\n",
                },
            },
            new
            {
                match = "Current step: CodeReview.",
                delayMs = Math.Min(implementDelayMs, 1_500),
                text = "**Approved.** `signIn` posts the credentials (AC-1) and shows the banner on 401 (AC-2). Tests passed on the reviewed workspace.",
                structured = Review("approved", ("AC-1", "met"), ("AC-2", "met")),
            },
        ];
    }

    private static Task<JsonElement> StartTicketAsync(SessionsTests.Env env, string ticketId, string provider) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = provider,
        });

    private static async Task ApprovePlanAsync(SessionsTests.Env env, string ticketId)
    {
        await WaitTicketAsync(env, ticketId, w => State(w) == "planReview/awaitingUser");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/approveImplementation");
    }

    internal static async Task<JsonElement> WaitTicketAsync(SessionsTests.Env env, string ticketId, Func<JsonElement, bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        JsonElement w = default;
        while (DateTime.UtcNow < deadline)
        {
            w = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow");
            if (done(w))
            {
                return w;
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"Ticket never reached the expected state. Last: {w.GetRawText()}");
    }
}
