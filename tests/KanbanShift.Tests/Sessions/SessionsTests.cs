using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>M4b: agent sessions end to end against the fake claude.exe / codex.exe.</summary>
public sealed class SessionsTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    internal sealed record Env(Ctx Ctx, GitTestRepo Repo, FakeAgent Claude, FakeAgent Codex, string ProjectId, string[] Tickets) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Ctx.DisposeAsync();
            Claude.Dispose();
            Codex.Dispose();
            Repo.Dispose();
        }

        /// <summary>The same environment after the app was closed and started again. Dispose only the first one: both share everything.</summary>
        public async Task<Env> RestartAsync()
        {
            await Ctx.F.RestartAsync();
            var (cookie, csrf) = await Ctx.F.LoginAsync();
            return this with
            {
                Ctx = Ctx with
                {
                    Cookie = cookie,
                    Csrf = csrf,
                },
            };
        }
    }

    internal static async Task<Env> SetupAsync(SessionOptions? options = null, int tickets = 1, Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configure = null,
        string description = "As a user I want to sign in.")
    {
        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
            if (options is not null)
            {
                s.AddSingleton(options);
            }

            configure?.Invoke(s);
        });
        var (cookie, csrf) = await f.LoginAsync();
        var ctx = new Ctx(f, fake, cookie, csrf);
        var repo = await GitTestRepo.CreateAsync();
        var claude = FakeAgent.Create(ProviderKind.ClaudeCode, new
        {
            loggedIn = true,
        });
        var codex = FakeAgent.Create(ProviderKind.Codex, new
        {
            loggedIn = true,
        });

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;
        await ctx.ConnectAsync();
        var keys = Enumerable.Range(1, tickets).Select(i => $"PROJ-{i}").ToArray();
        foreach (var key in keys)
        {
            ctx.Fake.AddIssue(key, "Sign in " + key, description);
        }

        string[] ticketIds = [];
        if (tickets > 0)
        {
            var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
            {
                issueKeys = keys,
            });
            ticketIds = [.. imported.EnumerateArray().Select(t => t.GetProperty("ticketId").GetString()!)];
        }

        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/path", new
        {
            path = claude.Exe,
        });
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/codex/path", new
        {
            path = codex.Exe,
        });
        return new Env(ctx, repo, claude, codex, projectId, ticketIds);
    }

    private static Task<JsonElement> StartAsync(Env env, string provider, string text, int ticket = 0, HttpStatusCode expected = HttpStatusCode.OK,
        string mode = "ask", string? approvalMode = null, bool confirmFullAccess = false) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/sessions", new
        {
            provider,
            mode,
            text,
            approvalMode,
            confirmFullAccess,
        }, expected);

    private static Task<JsonElement> DetailAsync(Env env, string sessionId) =>
        env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");

    private static string Status(JsonElement detail) => detail.GetProperty("session").GetProperty("status").GetString()!;

    private static IEnumerable<JsonElement> Events(JsonElement detail, string type) =>
        detail.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString() == type);

    private static IEnumerable<string> Assistant(JsonElement detail) =>
        detail.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "assistant")
            .Select(m => m.GetProperty("content").GetString()!);

    private static async Task<JsonElement> WaitAsync(Env env, string sessionId, Func<JsonElement, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement detail = default;
        while (DateTime.UtcNow < deadline)
        {
            detail = await DetailAsync(env, sessionId);
            if (done(detail))
            {
                return detail;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Session {sessionId} never reached: {what}. Last: {detail.GetRawText()}");
    }

    private static Task<JsonElement> WaitStatusAsync(Env env, string sessionId, string status) =>
        WaitAsync(env, sessionId, d => Status(d) == status, "status " + status);

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Recorded_cli_stream_is_parsed_into_a_completed_reply(string provider)
    {
        await using var env = await SetupAsync();
        var codex = provider == "codex";
        var file = codex ? "codex-0.175.0.json" : "claude-code-2.1.346.json";
        var events = JsonElement.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));
        WorkflowTests.Script(codex ? env.Codex : env.Claude, new { events });
        var started = await StartAsync(env, provider, "Replay the recorded turn");
        var id = started.GetProperty("id").GetString()!;
        var detail = await WaitAsync(env, id, d => Status(d) is "idle" or "failed", "recorded turn");
        Assert.Equal("idle", Status(detail));
        Assert.Equal(new string('x', codex ? 39 : 5), Assert.Single(Assistant(detail)));
        Assert.Single(Events(detail, "turnCompleted"));
        Assert.Equal(JsonValueKind.Object, detail.GetProperty("session").GetProperty("usage").ValueKind);
    }

    [Theory]
    [InlineData("claudeCode", "claude-code-2.1.346-auth-error.json", "auth_expired", false)]
    [InlineData("claudeCode", "claude-code-2.1.346-rate-limit.json", "rate_limited", true)]
    [InlineData("claudeCode", "claude-code-2.1.346-policy-error.json", "provider_policy", false)]
    [InlineData("codex", "codex-0.175.0-auth-error.json", "auth_expired", false)]
    [InlineData("codex", "codex-0.175.0-rate-limit.json", "rate_limited", true)]
    [InlineData("codex", "codex-0.175.0-policy-error.json", "provider_policy", false)]
    public async Task Recorded_cli_error_fixtures_classify_from_structured_fields(string provider, string file, string expectedCode, bool expectsLimitedQuota)
    {
        await using var env = await SetupAsync();
        var events = JsonElement.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));
        WorkflowTests.Script(provider == "codex" ? env.Codex : env.Claude, new { events });
        var started = await StartAsync(env, provider, "Replay error fixture");
        var id = started.GetProperty("id").GetString()!;
        var detail = await WaitStatusAsync(env, id, "failed");
        Assert.Equal(expectedCode, detail.GetProperty("session").GetProperty("statusCode").GetString());
        var turn = Assert.Single(Events(detail, "turnCompleted")).GetProperty("data");
        Assert.Equal("failed", turn.GetProperty("status").GetString());
        Assert.Equal(expectedCode, turn.GetProperty("code").GetString());
        if (expectsLimitedQuota)
        {
            var quota = await ProviderQuotaAsync(env, provider);
            Assert.True(quota.GetProperty("limited").GetBoolean());
            Assert.Equal(JsonValueKind.Number, quota.GetProperty("resetsAt").ValueKind);
        }
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task A_session_streams_the_reply_persists_it_and_goes_idle(string provider)
    {
        await using var env = await SetupAsync();
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-should-never-reach-the-child");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "sk-should-never-reach-the-child");

        var started = await StartAsync(env, provider, "Explain the login flow");
        var id = started.GetProperty("id").GetString()!;
        Assert.Equal(provider, started.GetProperty("provider").GetString());

        var detail = await WaitAsync(env, id, d => Status(d) == "idle" && Assistant(d).Any(), "idle with a reply");
        Assert.Contains(Assistant(detail), m => m.Contains("Echo: Explain the login flow", StringComparison.Ordinal));
        var user = detail.GetProperty("messages").EnumerateArray().First();
        Assert.Equal("user", user.GetProperty("role").GetString());
        Assert.Equal("Explain the login flow", user.GetProperty("content").GetString());
        Assert.Equal("complete", user.GetProperty("status").GetString());

        var seqs = detail.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("seq").GetInt64()).ToList();
        Assert.Equal(seqs.Order(), seqs);
        Assert.Equal(seqs.Count, seqs.Distinct().Count());
        Assert.Single(Events(detail, "turnCompleted"));
        Assert.Single(Events(detail, "started"));

        // The prompt and the agent's environment: allowlisted, never the user's API keys.
        var agent = provider == "codex" ? env.Codex : env.Claude;
        var spawns = agent.Log().Where(e => e["cwd"]?.GetValue<string>() is { } cwd
                                            && string.Equals(Path.GetFullPath(cwd).TrimEnd('\\'), Path.GetFullPath(env.Repo.Path).TrimEnd('\\'),
                                                StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(spawns);
        Assert.All(agent.Log(), e => Assert.DoesNotContain(e["env"]!.AsArray(), n => n!.GetValue<string>() is "ANTHROPIC_API_KEY" or "OPENAI_API_KEY"));

        // A follow-up continues the same session.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
        {
            text = "And logout?",
        });
        detail = await WaitAsync(env, id, d => Assistant(d).Any(m => m.Contains("And logout?", StringComparison.Ordinal)) && Status(d) == "idle",
            "second reply");
        Assert.Equal(2, Events(detail, "turnCompleted").Count());

        var list = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        Assert.Equal(id, Assert.Single(list.EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Tool_calls_are_reported_and_a_ticket_has_at_most_one_active_session()
    {
        await using var env = await SetupAsync();
        var id = (await StartAsync(env, "claudeCode", "[tool] Read the readme")).GetProperty("id").GetString()!;

        var busy = await StartAsync(env, "codex", "Another one", expected: HttpStatusCode.Conflict);
        Assert.Equal("ticket_busy", busy.GetProperty("code").GetString());

        var detail = await WaitStatusAsync(env, id, "idle");
        var tool = Assert.Single(Events(detail, "toolStarted"));
        Assert.Equal("Read", tool.GetProperty("data").GetProperty("name").GetString());
        var startedAction = tool.GetProperty("data").GetProperty("actionType");
        Assert.Equal("fileRead", startedAction.GetProperty("kind").GetString());
        Assert.Equal("README.md", startedAction.GetProperty("path").GetString());
        var done = Assert.Single(Events(detail, "toolCompleted"));
        Assert.Contains("# readme", done.GetProperty("data").GetProperty("output").GetString(), StringComparison.Ordinal);
        var completedAction = done.GetProperty("data").GetProperty("actionType");
        Assert.Equal("fileRead", completedAction.GetProperty("kind").GetString());
        Assert.Equal("README.md", completedAction.GetProperty("path").GetString());

        // D14: the MCP proxy token reaches Claude through a user-only file, never through the command line.
        var spawn = env.Claude.Log().Last(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--mcp-config"));
        var argv = spawn["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        Assert.DoesNotContain(argv, a => a.Contains("Bearer", StringComparison.OrdinalIgnoreCase));
        var configPath = argv[argv.IndexOf("--mcp-config") + 1];
        Assert.EndsWith(".json", configPath, StringComparison.Ordinal);
        Assert.Equal(["kanbanshift"], spawn["mcpServers"]!.AsArray().Select(n => n!.GetValue<string>()));

        var stopped = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop");
        detail = await WaitStatusAsync(env, id, "cancelled");
        Assert.False(File.Exists(configPath), "the MCP config file is removed when the agent stops");
        Assert.Equal("stopped_by_user", detail.GetProperty("session").GetProperty("statusCode").GetString());
        Assert.NotEqual(JsonValueKind.Undefined, stopped.ValueKind);

        // Once stopped, a new session may start on the ticket.
        var next = await StartAsync(env, "codex", "Fresh start");
        await WaitStatusAsync(env, next.GetProperty("id").GetString()!, "idle");
    }

    [Theory]
    [InlineData("claudeCode", "allow", "ran make deploy")]
    [InlineData("claudeCode", "deny", "denied make deploy")]
    [InlineData("codex", "allow", "ran make deploy")]
    [InlineData("codex", "deny", "denied make deploy")]
    public async Task Approvals_wait_for_the_user(string provider, string decision, string expected)
    {
        await using var env = await SetupAsync();
        var id = (await StartAsync(env, provider, "Run it [approval:make deploy]", mode: "write")).GetProperty("id").GetString()!;

        var detail = await WaitStatusAsync(env, id, "awaitingApproval");
        var request = Assert.Single(Events(detail, "approvalRequested")).GetProperty("data");
        var requestId = request.GetProperty("requestId").GetString()!;
        Assert.Contains("make deploy", request.GetRawText(), StringComparison.Ordinal);

        var unknown = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/nope", new
        {
            decision,
        }, HttpStatusCode.Conflict);
        Assert.Equal("unknown_approval", unknown.GetProperty("code").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(requestId)}", new
        {
            decision,
        });
        detail = await WaitAsync(env, id, d => Status(d) == "idle" && Assistant(d).Any(), "idle after approval");
        Assert.Contains(Assistant(detail), m => m.Contains(expected, StringComparison.Ordinal));
        Assert.Single(Events(detail, "approvalResolved"));

        // Answering twice is rejected: the request is no longer pending.
        var again = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(requestId)}", new
        {
            decision,
        }, HttpStatusCode.Conflict);
        Assert.Equal("unknown_approval", again.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Session_dto_includes_pendingApproval_while_awaiting_approval_and_clears_after_resolution()
    {
        await using var env = await SetupAsync();
        var id = (await StartAsync(env, "claudeCode", "Deploy [approval:make deploy]", mode: "write")).GetProperty("id").GetString()!;

        var detail = await WaitStatusAsync(env, id, "awaitingApproval");
        var sessionDto = detail.GetProperty("session");
        var pending = sessionDto.GetProperty("pendingApproval");
        var requestId = pending.GetProperty("requestId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(requestId));
        Assert.False(string.IsNullOrWhiteSpace(pending.GetProperty("toolName").GetString()));
        Assert.Contains("make deploy", pending.GetProperty("input").GetRawText(), StringComparison.Ordinal);
        Assert.True(pending.GetProperty("canRemember").GetBoolean());

        var listed = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        var listedSession = Assert.Single(listed.EnumerateArray(), s => s.GetProperty("id").GetString() == id);
        Assert.Equal(requestId, listedSession.GetProperty("pendingApproval").GetProperty("requestId").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(requestId)}", new
        {
            decision = "allow",
        });

        detail = await WaitAsync(env, id, d => Status(d) == "idle" && Assistant(d).Any(), "idle after approval");
        var afterSession = detail.GetProperty("session");
        Assert.True(!afterSession.TryGetProperty("pendingApproval", out var cleared) || cleared.ValueKind == JsonValueKind.Null);
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Permission_policy_denies_git_history_allows_reads_and_remembers_allow_for_project(string provider)
    {
        await using var env = await SetupAsync(tickets: 2);

        // Tier 1: always denied, answered by KanbanShift without asking; the agent hears why.
        var id = (await StartAsync(env, provider, "Ship it [approval:git push origin main]", mode: "write")).GetProperty("id").GetString()!;
        var detail = await WaitAsync(env, id, d => Status(d) == "idle" && Assistant(d).Any(), "idle after policy denial");
        Assert.Contains(Assistant(detail), m => m.Contains("denied git push origin main", StringComparison.Ordinal));
        Assert.Empty(Events(detail, "approvalRequested"));
        var denied = Assert.Single(Events(detail, "policyDenied")).GetProperty("data");
        Assert.Contains("git push", denied.GetProperty("reason").GetString(), StringComparison.Ordinal);

        // Tier 3: read-only commands run without a card.
        await SendAsync(env, id, "Look [approval:git status]");
        detail = await WaitAsync(env, id, d => Assistant(d).Any(m => m.Contains("ran git status", StringComparison.Ordinal)), "git status allowed");
        Assert.Empty(Events(detail, "approvalRequested"));

        // Anything else asks; "Allow for project" stores a rule, and the next time it runs without asking.
        await SendAsync(env, id, "Deploy [approval:make deploy]");
        detail = await WaitStatusAsync(env, id, "awaitingApproval");
        var request = Assert.Single(Events(detail, "approvalRequested")).GetProperty("data");
        Assert.True(request.GetProperty("canRemember").GetBoolean());
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(request.GetProperty("requestId").GetString()!)}", new
        {
            decision = "allow",
            scope = "project",
        });
        await WaitAsync(env, id, d => Assistant(d).Any(m => m.Contains("ran make deploy", StringComparison.Ordinal)), "make deploy allowed");
        var rules = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/permission-rules");
        var rule = Assert.Single(rules.GetProperty("rules").EnumerateArray());
        Assert.Equal(("make deploy", "allow", "approval", JsonValueKind.Null),
            (rule.GetProperty("pattern").GetString(), rule.GetProperty("decision").GetString(), rule.GetProperty("source").GetString(), rule.GetProperty("ticketId").ValueKind));
        Assert.NotEmpty(rules.GetProperty("builtIn").GetProperty("alwaysDenied").EnumerateArray());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop");
        var second = (await StartAsync(env, provider, "Again [approval:make deploy]", ticket: 1, mode: "write")).GetProperty("id").GetString()!;
        detail = await WaitAsync(env, second, d => Status(d) == "idle" && Assistant(d).Any(), "second ticket idle");
        Assert.Contains(Assistant(detail), m => m.Contains("ran make deploy", StringComparison.Ordinal));
        Assert.Empty(Events(detail, "approvalRequested"));

        // A deny rule from Settings wins over the remembered allow; bad rules are refused.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/permission-rules", new
        {
            kind = "command",
            pattern = "Make   Deploy",
            decision = "deny",
        });
        await SendAsync(env, second, "Once more [approval:make deploy]");
        await WaitAsync(env, second, d => Assistant(d).Any(m => m.Contains("denied make deploy", StringComparison.Ordinal)), "deny rule wins");
        var bad = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/permission-rules", new
        {
            kind = "command",
            pattern = "*",
            decision = "allow",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_rule", bad.GetProperty("code").GetString());
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/projects/{env.ProjectId}/permission-rules/{rule.GetProperty("id").GetString()}",
            expected: HttpStatusCode.NoContent);
        rules = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/permission-rules");
        Assert.Equal("deny", Assert.Single(rules.GetProperty("rules").EnumerateArray()).GetProperty("decision").GetString());
    }

    [Fact]
    public async Task Codex_file_change_approval_uses_paths_from_item_started()
    {
        await using var env = await SetupAsync();
        var inside = Path.Combine(env.Repo.Path, "hello.txt");
        var id = (await StartAsync(env, "codex", $"Create it [file-approval:{inside}]", mode: "write", approvalMode: "autoEdits"))
            .GetProperty("id").GetString()!;
        var detail = await WaitAsync(env, id, d => Status(d) == "idle" && Assistant(d).Any(), "in-workspace file change allowed");
        Assert.Contains(Assistant(detail), m => m.Contains("wrote " + inside, StringComparison.Ordinal));
        Assert.Empty(Events(detail, "approvalRequested"));

        var outside = Path.Combine(Path.GetTempPath(), "outside-codex-test.txt");
        await SendAsync(env, id, $"Escape [file-approval:{outside}]");
        detail = await WaitAsync(env, id, d => Assistant(d).Any(m => m.Contains("denied " + outside, StringComparison.Ordinal)), "outside-workspace file change denied");
        Assert.Empty(Events(detail, "approvalRequested"));
        Assert.Single(Events(detail, "policyDenied"));
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Quota_is_shown_and_a_usage_limit_stops_the_session_without_retrying(string provider)
    {
        await using var env = await SetupAsync();

        var id = (await StartAsync(env, provider, "How full is it? [quota]")).GetProperty("id").GetString()!;
        await WaitStatusAsync(env, id, "idle");
        var quota = await ProviderQuotaAsync(env, provider);
        Assert.False(quota.GetProperty("limited").GetBoolean());
        Assert.Equal(["5h", "7d"], quota.GetProperty("windows").EnumerateArray().Select(w => w.GetProperty("name").GetString()));

        // D5: the limit stops the session and waits for the user; nothing is retried.
        await SendAsync(env, id, "Keep going [rate-limited]");
        var detail = await WaitStatusAsync(env, id, "failed");
        Assert.Equal("rate_limited", detail.GetProperty("session").GetProperty("statusCode").GetString());
        Assert.Contains("does not retry", detail.GetProperty("session").GetProperty("statusDetail").GetString(), StringComparison.Ordinal);
        quota = await ProviderQuotaAsync(env, provider);
        Assert.True(quota.GetProperty("limited").GetBoolean());
        Assert.True(quota.GetProperty("resetsAt").GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        await Task.Delay(1000);
        detail = await DetailAsync(env, id);
        Assert.Equal("failed", Status(detail));
        Assert.Equal(2, Events(detail, "turnCompleted").Count());
    }

    [Fact]
    public async Task Write_sessions_on_one_workspace_take_turns_and_run_next_cannot_jump_the_lease()
    {
        await using var env = await SetupAsync(tickets: 3);

        // Both tickets have no worktree yet, so their sessions use the project folder: one active writer at a time (D17).
        var first = (await StartWriteAsync(env, "claudeCode", 0, "[slow] Change it")).GetProperty("id").GetString()!;
        await WaitStatusAsync(env, first, "running");
        var second = (await StartWriteAsync(env, "codex", 1)).GetProperty("id").GetString()!;
        await Task.Delay(800);
        var waiting = await DetailAsync(env, second);
        Assert.Equal("queued", Status(waiting));
        Assert.Equal(SessionQueueCodes.WorkspaceBusy, waiting.GetProperty("session").GetProperty("statusCode").GetString());

        // An Ask session (read-only) on a third ticket needs no lease and runs meanwhile.
        var reader = (await StartAsync(env, "codex", "Just looking", ticket: 2)).GetProperty("id").GetString()!;
        await WaitStatusAsync(env, reader, "idle");

        // Run next moves it to the front, but the lease still decides while the active write turn runs.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{second}/run-next");
        await Task.Delay(500);
        Assert.Equal("queued", Status(await DetailAsync(env, second)));
        var notQueued = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{first}/run-next", expected: HttpStatusCode.Conflict);
        Assert.Equal("not_queued", notQueued.GetProperty("code").GetString());

        // The reader also holds Codex's one subscription slot (D5); free it so only the lease is left to wait for.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{reader}/stop");
        await Task.Delay(500);
        Assert.Equal("queued", Status(await DetailAsync(env, second)));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{first}/stop");
        await WaitStatusAsync(env, second, "idle");
    }

    [Fact]
    public async Task Write_chat_releases_workspace_lease_when_idle_and_reacquires_on_next_turn()
    {
        await using var env = await SetupAsync();
        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();

        var chatId = (await StartWriteAsync(env, "claudeCode", 0, "First edit")).GetProperty("id").GetString()!;
        await WaitStatusAsync(env, chatId, "idle");

        // Standalone Write Chat must release workspace_leases immediately upon becoming Idle.
        Assert.Null(await leases.HolderAsync(env.Repo.Path));

        // While Chat is Idle, a writable terminal acquires the workspace lease cleanly with zero conflict.
        var terminal = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var termId = terminal.GetProperty("terminalId").GetString()!;
        Assert.True(terminal.GetProperty("holdsWorkspaceLease").GetBoolean());

        // Sending a new Write turn while the terminal holds the lease waits cleanly on workspace_leases.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{chatId}/messages", new
        {
            text = "Second edit after terminal",
        });
        var waiting = await WaitStatusAsync(env, chatId, "queued");
        Assert.Equal(SessionQueueCodes.WorkspaceBusy, waiting.GetProperty("session").GetProperty("statusCode").GetString());

        // Stopping the terminal releases the lease -> Write Chat automatically re-acquires, runs turn 2, goes Idle, and releases again.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{termId}/stop");
        var afterTurn2 = await WaitAsync(env, chatId,
            d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2,
            "second write chat turn completed");
        Assert.Equal("idle", Status(afterTurn2));
        Assert.Null(await leases.HolderAsync(env.Repo.Path));
    }

    [Fact]
    public async Task Patch_session_settings_updates_model_and_effort_for_claude_and_codex()
    {
        await using var env = await SetupAsync(tickets: 2);

        // Claude Code: model switches live via set_model; effort change restarts cleanly with --resume on the next turn.
        var claudeStart = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            model = "sonnet",
            effort = "low",
            text = "Initial Claude turn",
        });
        var claudeId = claudeStart.GetProperty("id").GetString()!;
        var claudeDetail = await WaitStatusAsync(env, claudeId, "idle");
        var originalCliId = claudeDetail.GetProperty("session").GetProperty("cliSessionId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(originalCliId));

        var afterModel = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{claudeId}/settings", new
        {
            model = "opus",
        });
        Assert.Equal("opus", afterModel.GetProperty("model").GetString());
        Assert.Equal("low", afterModel.GetProperty("effort").GetString());
        Assert.Equal("idle", afterModel.GetProperty("status").GetString());

        var afterEffort = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{claudeId}/settings", new
        {
            effort = "high",
        });
        Assert.Equal("opus", afterEffort.GetProperty("model").GetString());
        Assert.Equal("high", afterEffort.GetProperty("effort").GetString());

        await SendAsync(env, claudeId, "Follow-up after effort switch");
        var claudeAfter = await WaitAsync(env, claudeId,
            d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2,
            "second claude turn after settings restart");
        Assert.Equal(originalCliId, claudeAfter.GetProperty("session").GetProperty("cliSessionId").GetString());
        var claudeSpawns = env.Claude.Log().Where(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--input-format")).ToList();
        Assert.True(claudeSpawns.Count >= 2, "expected clean --resume restart after effort change");
        var lastArgs = claudeSpawns.Last()["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        Assert.Contains("--resume", lastArgs);
        Assert.Contains(originalCliId, lastArgs);
        Assert.Contains("--model", lastArgs);
        Assert.Contains("opus", lastArgs);
        Assert.Contains("--effort", lastArgs);
        Assert.Contains("high", lastArgs);

        // Codex: updates model and effort in-place for the next turn/start without respawning.
        var codexStart = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/sessions", new
        {
            provider = "codex",
            mode = "ask",
            model = "gpt-6.2-sol",
            effort = "low",
            text = "Initial Codex turn",
        });
        var codexId = codexStart.GetProperty("id").GetString()!;
        await WaitStatusAsync(env, codexId, "idle");
        var spawnsBefore = env.Codex.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "app-server"));

        var codexUpdated = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{codexId}/settings", new
        {
            model = "gpt-6.2-mini",
            effort = "high",
        });
        Assert.Equal("gpt-6.2-mini", codexUpdated.GetProperty("model").GetString());
        Assert.Equal("high", codexUpdated.GetProperty("effort").GetString());

        await SendAsync(env, codexId, "Second Codex turn");
        await WaitAsync(env, codexId,
            d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2,
            "second codex turn in place");
        var spawnsAfter = env.Codex.Log().Count(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "app-server"));
        Assert.Equal(spawnsBefore, spawnsAfter);

        // Validation checks.
        var badModel = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{claudeId}/settings", new
        {
            model = "--bad-flag",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_model", badModel.GetProperty("code").GetString());

        var badEffort = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{claudeId}/settings", new
        {
            effort = "INVALID!",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_effort", badEffort.GetProperty("code").GetString());

        var missing = await env.Ctx.JsonAsync(HttpMethod.Patch, "/api/sessions/does-not-exist/settings", new
        {
            model = "opus",
        }, HttpStatusCode.NotFound);
        Assert.Equal("not_found", missing.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Start_session_with_resume_terminal_id_hands_off_atomically_to_structured_chat()
    {
        await using var env = await SetupAsync();
        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();

        var terminal = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            model = "sonnet",
            effort = "medium",
            permissionMode = "default",
        });
        var termId = terminal.GetProperty("terminalId").GetString()!;
        var termCliId = terminal.GetProperty("cliSessionId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(termCliId));
        Assert.True(terminal.GetProperty("holdsWorkspaceLease").GetBoolean());

        // Hand off directly from Terminal -> structured Write Chat (provider inferred from terminal).
        var chat = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            mode = "write",
            text = "Continue this terminal conversation in chat",
            resumeTerminalId = termId,
        });
        var chatId = chat.GetProperty("id").GetString()!;
        Assert.Equal("claudeCode", chat.GetProperty("provider").GetString());

        var termAfter = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{termId}");
        Assert.Equal("stopped", termAfter.GetProperty("terminal").GetProperty("status").GetString());
        Assert.False(termAfter.GetProperty("terminal").GetProperty("holdsWorkspaceLease").GetBoolean());

        var detail = await WaitStatusAsync(env, chatId, "idle");
        Assert.Equal(termCliId, detail.GetProperty("session").GetProperty("cliSessionId").GetString());
        Assert.Null(await leases.HolderAsync(env.Repo.Path));

        var resumeSpawn = env.Claude.Log().Last(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--input-format"));
        var argv = resumeSpawn["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        Assert.Contains("--resume", argv);
        Assert.Contains(termCliId, argv);
    }

    [Fact]
    public async Task Reasoning_deltas_and_turn_timing_metadata_are_emitted_for_claude_and_codex()
    {
        await using var env = await SetupAsync(tickets: 2);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(env.Ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = env.Ctx.Cookie;
                o.Headers["Origin"] = env.Ctx.F.Origin;
            })
            .Build();
        var reasoningChunks = new List<string>();
        hub.On<JsonElement[]>("events", batch =>
        {
            lock (reasoningChunks)
            {
                foreach (var e in batch.Where(e => e.GetProperty("type").GetString() == "SessionEvent"))
                {
                    var payload = e.GetProperty("payload");
                    if (payload.GetProperty("type").GetString() == "reasoningDelta")
                    {
                        reasoningChunks.Add(payload.GetProperty("data").GetProperty("text").GetString() ?? string.Empty);
                    }
                }
            }
        });
        await hub.StartAsync();
        await hub.InvokeAsync("SubscribeTicket", env.Tickets[0]);
        await hub.InvokeAsync("SubscribeTicket", env.Tickets[1]);

        // Claude replay with thinking_delta, text_delta, tool_use/tool_result, and duration_api_ms.
        WorkflowTests.Script(env.Claude, new
        {
            events = new object[]
            {
                new { type = "system", subtype = "init", session_id = "claude-think-1", model = "claude-sonnet-5-5", apiKeySource = "none" },
                new { type = "stream_event", @event = new { type = "message_start", message = new { id = "msg_1" } } },
                new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { type = "thinking_delta", thinking = "Inspecting files..." } } },
                new { type = "assistant", message = new { id = "msg_1", content = new object[] { new { type = "tool_use", id = "tool_1", name = "Read", input = new { file_path = "README.md" } } } } },
                new { type = "user", message = new { content = new object[] { new { type = "tool_result", tool_use_id = "tool_1", content = "# readme", is_error = false } } } },
                new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { type = "text_delta", text = "All clear." } } },
                new { type = "assistant", message = new { id = "msg_1", content = new object[] { new { type = "text", text = "All clear." } } } },
                new { type = "result", subtype = "success", is_error = false, duration_ms = 650, duration_api_ms = 432, total_cost_usd = 0.012, usage = new { input_tokens = 120, output_tokens = 25, cache_read_input_tokens = 80 } },
            },
        });

        var claudeId = (await StartAsync(env, "claudeCode", "Check thinking and timing", ticket: 0)).GetProperty("id").GetString()!;
        var claudeDetail = await WaitStatusAsync(env, claudeId, "idle");
        var claudeTurn = Assert.Single(Events(claudeDetail, "turnCompleted")).GetProperty("data");
        Assert.Equal("completed", claudeTurn.GetProperty("status").GetString());
        Assert.Equal("ok", claudeTurn.GetProperty("outcomeStatus").GetString());
        Assert.Equal(JsonValueKind.Number, claudeTurn.GetProperty("startedAtMs").ValueKind);
        Assert.Equal(JsonValueKind.Number, claudeTurn.GetProperty("firstTokenAtMs").ValueKind);
        Assert.Equal(JsonValueKind.Number, claudeTurn.GetProperty("endedAtMs").ValueKind);
        Assert.Equal(432, claudeTurn.GetProperty("durationApiMs").GetInt64());
        Assert.Equal(432, claudeTurn.GetProperty("modelMs").GetInt64());
        Assert.True(claudeTurn.GetProperty("toolMs").GetInt64() >= 0);
        Assert.Equal(1, claudeTurn.GetProperty("toolCalls").GetInt32());
        Assert.Equal("claude-sonnet-5-5", claudeTurn.GetProperty("model").GetString());
        Assert.Equal(432, claudeTurn.GetProperty("usage").GetProperty("durationApiMs").GetInt64());

        // Codex replay with item/reasoning/summaryTextDelta.
        WorkflowTests.Script(env.Codex, new
        {
            events = new object[]
            {
                new { method = "turn/started", @params = new { turn = new { id = "t-reason-1" } } },
                new { method = "item/reasoning/summaryTextDelta", @params = new { itemId = "r1", delta = "Planning steps..." } },
                new { method = "item/agentMessage/delta", @params = new { itemId = "m1", delta = "Done thinking." } },
                new { method = "item/completed", @params = new { item = new { id = "m1", type = "agentMessage", text = "Done thinking." } } },
                new { method = "turn/completed", @params = new { turn = new { id = "t-reason-1", status = "completed" } } },
            },
        });

        var codexId = (await StartAsync(env, "codex", "Check codex reasoning", ticket: 1)).GetProperty("id").GetString()!;
        var codexDetail = await WaitStatusAsync(env, codexId, "idle");
        var codexTurn = Assert.Single(Events(codexDetail, "turnCompleted")).GetProperty("data");
        Assert.Equal("completed", codexTurn.GetProperty("status").GetString());
        Assert.Equal("ok", codexTurn.GetProperty("outcomeStatus").GetString());
        Assert.Equal(JsonValueKind.Number, codexTurn.GetProperty("startedAtMs").ValueKind);
        Assert.Equal(JsonValueKind.Number, codexTurn.GetProperty("firstTokenAtMs").ValueKind);
        Assert.Equal(JsonValueKind.Number, codexTurn.GetProperty("endedAtMs").ValueKind);
        Assert.True(codexTurn.GetProperty("modelMs").GetInt64() >= 0);

        // Allow SignalR 50ms batcher to flush both reasoning deltas.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            lock (reasoningChunks)
            {
                var combined = string.Concat(reasoningChunks);
                if (combined.Contains("Inspecting files...", StringComparison.Ordinal)
                    && combined.Contains("Planning steps...", StringComparison.Ordinal))
                {
                    break;
                }
            }

            await Task.Delay(50);
        }

        lock (reasoningChunks)
        {
            var combined = string.Concat(reasoningChunks);
            Assert.Contains("Inspecting files...", combined, StringComparison.Ordinal);
            Assert.Contains("Planning steps...", combined, StringComparison.Ordinal);
        }
    }

    private static Task<JsonElement> StartWriteAsync(Env env, string provider, int ticket, string text = "Change it") =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/sessions", new
        {
            provider,
            mode = "write",
            text,
        });

    private static async Task<JsonElement> ProviderQuotaAsync(Env env, string provider)
    {
        var list = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        return list.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == provider).GetProperty("quota");
    }

    private static Task<JsonElement> SendAsync(Env env, string sessionId, string text) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text,
        });

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Interrupt_ends_the_running_turn_and_keeps_the_session(string provider)
    {
        await using var env = await SetupAsync();
        var id = (await StartAsync(env, provider, "[slow] write a lot")).GetProperty("id").GetString()!;
        await WaitAsync(env, id, d => Status(d) == "running" && d.GetProperty("messages").EnumerateArray()
            .Any(m => m.GetProperty("role").GetString() == "assistant"), "streaming");

        using (var res = await env.Ctx.SendAsync(HttpMethod.Post, $"/api/sessions/{id}/interrupt"))
        {
            Assert.Equal(HttpStatusCode.NoContent, res.StatusCode);
        }

        var detail = await WaitStatusAsync(env, id, "idle");
        var turn = Assert.Single(Events(detail, "turnCompleted")).GetProperty("data");
        Assert.Equal("interrupted", turn.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Codex_steers_the_running_turn_while_Claude_queues_the_message()
    {
        await using var env = await SetupAsync(tickets: 2);
        var codex = (await StartAsync(env, "codex", "[slow] plan it", ticket: 0)).GetProperty("id").GetString()!;
        Assert.Equal("inject", (await DetailAsync(env, codex)).GetProperty("session").GetProperty("steering").GetString());
        await WaitAsync(env, codex, d => Status(d) == "running" && Assistant(d).Any(), "codex streaming");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{codex}/messages", new
        {
            text = "use OAuth",
            delivery = "steer",
        });
        var detail = await WaitAsync(env, codex, d => Status(d) == "idle" && Assistant(d).Any(), "codex steered");
        Assert.Contains(Assistant(detail), m => m.Contains("STEERED: use OAuth", StringComparison.Ordinal));
        Assert.Single(Events(detail, "turnCompleted"));

        var claude = (await StartAsync(env, "claudeCode", "[slow] plan it", ticket: 1)).GetProperty("id").GetString()!;
        Assert.Equal("queued", (await DetailAsync(env, claude)).GetProperty("session").GetProperty("steering").GetString());
        await WaitAsync(env, claude, d => Status(d) == "running" && Assistant(d).Any(), "claude streaming");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{claude}/messages", new
        {
            text = "then summarise",
            delivery = "steer",
        });
        var queued = await DetailAsync(env, claude);
        Assert.Contains(queued.GetProperty("messages").EnumerateArray(),
            m => m.GetProperty("content").GetString() == "then summarise" && m.GetProperty("status").GetString() == "queued");
        detail = await WaitAsync(env, claude, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2, "claude queued turn");
        Assert.Contains(Assistant(detail), m => m.Contains("Echo: then summarise", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Subscription_profiles_run_one_session_per_provider_and_the_rest_wait_in_order()
    {
        await using var env = await SetupAsync(new SessionOptions
        {
            MaxPerSubscriptionProvider = 1,
        }, tickets: 3);
        var first = (await StartAsync(env, "claudeCode", "[slow] first", ticket: 0)).GetProperty("id").GetString()!;
        await WaitAsync(env, first, d => Status(d) == "running", "first running");

        var second = await StartAsync(env, "claudeCode", "second", ticket: 1);
        Assert.Equal("queued", second.GetProperty("status").GetString());
        Assert.Equal(1, second.GetProperty("queuePosition").GetInt32());

        // Another provider is not blocked by Claude's subscription limit.
        var codex = (await StartAsync(env, "codex", "third", ticket: 2)).GetProperty("id").GetString()!;
        await WaitStatusAsync(env, codex, "idle");
        Assert.Equal("queued", Status(await DetailAsync(env, second.GetProperty("id").GetString()!)));

        // Stopping the first frees the slot.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{first}/stop");
        await WaitStatusAsync(env, first, "cancelled");
        var detail = await WaitAsync(env, second.GetProperty("id").GetString()!, d => Status(d) == "idle" && Assistant(d).Any(), "second ran");
        Assert.Contains(Assistant(detail), m => m.Contains("Echo: second", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Idle_sessions_stop_and_the_next_message_resumes_the_cli_session()
    {
        await using var env = await SetupAsync(new SessionOptions
        {
            IdleTimeout = TimeSpan.FromSeconds(1),
        });
        var id = (await StartAsync(env, "claudeCode", "Remember the number 7")).GetProperty("id").GetString()!;
        var detail = await WaitAsync(env, id, d => Status(d) == "completed", "idle timeout");
        Assert.Equal("idle_timeout", detail.GetProperty("session").GetProperty("statusCode").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
        {
            text = "Which number?",
        });
        await WaitAsync(env, id, d => Assistant(d).Any(m => m.Contains("Which number?", StringComparison.Ordinal)), "resumed reply");

        var spawns = env.Claude.Log().Where(e => e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "stream-json")
                                                 && e["args"]!.AsArray().Any(a => a!.GetValue<string>() == "--input-format")).ToList();
        Assert.True(spawns.Count >= 2, "expected a second spawn");
        Assert.Contains(spawns.Last()["args"]!.AsArray(), a => a!.GetValue<string>() == "--resume");
    }

    [Fact]
    public async Task Replay_after_seq_and_live_events_on_the_ticket_group()
    {
        await using var env = await SetupAsync();
        await using var hub = new HubConnectionBuilder()
            .WithUrl(env.Ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = env.Ctx.Cookie;
                o.Headers["Origin"] = env.Ctx.F.Origin;
            })
            .Build();
        var received = new List<JsonElement>();
        var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<JsonElement[]>("events", batch =>
        {
            lock (received)
            {
                foreach (var e in batch.Where(e => e.GetProperty("type").GetString() == "SessionEvent"))
                {
                    received.Add(e);
                    if (e.GetProperty("payload").GetProperty("type").GetString() == "turnCompleted")
                    {
                        turnDone.TrySetResult();
                    }
                }
            }
        });
        await hub.StartAsync();
        await hub.InvokeAsync("SubscribeTicket", env.Tickets[0]);

        var id = (await StartAsync(env, "codex", "Hello there")).GetProperty("id").GetString()!;
        await turnDone.Task.WaitAsync(WaitLimit);
        var detail = await WaitStatusAsync(env, id, "idle");

        List<long> live;
        lock (received)
        {
            live = [.. received.Select(e => e.GetProperty("payload").GetProperty("seq").GetInt64())];
            Assert.Contains(received, e => e.GetProperty("payload").GetProperty("type").GetString() == "delta");
        }

        Assert.Equal(live.Order(), live);

        var all = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}/events?afterSeq=0");
        Assert.False(all.GetProperty("gap").GetBoolean());
        var lastSeq = all.GetProperty("lastSeq").GetInt64();
        Assert.Equal(detail.GetProperty("session").GetProperty("lastSeq").GetInt64(), lastSeq);
        var replayed = all.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("seq").GetInt64()).ToList();
        Assert.Equal(live.Where(s => s <= lastSeq), replayed.Where(s => live.Contains(s)));

        var tail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}/events?afterSeq={replayed[^2]}");
        Assert.Equal([replayed[^1]], tail.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("seq").GetInt64()));

        var missing = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/sessions/nope", expected: HttpStatusCode.NotFound);
        Assert.Equal("not_found", missing.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Stopping_the_app_interrupts_active_sessions()
    {
        var env = await SetupAsync();
        await using (env)
        {
            var id = (await StartAsync(env, "claudeCode", "[slow] long")).GetProperty("id").GetString()!;
            await WaitStatusAsync(env, id, "running");

            var manager = env.Ctx.F.App.Services.GetRequiredService<SessionManager>();
            await manager.StopAsync(CancellationToken.None);
            var row = await manager.GetAsync(id);
            Assert.NotNull(row);
            Assert.Equal(KanbanShift.Modules.Sessions.Contracts.SessionStatus.Interrupted, row.Status);
            Assert.Equal("app_stopped", row.StatusCode);
        }
    }

    [Fact]
    public async Task Queued_session_launch_transitions_starting_to_running_without_spurious_idle()
    {
        await using var env = await SetupAsync();
        var id = (await StartAsync(env, "claudeCode", "Check launch status transitions")).GetProperty("id").GetString()!;
        var detail = await WaitStatusAsync(env, id, "idle");

        var statuses = Events(detail, "status")
            .Select(e => e.GetProperty("data").GetProperty("status").GetString()!)
            .ToList();
        Assert.Equal(["starting", "running", "idle"], statuses);
    }

    [Fact]
    public void Tool_action_classifier_normalizes_claude_codex_and_gemini_tools()
    {
        var read = ToolActionClassifier.Classify("Read", System.Text.Json.Nodes.JsonNode.Parse("""{"file_path":"src/app.ts"}"""));
        Assert.Equal("fileRead", read.Kind);
        Assert.Equal("src/app.ts", read.Path);

        var geminiRead = ToolActionClassifier.Classify("read_file", System.Text.Json.Nodes.JsonNode.Parse("""{"file_path":"README.md"}"""));
        Assert.Equal("fileRead", geminiRead.Kind);
        Assert.Equal("README.md", geminiRead.Path);

        var edit = ToolActionClassifier.Classify("Edit", System.Text.Json.Nodes.JsonNode.Parse("""{"file_path":"backend/Program.cs"}"""));
        Assert.Equal("fileEdit", edit.Kind);
        Assert.Equal("backend/Program.cs", edit.Path);
        Assert.Contains("Program.cs", edit.Summary, StringComparison.Ordinal);

        var codexEdit = ToolActionClassifier.Classify("fileChange", System.Text.Json.Nodes.JsonNode.Parse("""{"changes":[{"path":"a.cs"},{"path":"b.cs"}]}"""));
        Assert.Equal("fileEdit", codexEdit.Kind);
        Assert.Equal("a.cs", codexEdit.Path);
        Assert.Equal("Edit 2 files", codexEdit.Summary);

        var search = ToolActionClassifier.Classify("Grep", System.Text.Json.Nodes.JsonNode.Parse("""{"pattern":"AuthExpired","path":"backend"}"""));
        Assert.Equal("search", search.Kind);
        Assert.Equal("AuthExpired", search.Query);
        Assert.Equal("backend", search.Path);

        var todo = ToolActionClassifier.Classify("TodoWrite", System.Text.Json.Nodes.JsonNode.Parse("""{"todos":[{"content":"a"},{"content":"b"}]}"""));
        Assert.Equal("todoManagement", todo.Kind);

        var mcp = ToolActionClassifier.Classify("mcp__kanbanshift__kanbanshift_get_ticket_context", null);
        Assert.Equal("mcpTool", mcp.Kind);
        Assert.Equal("kanbanshift", mcp.Server);
        Assert.Equal("kanbanshift_get_ticket_context", mcp.Tool);

        var web = ToolActionClassifier.Classify("WebFetch", System.Text.Json.Nodes.JsonNode.Parse("""{"url":"https://example.com/docs"}"""));
        Assert.Equal("webFetch", web.Kind);
        Assert.Equal("https://example.com/docs", web.Url);

        var testCmd = ToolActionClassifier.Classify("Bash", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"cd frontend && npm test"}"""));
        Assert.Equal("commandRun", testCmd.Kind);
        Assert.Equal("test", testCmd.Category);

        var buildCmd = ToolActionClassifier.Classify("commandExecution", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"dotnet build kanban-shift.slnx"}"""));
        Assert.Equal("commandRun", buildCmd.Kind);
        Assert.Equal("build", buildCmd.Category);

        var gitCmd = ToolActionClassifier.Classify("run_shell_command", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"git status"}"""));
        Assert.Equal("commandRun", gitCmd.Kind);
        Assert.Equal("git", gitCmd.Category);

        var searchCmd = ToolActionClassifier.Classify("PowerShell", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"rg AuthExpired backend"}"""));
        Assert.Equal("commandRun", searchCmd.Kind);
        Assert.Equal("search", searchCmd.Category);

        var readCmd = ToolActionClassifier.Classify("Bash", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"cat README.md | head -n 5"}"""));
        Assert.Equal("commandRun", readCmd.Kind);
        Assert.Equal("read", readCmd.Category);

        var otherCmd = ToolActionClassifier.Classify("Bash", System.Text.Json.Nodes.JsonNode.Parse("""{"command":"make deploy"}"""));
        Assert.Equal("commandRun", otherCmd.Kind);
        Assert.Equal("other", otherCmd.Category);

        var unknown = ToolActionClassifier.Classify("CustomTool", null);
        Assert.Equal("other", unknown.Kind);
    }

    [Fact]
    public async Task Follow_up_queue_endpoints_list_and_cancel_queued_messages_before_dispatch()
    {
        await using var env = await SetupAsync();
        var id = (await StartAsync(env, "claudeCode", "[slow] First turn")).GetProperty("id").GetString()!;
        await WaitAsync(env, id, d => Status(d) == "running" && Assistant(d).Any(), "first turn running");

        await SendAsync(env, id, "Second queued message");
        await SendAsync(env, id, "Third queued message");

        var queue = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}/queue");
        var items = queue.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("Second queued message", items[0].GetProperty("text").GetString());
        Assert.Equal("Third queued message", items[1].GetProperty("text").GetString());

        var firstQueuedId = items[0].GetProperty("id").GetString()!;
        var cancelled = await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/sessions/{id}/queue/{Uri.EscapeDataString(firstQueuedId)}");
        Assert.Equal(firstQueuedId, cancelled.GetProperty("id").GetString());
        Assert.Equal("Second queued message", cancelled.GetProperty("text").GetString());

        // Cancelling the same message twice returns 404.
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/sessions/{id}/queue/{Uri.EscapeDataString(firstQueuedId)}", expected: HttpStatusCode.NotFound);

        var remaining = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}/queue");
        var remainingItem = Assert.Single(remaining.EnumerateArray());
        Assert.Equal("Third queued message", remainingItem.GetProperty("text").GetString());

        // Once all turns complete, the cancelled message was never sent while the remaining queued message ran cleanly.
        var detail = await WaitAsync(env, id, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2, "remaining queued turn completed");
        Assert.DoesNotContain(Assistant(detail), m => m.Contains("Second queued message", StringComparison.Ordinal));
        Assert.Contains(Assistant(detail), m => m.Contains("Third queued message", StringComparison.Ordinal));

        var emptyQueue = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{id}/queue");
        Assert.Empty(emptyQueue.EnumerateArray());

        // Attempting to cancel an already-dispatched message returns 409 Conflict (already_dispatched).
        var dispatchedUserId = detail.GetProperty("messages").EnumerateArray()
            .First(m => m.GetProperty("role").GetString() == "user" && m.GetProperty("status").GetString() == "complete")
            .GetProperty("id").GetString()!;
        var conflict = await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/sessions/{id}/queue/{Uri.EscapeDataString(dispatchedUserId)}",
            expected: HttpStatusCode.Conflict);
        Assert.Equal("already_dispatched", conflict.GetProperty("code").GetString());

        // Missing session returns 404.
        await env.Ctx.JsonAsync(HttpMethod.Get, "/api/sessions/does-not-exist/queue", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Api_key_profile_auth_events_do_not_poison_or_clear_subscription_auth_state()
    {
        await using var env = await SetupAsync(tickets: 2);
        var registry = env.Ctx.F.App.Services.GetRequiredService<IProviderRegistry>();

        var apiProfile = await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/profiles", new
        {
            name = "Test API Key",
            authMode = "apiKey",
            apiKey = "sk-ant-api03-test-key-0001",
            defaultModel = "sonnet",
        });
        var apiProfileId = apiProfile.GetProperty("id").GetString()!;

        // 1. An auth_expired failure on an API-key profile must NOT poison the provider's Subscription auth_state.
        var failedStart = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            profileId = apiProfileId,
            mode = "ask",
            text = "[auth-expired] invalid key",
        });
        var failedId = failedStart.GetProperty("id").GetString()!;
        var failedDetail = await WaitStatusAsync(env, failedId, "failed");
        Assert.Equal("auth_expired", failedDetail.GetProperty("session").GetProperty("statusCode").GetString());

        var providersAfterApiFail = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeAfterApiFail = providersAfterApiFail.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("loggedIn", claudeAfterApiFail.GetProperty("auth").GetProperty("state").GetString());

        // 2. A successful turn on an API-key profile must NOT clear a genuinely expired Subscription auth_state.
        await registry.MarkAuthExpiredAsync(ProviderKind.ClaudeCode, "Subscription OAuth expired", TestContext.Current.CancellationToken);
        var okApiStart = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            profileId = apiProfileId,
            mode = "ask",
            text = "Succeed on API key",
        });
        var okApiId = okApiStart.GetProperty("id").GetString()!;
        await WaitStatusAsync(env, okApiId, "idle");

        var providersAfterApiOk = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeAfterApiOk = providersAfterApiOk.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("expired", claudeAfterApiOk.GetProperty("auth").GetProperty("state").GetString());

        // 3. A successful turn on the Subscription profile DOES clear Subscription auth_state back to loggedIn.
        var okSubStart = await StartAsync(env, "claudeCode", "Succeed on Subscription", ticket: 1);
        var okSubId = okSubStart.GetProperty("id").GetString()!;
        await WaitStatusAsync(env, okSubId, "idle");

        var providersAfterSubOk = await env.Ctx.JsonAsync(HttpMethod.Get, "/api/providers");
        var claudeAfterSubOk = providersAfterSubOk.EnumerateArray().Single(p => p.GetProperty("kind").GetString() == "claudeCode");
        Assert.Equal("loggedIn", claudeAfterSubOk.GetProperty("auth").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Queue_endpoints_protect_workflow_and_opening_prompts_and_unwind_waiting_for_lease()
    {
        await using var env = await SetupAsync(new SessionOptions
        {
            MaxConcurrent = 1,
        }, tickets: 3);
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();

        // Occupy the single concurrency slot so newly created sessions stay queued.
        var blockerId = (await StartAsync(env, "claudeCode", "[slow] Hold slot", ticket: 0)).GetProperty("id").GetString()!;
        await WaitStatusAsync(env, blockerId, "running");

        // 1. Queued workflow step session: queue list is empty and cancelling its opening prompt returns 409 not_cancellable.
        var wfSession = await sessions.StartAsync(new StartSessionRequest(env.Tickets[1], ProviderKind.ClaudeCode, AgentMode.Ask, "Synthetic workflow brief")
        {
            WorkflowStep = "explain",
        }, TestContext.Current.CancellationToken);
        Assert.Equal(SessionStatus.Queued, wfSession.Status);
        var wfDetail = await DetailAsync(env, wfSession.Id);
        var wfOpeningMsgId = Assert.Single(wfDetail.GetProperty("messages").EnumerateArray()).GetProperty("id").GetString()!;

        var wfQueue = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{wfSession.Id}/queue");
        Assert.Empty(wfQueue.EnumerateArray());

        var wfCancel = await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/sessions/{wfSession.Id}/queue/{Uri.EscapeDataString(wfOpeningMsgId)}",
            expected: HttpStatusCode.Conflict);
        Assert.Equal("not_cancellable", wfCancel.GetProperty("code").GetString());

        // 2. Queued standalone session: opening prompt (seq_first == 1) is excluded & not_cancellable, while follow-ups ARE cancellable.
        var standaloneQueuedId = (await StartAsync(env, "claudeCode", "Opening prompt", ticket: 2)).GetProperty("id").GetString()!;
        await SendAsync(env, standaloneQueuedId, "Queued follow-up while waiting");

        var standaloneDetail = await DetailAsync(env, standaloneQueuedId);
        var standaloneMsgs = standaloneDetail.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(2, standaloneMsgs.Count);
        var openingId = standaloneMsgs[0].GetProperty("id").GetString()!;
        var followUpId = standaloneMsgs[1].GetProperty("id").GetString()!;

        var standaloneQueue = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{standaloneQueuedId}/queue");
        var onlyFollowUp = Assert.Single(standaloneQueue.EnumerateArray());
        Assert.Equal(followUpId, onlyFollowUp.GetProperty("id").GetString());

        var openingCancel = await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/sessions/{standaloneQueuedId}/queue/{Uri.EscapeDataString(openingId)}",
            expected: HttpStatusCode.Conflict);
        Assert.Equal("not_cancellable", openingCancel.GetProperty("code").GetString());

        var cancelledFollowUp = await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/sessions/{standaloneQueuedId}/queue/{Uri.EscapeDataString(followUpId)}");
        Assert.Equal("Queued follow-up while waiting", cancelledFollowUp.GetProperty("text").GetString());

        // Clean up queued sessions and release the slot blocker.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{wfSession.Id}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{standaloneQueuedId}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{blockerId}/stop");
        await WaitStatusAsync(env, blockerId, "cancelled");

        // 3. Standalone Write Chat in WaitingForLease returns cleanly to Idle when its last queued message is cancelled.
        var writeId = (await StartWriteAsync(env, "claudeCode", 0, "Initial write turn")).GetProperty("id").GetString()!;
        await WaitStatusAsync(env, writeId, "idle");
        Assert.Null(await leases.HolderAsync(env.Repo.Path));

        var leaseHolderId = WorkspaceLeaseHolders.ForTerminal("term-lease-test");
        var conflictHolder = await leases.TryAcquireAsync(env.Repo.Path, "session", leaseHolderId, env.Tickets[0], TestContext.Current.CancellationToken);
        Assert.Null(conflictHolder);

        try
        {
            await SendAsync(env, writeId, "Blocked write follow-up");
            var waiting = await WaitStatusAsync(env, writeId, "queued");
            Assert.Equal(SessionQueueCodes.WorkspaceBusy, waiting.GetProperty("session").GetProperty("statusCode").GetString());

            var waitingQueue = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{writeId}/queue");
            var blockedMsgId = Assert.Single(waitingQueue.EnumerateArray()).GetProperty("id").GetString()!;

            var cancelledBlocked = await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/sessions/{writeId}/queue/{Uri.EscapeDataString(blockedMsgId)}");
            Assert.Equal("Blocked write follow-up", cancelledBlocked.GetProperty("text").GetString());

            var unwound = await DetailAsync(env, writeId);
            Assert.Equal("idle", Status(unwound));
            Assert.Equal(JsonValueKind.Null, unwound.GetProperty("session").GetProperty("statusCode").ValueKind);
        }
        finally
        {
            await leases.ReleaseAsync(leaseHolderId, TestContext.Current.CancellationToken);
        }
    }
}
