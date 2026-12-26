using System.Globalization;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>
/// Records the public demo (opt-in): KANBANSHIFT_DEMO=1 fills the real app with sample data, then e2e/record-demo.mjs walks through it and
/// writes frontend/src/demo/recording.json. Fake Jira and agents only. Run `npm run build` before it and `npm run build:demo` after it.
/// </summary>
public sealed class DemoRecordingTest
{
    private const string Description = """
        As a customer I want to stay signed in on my own device, so that I do not type my password every day.

        ## Acceptance criteria
        - A checkbox "Remember me" is on the sign-in form and off by default.
        - With the checkbox on, the session lasts 30 days.
        """;

    private static readonly string[] Titles =
    [
        "SHOP-4|Fix the rounding of discounts",
        "SHOP-12|Lock the account after failed sign-ins",
        "SHOP-15|Export orders as CSV",
        "SHOP-18|Send a password reset email",
        "SHOP-21|Remember me on the sign-in form",
        "SHOP-23|Show stock in the product list",
    ];

    private const string SignIn = """
        import { createSession } from './session'
        import { findUser, verifyPassword } from './users'

        export interface SignInRequest {
          email: string
          password: string
        }

        export async function signIn({ email, password }: SignInRequest) {
          const user = await findUser(email)

          if (!user || !(await verifyPassword(user, password))) {
            return { ok: false, message: 'Wrong email or password' }
          }

          return { ok: true, session: await createSession(user.id) }
        }

        """;

    private const string Session = """
        const DAY = 24 * 60 * 60 * 1000

        export async function createSession(userId: string) {
          const expiresAt = new Date(Date.now() + DAY)
          return { userId, expiresAt }
        }

        """;

    [Fact]
    public async Task Record_demo()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_DEMO") != "1")
        {
            Assert.Skip("Set KANBANSHIFT_DEMO=1 to record the public demo again.");
        }

        await using var env = await SessionsTests.SetupAsync(tickets: 0);
        using var stopClock = new CancellationTokenSource();
        var clock = FollowRealTimeAsync(env.Ctx.F.Time, stopClock.Token);
        env.Repo.Write("src/auth/signIn.ts", SignIn);
        env.Repo.Write("src/auth/session.ts", Session);
        env.Repo.Write("src/orders/discount.ts", "export const discount = (price: number, percent: number) => price * (1 - percent / 100)\n");
        env.Repo.Write("README.md", "# shop-web\n\nThe web shop.\n");
        await env.Repo.GitAsync("add", "-A");
        await env.Repo.GitAsync("commit", "-m", "Shop with sign-in and orders");
        await env.Repo.GitAsync("push");
        await Db(env).WriteAsync((c, tx) => c.ExecuteAsync("UPDATE projects SET name = 'shop-web'", transaction: tx));

        foreach (var title in Titles)
        {
            var parts = title.Split('|');
            env.Ctx.Fake.AddIssue(parts[0], parts[1], Description);
        }

