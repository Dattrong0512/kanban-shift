using System.Net;
using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>M11 integration tests with FakeGemini: streaming, policy denials, read-only refusal, cancel, resume, isolation and MCP.</summary>
public sealed class HeadlessProvidersTest
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private sealed record Env(Ctx Ctx, GitTestRepo Repo, FakeAgent Gemini, string ProjectId, string[] Tickets, ProviderTests.CapturingTerminal Terminal) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Ctx.DisposeAsync();
            Gemini.Dispose();
            Repo.Dispose();
        }
    }

    private static async Task<Env> SetupAsync(int tickets = 2, SessionOptions? options = null, bool registerPaths = true)
    {
        var fake = await FakeAtlassianMcp.StartAsync();
        var terminal = new ProviderTests.CapturingTerminal();
        var f = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton<KanbanShift.Infrastructure.Processes.ITerminalLauncher>(terminal);
            s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
            if (options is not null)
            {
                s.AddSingleton(options);
            }
        });
        var (cookie, csrf) = await f.LoginAsync();
        var ctx = new Ctx(f, fake, cookie, csrf);
        var repo = await GitTestRepo.CreateAsync();
        var gemini = FakeAgent.Create(ProviderKind.GeminiCli);

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;
        await ctx.ConnectAsync();
        var keys = Enumerable.Range(1, tickets).Select(i => $"M11-{i}").ToArray();
        foreach (var key in keys)
        {
            ctx.Fake.AddIssue(key, "Headless ticket " + key, "As a user I want read-only Ask.");
        }

        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = keys,
        });
        var ticketIds = imported.EnumerateArray().Select(t => t.GetProperty("ticketId").GetString()!).ToArray();
        if (registerPaths)
        {
            await ctx.JsonAsync(HttpMethod.Put, "/api/providers/additional/geminiCli/path", new
            {
                path = gemini.Exe,
            });
        }

        return new Env(ctx, repo, gemini, projectId, ticketIds, terminal);
    }

    private static Task<JsonElement> StartAsync(Env env, string provider, string text, string mode = "ask", int ticket = 0,
        HttpStatusCode expected = HttpStatusCode.OK) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/sessions", new
        {
            provider,
            mode,
            text,
        }, expected);

    private static async Task SignInAgainAsync(Env env)
    {
        var blocked = await StartAsync(env, "geminiCli", "Before sign-in", expected: HttpStatusCode.BadRequest);
        Assert.Equal("provider_blocked", blocked.GetProperty("code").GetString());

        // Simulate a new sign-in in the fixture's isolated Gemini home. Exercise the real file watcher.
        var services = env.Ctx.F.App.Services;
        var home = AdditionalCli.ProviderHome(ProviderKind.GeminiCli, services.GetRequiredService<AppPaths>());
        var folder = Directory.CreateDirectory(Path.Combine(home, ".gemini"));
        var ct = TestContext.Current.CancellationToken;
        await File.AppendAllTextAsync(Path.Combine(folder.FullName, "oauth_creds.json"), " ", ct);
        var cli = services.GetRequiredService<AdditionalCli>();
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if ((await cli.ListAsync(ct)).Single().ReadyForAsk)
            {
                return;
            }

            await Task.Delay(100, ct);
        }

        throw new TimeoutException("Gemini did not detect the simulated sign-in.");
    }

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

    [Fact]
    public async Task Unverified_or_write_mode_or_workflow_steps_are_blocked()
    {
        const string Provider = "geminiCli";
        await using var env = await SetupAsync(registerPaths: false);

        // Before probing, the CLI is blocked fail-closed.
        var blocked = await StartAsync(env, Provider, "Hello", expected: HttpStatusCode.BadRequest);
        Assert.Equal("provider_blocked", blocked.GetProperty("code").GetString());

        // A fake missing required flags stays blocked even after path configuration.
        env.Gemini.SetState(new
        {
            help = "--prompt --output-format stream-json",
        });
        var badCheck = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/providers/additional/{Provider}/path", new
        {
            path = env.Gemini.Exe,
        });
        Assert.False(badCheck.GetProperty("readyForAsk").GetBoolean());
        Assert.Contains("read-only", badCheck.GetProperty("blockedReason").GetString(), StringComparison.Ordinal);
        var stillBlocked = await StartAsync(env, Provider, "Hello", expected: HttpStatusCode.BadRequest);
        Assert.Equal("provider_blocked", stillBlocked.GetProperty("code").GetString());

        // Legacy non-ACP CLI: Ask becomes ready, while Write and Workflow stay blocked (no host approval).
        env.Gemini.SetState(new
        {
            version = "0.73.0",
            help = "--prompt --output-format stream-json --approval-mode plan --resume --allowed-mcp-server-names",
        });
        var ready = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/providers/additional/{Provider}/path", new
        {
            path = env.Gemini.Exe,
        });
        Assert.True(ready.GetProperty("readyForAsk").GetBoolean());
        Assert.Equal(AgentCapabilities.NoHostApproval, ready.GetProperty("writeBlockedReason").GetString());

        var writeBlocked = await StartAsync(env, Provider, "Edit files", mode: "write", expected: HttpStatusCode.BadRequest);
        Assert.Equal("provider_blocked", writeBlocked.GetProperty("code").GetString());
        Assert.Contains("host approval", writeBlocked.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        var workflowBlocked = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            codeProvider = Provider,
        }, HttpStatusCode.Conflict);
        Assert.Equal("provider_blocked", workflowBlocked.GetProperty("code").GetString());

        // Restore full ACP 0.74.0 flags: Ask, Write, and Workflow become ready.
        env.Gemini.SetState(new
        {
            version = "0.74.0",
        });
        var acpReady = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/providers/additional/{Provider}/path", new
        {
            path = env.Gemini.Exe,
        });
        Assert.True(acpReady.GetProperty("readyForAsk").GetBoolean());
        Assert.Equal(JsonValueKind.Null, acpReady.GetProperty("writeBlockedReason").ValueKind);
        Assert.True(acpReady.GetProperty("capabilities").GetProperty("approvalRequests").GetBoolean());

        // D5: sign-in is the CLI's own, in a console, in KanbanShift's home for it.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/providers/{Provider}/login");
        var (_, executable, _, environment) = Assert.Single(env.Terminal.Opened);
        Assert.Equal(env.Gemini.Exe, executable, ignoreCase: true);
        Assert.StartsWith(env.Ctx.F.App.Services.GetRequiredService<AppPaths>().Providers, environment!["GEMINI_CLI_HOME"], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Full_lifecycle_streams_blocks_policy_denials_refuses_writes_isolates_mcp_cancels_and_resumes()
    {
        const string Provider = "geminiCli";
        await using var env = await SetupAsync();
        var fake = env.Gemini;
        var paths = env.Ctx.F.App.Services.GetRequiredService<AppPaths>();
        string[] scrubbedKeys = ["GEMINI_API_KEY", "GOOGLE_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY"];
        var previousEnv = scrubbedKeys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("GEMINI_API_KEY", "sk-gemini-never-pass");
            Environment.SetEnvironmentVariable("GOOGLE_API_KEY", "sk-google-never-pass");
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "sk-openai-never-pass");
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-anthropic-never-pass");

            // 1. Start -> stream -> tool call.
            var started = await StartAsync(env, Provider, "[tool] Explain the ticket");
            var id = started.GetProperty("id").GetString()!;
            Assert.Equal("none", started.GetProperty("steering").GetString());
            var detail = await WaitAsync(env, id, d => Status(d) == "idle" && Assistant(d).Any(), "first reply");
            Assert.Contains(Assistant(detail), m => m.Contains("Echo: [tool] Explain the ticket", StringComparison.Ordinal));
            var seqs = detail.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("seq").GetInt64()).ToList();
            Assert.Equal(seqs.Order(), seqs);
            Assert.Equal(seqs.Count, seqs.Distinct().Count());
            Assert.Single(Events(detail, "started"));
            Assert.Single(Events(detail, "toolStarted"));
            Assert.Single(Events(detail, "toolCompleted"));
            Assert.Empty(Events(detail, "policyDenied"));

            // Verify workspace isolation, scrubbed env, isolated home, exclusive MCP proxy (and no Bearer token in argv).
            var spawns = fake.Log().Where(e => e["cwd"]?.GetValue<string>() is { } cwd
                                               && string.Equals(Path.GetFullPath(cwd).TrimEnd('\\'), Path.GetFullPath(env.Repo.Path).TrimEnd('\\'),
                                                   StringComparison.OrdinalIgnoreCase)).ToList();
            var firstSpawn = Assert.Single(spawns);
            var argv = firstSpawn["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
            Assert.DoesNotContain(argv, a => a.Contains("Bearer", StringComparison.OrdinalIgnoreCase));
            var envNames = firstSpawn["env"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.DoesNotContain("GEMINI_API_KEY", envNames);
            Assert.DoesNotContain("GOOGLE_API_KEY", envNames);
            Assert.DoesNotContain("OPENAI_API_KEY", envNames);
            Assert.DoesNotContain("ANTHROPIC_API_KEY", envNames);

            Assert.Equal(Path.Combine(paths.Providers, "gemini"), firstSpawn["geminiHome"]!.GetValue<string>());
            Assert.Equal(["kanbanshift"], firstSpawn["geminiMcpServers"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Contains("--acp", argv);
            Assert.Contains("--approval-mode", argv);
            Assert.Contains("plan", argv);
            Assert.Contains("--policy", argv);
            Assert.Contains("--admin-policy", argv);
            Assert.Contains("--allowed-mcp-server-names", argv);
            var privateConfigPath = firstSpawn["geminiSettingsPath"]!.GetValue<string>();
            var privatePolicyPath = firstSpawn["geminiPolicyPath"]!.GetValue<string>();

            Assert.True(File.Exists(privateConfigPath));
            Assert.True(File.Exists(privatePolicyPath));

            // 2. Policy-blocked approval: forbidden git command emits policyDenied and never opens a pending approval card.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
            {
                text = "Ship it [approval:git push origin main]",
            });
            detail = await WaitAsync(env, id, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2, "policy denial turn");
            Assert.Empty(Events(detail, "approvalRequested"));
            var denied = Assert.Single(Events(detail, "policyDenied")).GetProperty("data");
            Assert.Contains("git push", denied.GetProperty("reason").GetString(), StringComparison.Ordinal);
            Assert.Contains(Assistant(detail), m => m.Contains("denied git push origin main", StringComparison.Ordinal));

            // 3. Read-only refuses file write (even when scripted writeFiles exist in the scenario).
            fake.SetScenario(new
            {
                responses = new[]
                {
                    new
                    {
                        match = "Write file test",
                        text = "Attempted write",
                        writeFiles = new Dictionary<string, string>
                        {
                            ["should-not-exist.txt"] = "hacked",
                        },
                    },
                },
            });
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
            {
                text = "Write file test [write:should-not-exist.txt]",
            });
            detail = await WaitAsync(env, id, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 3, "read-only write refusal");
            Assert.False(File.Exists(Path.Combine(env.Repo.Path, "should-not-exist.txt")));
            Assert.Empty(await env.Repo.GitAsync("status", "--porcelain"));
            Assert.Equal(2, Events(detail, "policyDenied").Count());

            // 4. Cancel / interrupt a slow streaming turn, then stop (cleans up private config) and resume.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
            {
                text = "[slow] stream long reply",
            });
            await WaitAsync(env, id, d => Status(d) == "running" && d.GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("status").GetString() == "partial"),
                "slow turn streaming");
            using (var interruptRes = await env.Ctx.SendAsync(HttpMethod.Post, $"/api/sessions/{id}/interrupt"))
            {
                Assert.Equal(HttpStatusCode.NoContent, interruptRes.StatusCode);
            }

            detail = await WaitAsync(env, id, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 4, "interrupted turn");
            var lastTurn = Events(detail, "turnCompleted").Last().GetProperty("data");
            Assert.Equal("interrupted", lastTurn.GetProperty("status").GetString());

            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop");
            await WaitAsync(env, id, d => Status(d) == "cancelled", "stopped session");
            Assert.False(File.Exists(privateConfigPath), "private MCP config must be deleted when session ends");
            Assert.False(File.Exists(privatePolicyPath), "private policy file must be deleted when session ends");

            // 5. Resume the stopped session via ACP session/load with the captured CLI session id (and no history duplication).
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
            {
                text = "Resume check",
            });
            detail = await WaitAsync(env, id, d => Status(d) == "idle" && Assistant(d).Any(m => m.Contains("Echo: Resume check", StringComparison.Ordinal)),
                "resumed turn");
            Assert.DoesNotContain(Assistant(detail), m => m.Contains("HISTORICAL_REPLAY_IGNORED", StringComparison.Ordinal));
            var eventsPath = Path.Combine(fake.Dir, "fake-events.jsonl");
            Assert.True(File.Exists(eventsPath));
            var eventLines = File.ReadAllLines(eventsPath);
            Assert.Contains(eventLines, l => l.Contains("\"session/load\"", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var (key, value) in previousEnv)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    [Fact]
    public async Task Rate_limit_and_auth_expired_stop_sessions_and_subscription_limit_queues_second_session()
    {
        const string Provider = "geminiCli";
        await using var env = await SetupAsync(tickets: 2, options: new SessionOptions
        {
            MaxPerSubscriptionProvider = 1,
        });

        // [quota] reports usage and completes cleanly.
        var quotaId = (await StartAsync(env, Provider, "Check usage [quota]", ticket: 0)).GetProperty("id").GetString()!;
        var detail = await WaitAsync(env, quotaId, d => Status(d) == "idle" && Assistant(d).Any(), "quota reply");
        Assert.Equal(JsonValueKind.Object, detail.GetProperty("session").GetProperty("usage").ValueKind);

        // [rate-limited] stops with rate_limited, emits a single error payload (no duplicate error event), and omits API key profiles.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{quotaId}/messages", new
        {
            text = "Keep going [rate-limited]",
        });
        detail = await WaitAsync(env, quotaId, d => Status(d) == "failed", "rate limit failure");
        Assert.Equal("rate_limited", detail.GetProperty("session").GetProperty("statusCode").GetString());
        var rateDetail = detail.GetProperty("session").GetProperty("statusDetail").GetString()!;
        Assert.Contains("does not retry", rateDetail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Settings → Providers", rateDetail, StringComparison.Ordinal);
        Assert.DoesNotContain("API key", rateDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Events(detail, "error"));
        var rateTurn = Assert.Single(Events(detail, "turnCompleted"), e => e.GetProperty("data").GetProperty("status").GetString() == "failed");
        Assert.False(string.IsNullOrWhiteSpace(rateTurn.GetProperty("data").GetProperty("message").GetString()));

        // [auth-expired] stops with auth_expired, directs terminal re-auth inside the isolated home, and emits a single error payload.
        var authId = (await StartAsync(env, Provider, "Check auth [auth-expired]", ticket: 1)).GetProperty("id").GetString()!;
        detail = await WaitAsync(env, authId, d => Status(d) == "failed", "auth failure");
        Assert.Equal("auth_expired", detail.GetProperty("session").GetProperty("statusCode").GetString());
        var authDetail = detail.GetProperty("session").GetProperty("statusDetail").GetString()!;
        Assert.Contains("terminal", authDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isolated provider home", authDetail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Settings → Providers", authDetail, StringComparison.Ordinal);
        Assert.DoesNotContain("API key", authDetail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Events(detail, "error"));
        var authTurn = Assert.Single(Events(detail, "turnCompleted"));
        Assert.Equal("failed", authTurn.GetProperty("data").GetProperty("status").GetString());
        Assert.Equal("auth_expired", authTurn.GetProperty("data").GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(authTurn.GetProperty("data").GetProperty("message").GetString()));

        await SignInAgainAsync(env);

        // D5: at most 1 concurrent subscription session per provider.
        var first = (await StartAsync(env, Provider, "[slow] hold slot", ticket: 0)).GetProperty("id").GetString()!;
        await WaitAsync(env, first, d => Status(d) == "running", "first running");
        var second = await StartAsync(env, Provider, "waiting turn", ticket: 1);
        Assert.Equal("queued", second.GetProperty("status").GetString());
        Assert.Equal(SessionQueueCodes.SubscriptionLimit, second.GetProperty("statusCode").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{first}/stop");
        await WaitAsync(env, first, d => Status(d) == "cancelled", "first stopped");
        await WaitAsync(env, second.GetProperty("id").GetString()!, d => Status(d) == "idle" && Assistant(d).Any(), "second ran");
    }

    [Fact]
    public async Task Additional_cli_path_and_check_publish_provider_changed_events()
    {
        await using var env = await SetupAsync(tickets: 1, registerPaths: false);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(env.Ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = env.Ctx.Cookie;
                o.Headers["Origin"] = env.Ctx.F.Origin;
            })
            .Build();
        var kinds = new List<string>();
        var geminiSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checking = false;
        hub.On<JsonElement[]>("events", batch =>
        {
            lock (kinds)
            {
                foreach (var e in batch.Where(e => e.GetProperty("type").GetString() == ProviderEvents.Changed))
                {
                    var kind = e.GetProperty("payload").GetProperty("kind").GetString();
                    if (kind is null)
                    {
                        continue;
                    }

                    kinds.Add(kind);
                    if (kind == "geminiCli")
                    {
                        geminiSeen.TrySetResult();
                    }

                    if (checking && kinds.Count(k => k == "geminiCli") >= 2)
                    {
                        checkSeen.TrySetResult();
                    }
                }
            }
        });
        await hub.StartAsync(TestContext.Current.CancellationToken);

        await env.Ctx.JsonAsync(HttpMethod.Put, "/api/providers/additional/geminiCli/path", new
        {
            path = env.Gemini.Exe,
        });
        await geminiSeen.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        lock (kinds)
        {
            checking = true;
        }

        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/check-additional");
        await checkSeen.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Auth_expired_and_concurrent_stop_never_hang_or_leak_private_files()
    {
        const string Provider = "geminiCli";
        await using var env = await SetupAsync(tickets: 1);
        var fake = env.Gemini;
        var seenConfigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Rapid auth_expired / rate_limited failures exercise DisposeAsync racing ReadTurnAsync process exit.
        string[] directives = ["[auth-expired]", "[rate-limited]", "[auth-expired]", "[rate-limited]", "[auth-expired]"];
        for (var i = 0; i < directives.Length; i++)
        {
            var id = (await StartAsync(env, Provider, $"Race check {i} {directives[i]}")).GetProperty("id").GetString()!;
            var detail = await WaitAsync(env, id, d => Status(d) == "failed", $"rapid failure {i}");
            var expectedCode = directives[i] == "[auth-expired]" ? "auth_expired" : "rate_limited";
            Assert.Equal(expectedCode, detail.GetProperty("session").GetProperty("statusCode").GetString());
            if (expectedCode == "auth_expired")
            {
                await SignInAgainAsync(env);
            }
        }

        // Concurrent interrupt and stop during an active slow turn must also finish cleanly without hanging.
        var slowId = (await StartAsync(env, Provider, "[slow] concurrent stop race")).GetProperty("id").GetString()!;
        await WaitAsync(env, slowId, d => Status(d) == "running", "slow session running");
        var interruptTask = env.Ctx.SendAsync(HttpMethod.Post, $"/api/sessions/{slowId}/interrupt");
        var stopTask = env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{slowId}/stop");
        await Task.WhenAll(interruptTask, stopTask);
        using var interruptRes = await interruptTask;
        await WaitAsync(env, slowId, d => Status(d) == "cancelled", "concurrent stop cancelled");

        // Follow-up session confirms neither the ticket lock nor the subscription slot leaked.
        var followUp = (await StartAsync(env, Provider, "Still usable")).GetProperty("id").GetString()!;
        var okDetail = await WaitAsync(env, followUp, d => Status(d) == "idle" && Assistant(d).Any(), "follow-up after races");
        Assert.Contains(Assistant(okDetail), m => m.Contains("Echo: Still usable", StringComparison.Ordinal));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{followUp}/stop");
        await WaitAsync(env, followUp, d => Status(d) == "cancelled", "follow-up stopped");

        foreach (var entry in fake.Log())
        {
            if (entry["geminiSettingsPath"]?.GetValue<string>() is { Length: > 0 } path)
            {
                seenConfigs.Add(path);
            }

            if (entry["geminiPolicyPath"]?.GetValue<string>() is { Length: > 0 } policy)
            {
                seenConfigs.Add(policy);
            }
        }

        Assert.NotEmpty(seenConfigs);
        Assert.All(seenConfigs, path => Assert.False(File.Exists(path), $"private config leaked on disk: {path}"));
    }
}