        var imported = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/tickets/import", new
        {
            issueKeys = Titles.Select(t => t.Split('|')[0]).ToArray(),
        });
        var ids = imported.EnumerateArray().ToDictionary(t => t.GetProperty("issueKey").GetString()!, t => t.GetProperty("ticketId").GetString()!);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification",
            new { name = "Unit tests", command = "echo 42 tests passed", timeoutSeconds = 30, required = true });

        Script(env.Claude, Steps("src/orders/discount.ts",
            "export const discount = (price: number, percent: number) => Math.round(price * (100 - percent)) / 100\n", 0));
        await ToPlanDecisionAsync(env, ids["SHOP-4"], "claudeCode");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ids["SHOP-4"]}/workflow/approveImplementation");
        await BrowserWorkflowTest.WaitTicketAsync(env, ids["SHOP-4"], w => State(w) == "done/idle");
        var delivery = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ids["SHOP-4"]}/workflow/delivery");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ids["SHOP-4"]}/workflow/delivery/commit", new
        {
            message = "SHOP-4: Fix the rounding of discounts",
            paths = delivery.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("path").GetString()).ToArray(),
        });

        Script(env.Codex, Steps("src/orders/export.ts", "export const toCsv = (rows: string[][]) => rows.map((r) => r.join(',')).join('\\n')\n", 0));
        await ToPlanDecisionAsync(env, ids["SHOP-15"], "codex");

        Script(env.Claude, Steps("src/auth/signIn.ts", SignIn, 900_000));
        await ToPlanDecisionAsync(env, ids["SHOP-12"], "claudeCode");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ids["SHOP-12"]}/workflow/approveImplementation");
        await BrowserWorkflowTest.WaitTicketAsync(env, ids["SHOP-12"], w => State(w) == "implement/running");
        // The agent reads its script a moment after the step starts. The next ticket gets another script.
        await Task.Delay(5_000);

        Script(env.Claude, Steps("src/auth/session.ts", Session
            .Replace("(userId: string)", "(userId: string, remember = false)", StringComparison.Ordinal)
            .Replace("Date.now() + DAY", "Date.now() + (remember ? 30 : 1) * DAY", StringComparison.Ordinal), 220));
        await SeedUsageAsync(env, ids);

        if (Environment.GetEnvironmentVariable("KANBANSHIFT_DEMO_SIGN_IN") is { Length: > 0 } signIn)
        {
            await KeepOpenAsync(env, signIn);
            await stopClock.CancelAsync();
            await clock;
            return;
        }

        var errors = await BrowserWorkflowTest.RunNodeAsync("e2e/record-demo.mjs", new
        {
            origin = env.Ctx.F.Origin,
            token = env.Ctx.F.IssueToken(),
            folders = new Dictionary<string, string>
            {
                [env.Repo.Path] = @"C:\Code\shop-web",
                [env.Ctx.F.App.Services.GetRequiredService<AppPaths>().Root] = @"C:\Users\you\AppData\Local\KanbanShift",
                [env.Claude.Dir] = @"C:\Users\you\.local\bin",
                [env.Codex.Dir] = @"C:\Users\you\AppData\Roaming\npm",
            },
        });
        await stopClock.CancelAsync();
        await clock;
        Assert.True(errors is null, errors);
    }

    /// <summary>
    /// For the video of the README: the sample app stays open for a person and a screen recorder. KANBANSHIFT_DEMO_SIGN_IN names a file that
    /// always has a fresh sign-in address. Delete the file to stop.
    /// </summary>
    private static async Task KeepOpenAsync(SessionsTests.Env env, string file)
    {
        do
        {
            await File.WriteAllTextAsync(file, $"{env.Ctx.F.Origin}/auth#t={env.Ctx.F.IssueToken()}", TestContext.Current.CancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }
        while (File.Exists(file));
    }

    /// <summary>The test clock stands still by default. The steps of the demo need their real order and length.</summary>
    private static async Task FollowRealTimeAsync(ManualTime time, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            time.Advance(DateTimeOffset.UtcNow - time.GetUtcNow());
            await Task.Delay(50, CancellationToken.None);
        }
    }

    private static SqliteDatabase Db(SessionsTests.Env env) => env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();

    private static async Task ToPlanDecisionAsync(SessionsTests.Env env, string ticketId, string provider)
    {
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = provider,
        });
        await BrowserWorkflowTest.WaitTicketAsync(env, ticketId, w => State(w) == "explain/idle");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/drag", new { column = "plan" });
        await BrowserWorkflowTest.WaitTicketAsync(env, ticketId, w => State(w) == "plan/awaitingUser");
    }

    /// <summary>A month of turns with a busy week and a few failures.</summary>
    private static Task SeedUsageAsync(SessionsTests.Env env, Dictionary<string, string> tickets)
    {
        var random = new Random(7);
        var now = DateTimeOffset.UtcNow;
        (string Provider, string Model, double Cost)[] models =
        [
            ("claudeCode", "claude-sonnet-5-6", 0.09), ("claudeCode", "claude-opus-5-6", 0.31), ("codex", "gpt-6.2-sol", 0.07), ("geminiCli", "gemini-4-carbon", 0.05),
        ];
        string[] steps = ["explain", "plan", "implement", "testing", "codeReview"];
        var keys = tickets.Keys.ToArray();
        return Db(env).WriteAsync(async (c, tx) =>
        {
            for (var i = 0; i < 520; i++)
            {
                var (provider, model, cost) = models[Math.Min(models.Length - 1, (int)(random.NextDouble() * random.NextDouble() * 6))];
                var key = keys[random.Next(keys.Length)];
                var started = now.AddDays(-30 * random.NextDouble() * random.NextDouble()).AddMinutes(-20).ToUnixTimeMilliseconds();
                var failed = random.Next(25) == 0;
                var signIn = failed && random.Next(2) == 0;
                var input = failed ? 0 : random.Next(2_000, 60_000);
                await c.ExecuteAsync("""
                    INSERT INTO usage_turns(id, source_key, source_kind, project_id, ticket_id, ticket_key, workflow_step, provider, model, started_at,
                        first_token_at, ended_at, model_ms, tool_ms, status, error_code, input_tokens, output_tokens, cache_read_tokens, reported_cost_usd, tool_calls)
                    VALUES (@id, @id, 'terminal', @project, @ticket, @key, @step, @provider, @model, @started,
                        @first, @ended, @modelMs, @toolMs, @status, @error, @input, @output, @cache, @cost, @tools)
                    """, new
                {
                    id = "demo-" + i.ToString(CultureInfo.InvariantCulture),
                    project = env.ProjectId,
                    ticket = tickets[key],
                    key,
                    step = steps[random.Next(steps.Length)],
                    provider,
                    model = signIn ? "" : model,
                    started,
                    first = started + random.Next(400, 2_500),
                    ended = started + random.Next(20_000, 240_000),
                    modelMs = random.Next(15_000, 90_000),
                    toolMs = random.Next(1_000, 60_000),
                    status = !failed ? "ok" : signIn ? "error" : "rate_limited",
                    error = !failed ? null : signIn ? "auth_expired" : "rate_limited",
                    input,
                    output = input / 12,
                    cache = input * 8L / 10,
                    cost = failed || provider != "claudeCode" ? (double?)null : Math.Round(cost * (0.4 + random.NextDouble()), 4),
                    tools = random.Next(0, 14),
                }, tx);
            }
        });
    }

    private static object[] Steps(string file, string content, int streamDelayMs)
    {
        var slow = streamDelayMs > 10_000;
        var delay = slow ? 0 : streamDelayMs;
        return
        [
            Step("Explain", "The ticket is about how long a session lasts. I look for the place that sets the end of a session.\n",
                "The sign-in form gets a **Remember me** checkbox. It is off by default. When it is on, the session lasts 30 days instead of one.",
                new { summary = "Remember me keeps a session for 30 days.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() }, delay),
            Step("Plan", "The session length is set in one function, so one optional argument is enough.\n", "The plan is ready.", new
            {
                markdown = "## Plan\n\n1. Add `remember` to the session function and keep it for 30 days.\n2. Pass the checkbox value from the sign-in form.\n3. Test both lengths.\n\nNo database change is needed.",
                acMapping = new[] { new { criterionId = "AC-1", approach = "Checkbox, off by default." }, new { criterionId = "AC-2", approach = "30 days when it is on." } },
                findingResponses = Array.Empty<object>(),
            }, delay),
            new
            {
                match = "Current step: Implement.",
                thinking = "The default must stay one day, so that existing calls do not change.\n",
                tools = new object[]
                {
                    new { name = "Read", input = new { file_path = file }, result = "ok" },
                    new { name = "Edit", input = new { file_path = file }, result = "ok" },
                },
                streamDelayMs = delay,
                delayMs = slow ? streamDelayMs : 0,
                text = $"Changed `{file}`. Existing callers behave as before.",
                structured = new { summary = "Done.", filesChanged = new[] { file }, findingResponses = Array.Empty<object>() },
                writeFiles = new Dictionary<string, string> { [file] = content },
            },
            Step("CodeReview", "The change is small and both lengths are covered.\n", "**Approved.** The default is unchanged and both criteria are met.",
                Review("approved", ("AC-1", "met"), ("AC-2", "met")), delay),
        ];
    }

    private static object Step(string step, string thinking, string text, object structured, int streamDelayMs) => new
    {
        match = $"Current step: {step}.",
        thinking,
        streamDelayMs,
        text,
        structured,
    };
}
