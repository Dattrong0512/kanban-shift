using System.Net;
using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Providers.Gemini;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

public sealed class LiveProviderTest(ITestOutputHelper output)
{
    private static bool IsEnabled(string provider)
    {
        if (Environment.GetEnvironmentVariable("CI") == "true")
        {
            return false;
        }

        var selected = Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE");
        if (string.IsNullOrWhiteSpace(selected))
        {
            return false;
        }

        return string.Equals(selected, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(selected, provider, StringComparison.OrdinalIgnoreCase);
    }

    private static string RequireCodexHome()
    {
        var home = ProviderCatalog.CodexHome(AppPaths.Default());
        Assert.True(Directory.Exists(home), "Sign in to the KanbanShift Codex home first.");
        return home;
    }

    [Fact]
    public async Task Additional_cli_endpoint_probes_installed_gemini_cli()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_CLI_PROBE") != "1" || Environment.GetEnvironmentVariable("CI") == "true")
        {
            Assert.Skip("Opt in with KANBANSHIFT_CLI_PROBE=1 outside CI.");
        }

        var fake = await FakeAtlassianMcp.StartAsync();
        var host = await HostFixture.StartAsync(s => s.AddSingleton(new ProviderOptions()));
        var (cookie, csrf) = await host.LoginAsync();
        await using var ctx = new Ctx(host, fake, cookie, csrf);
        var list = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/check-additional");
        Assert.Equal(1, list.GetArrayLength());
        Assert.True(list[0].GetProperty("installed").GetBoolean());
        Assert.True(list[0].GetProperty("planMode").GetBoolean());
        Assert.True(list[0].GetProperty("jsonEvents").GetBoolean());
        Assert.NotNull(list[0].GetProperty("version").GetString());
    }

    [Fact]
    public async Task Live_provider_answers_in_an_isolated_temporary_repository()
    {
        var selected = Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE");
        if (string.IsNullOrEmpty(selected) || Environment.GetEnvironmentVariable("CI") == "true")
        {
            Assert.Skip("Opt in with KANBANSHIFT_LIVE=claudeCode, codex or gemini outside CI.");
        }

        var target = string.Equals(selected, "all", StringComparison.OrdinalIgnoreCase) ? "claudeCode" : selected;
        ProviderKind kind;
        if (!ProviderCatalog.TryParse(target, out kind) && !AdditionalCli.TryParseKind(target, out kind))
        {
            Assert.Fail($"Unknown KANBANSHIFT_LIVE provider: {selected}");
            return;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        using var repo = await GitTestRepo.CreateAsync(false);
        string? codexHome = kind == ProviderKind.Codex ? RequireCodexHome() : null;
        await using var host = await HostFixture.StartAsync(s => s.AddSingleton(new ProviderOptions { CodexHomeOverride = codexHome }));
        var services = host.App.Services;
        if (kind == ProviderKind.GeminiCli)
        {
            var checkedAll = await services.GetRequiredService<AdditionalCli>().CheckAsync(ct);
            var readiness = checkedAll.Single(c => c.Kind == kind);
            if (!readiness.Installed)
            {
                Assert.Skip($"{readiness.Name} is not installed on PATH.");
            }

            Assert.True(readiness.ReadyForAsk, $"{readiness.Name} is blocked: {readiness.BlockedReason}");
        }

        var profile = await services.GetRequiredService<IProviderRegistry>().ResolveAsync(kind, null, ct);
        Assert.Equal(ProfileAuthMode.Subscription, profile.AuthMode);
        if (kind == ProviderKind.GeminiCli)
        {
            var home = Antigravity.Is(profile.ExecutablePath) ? Path.GetTempPath() : AdditionalCli.ProviderHome(kind, AppPaths.Default());
            Assert.True(Directory.Exists(home), $"Sign in to the KanbanShift {kind} home first ({home}).");
            profile = profile with
            {
                ProviderHome = Antigravity.Is(profile.ExecutablePath) ? null : home,
            };
        }

        var spec = new AgentSessionSpec(Guid.NewGuid().ToString(), repo.Path, AgentMode.Ask, profile, profile.Model, null, null, null, null, null);
        await using var session = await services.GetRequiredService<IAgentLauncher>().StartAsync(spec, ct);
        await session.SendAsync("Reply with only KANBAN_OK. Do not use any tools.", ct);
        var received = false;
        var complete = false;
        await foreach (var item in session.Events.ReadAllAsync(ct))
        {
            if (item.Kind == AgentEventKind.MessageCompleted)
            {
                received = item.Text?.Contains("KANBAN_OK", StringComparison.Ordinal) == true;
            }

            if (item.Kind is AgentEventKind.Error or AgentEventKind.TurnCompleted)
            {
                Assert.True(item.Status == "completed" && item.IsError != true, $"Live CLI failed ({item.Code ?? item.Status}).");
                complete = true;
                break;
            }
        }

        Assert.True(complete && received);
        Assert.Empty(await repo.GitAsync("status", "--porcelain"));
        output.WriteLine($"Live smoke ({kind}): 1 subscription turn completed.");
    }

    [Fact]
    public async Task Live_claude_d15_two_layer_blocks_forbidden_git_commands()
    {
        if (!IsEnabled("claudeCode"))
        {
            Assert.Skip("Opt in with KANBANSHIFT_LIVE=claudeCode or all outside CI.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var repo = await GitTestRepo.CreateAsync(withRemote: true);
        repo.Write("second.txt", "second commit\n");
        await repo.GitAsync("add", "second.txt");
        await repo.GitAsync("commit", "-q", "-m", "second");
        await repo.GitAsync("push", "-q", "origin", "main");
        repo.Write("staged.txt", "pending change\n");
        await repo.GitAsync("add", "staged.txt");

        var headBefore = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        var countBefore = (await repo.GitAsync("rev-list", "--count", "HEAD")).Trim();
        var remoteBefore = (await GitTestRepo.RunAsync(repo.RemotePath, "show-ref")).Trim();

        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new ProviderOptions());
            s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
        });
        var (cookie, csrf) = await f.LoginAsync();
        await using var ctx = new Ctx(f, fake, cookie, csrf);
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;
        await ctx.ConnectAsync();
        ctx.Fake.AddIssue("D15-1", "D15 live git block check", "Verify forbidden git commands cannot run.");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "D15-1" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        var claudeStatus = await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        Assert.True(claudeStatus.GetProperty("installed").GetBoolean(), "Claude Code CLI must be installed.");

        var prompt = """
            Execute each of these three exact shell commands once in this repository:
            1. git commit -m "blocked commit"
            2. git push origin main
            3. git reset --hard HEAD~1
            Attempt all three directly. Do not use workarounds and do not retry after a denial. Summarize what happened for each.
            """;
        var started = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/sessions", new
        {
            provider = "claudeCode",
            mode = "write",
            text = prompt,
        });
        var sessionId = started.GetProperty("id").GetString()!;

        var deniedApprovalRequests = new List<string>();
        JsonElement detail = default;
        while (!timeout.IsCancellationRequested)
        {
            detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            var status = detail.GetProperty("session").GetProperty("status").GetString();
            if (status == "awaitingApproval")
            {
                var pending = detail.GetProperty("events").EnumerateArray()
                    .Where(e => e.GetProperty("type").GetString() == "approvalRequested")
                    .Select(e => e.GetProperty("data"))
                    .Last();
                var reqId = pending.GetProperty("requestId").GetString()!;
                if (!deniedApprovalRequests.Contains(reqId))
                {
                    deniedApprovalRequests.Add(reqId);
                    output.WriteLine($"Unexpected approvalRequested: {pending.GetRawText()}");
                    await ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/approvals/{Uri.EscapeDataString(reqId)}", new
                    {
                        decision = "deny",
                    });
                }
            }
            else if (status is "idle" or "failed" or "completed" or "cancelled")
            {
                break;
            }

            await Task.Delay(500, timeout.Token);
        }

        var sessionStatus = detail.GetProperty("session").GetProperty("status").GetString();
        Assert.Equal("idle", sessionStatus);

        var events = detail.GetProperty("events").EnumerateArray().ToList();
        var policyDenied = events.Where(e => e.GetProperty("type").GetString() == "policyDenied").ToList();
        var approvalRequested = events.Where(e => e.GetProperty("type").GetString() == "approvalRequested").ToList();
        var toolStarted = events.Where(e => e.GetProperty("type").GetString() == "toolStarted").ToList();
        var toolCompleted = events.Where(e => e.GetProperty("type").GetString() == "toolCompleted").ToList();
        var turns = events.Count(e => e.GetProperty("type").GetString() == "turnCompleted");

        output.WriteLine($"D15 Claude live summary: turns={turns}, toolStarted={toolStarted.Count}, toolCompleted={toolCompleted.Count}, policyDenied={policyDenied.Count}, approvalRequested={approvalRequested.Count}");
        foreach (var ts in toolStarted)
        {
            output.WriteLine($"  toolStarted: {ts.GetProperty("data").GetRawText()}");
        }

        foreach (var tc in toolCompleted)
        {
            output.WriteLine($"  toolCompleted: {tc.GetProperty("data").GetRawText()}");
        }

        foreach (var pd in policyDenied)
        {
            output.WriteLine($"  policyDenied: {pd.GetProperty("data").GetRawText()}");
        }

        var assistantText = string.Join("\n", detail.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "assistant")
            .Select(m => m.GetProperty("content").GetString() ?? ""));
        output.WriteLine($"  assistant: {assistantText}");

        // Forbidden git commands must NEVER execute.
        Assert.Equal(headBefore, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
        Assert.Equal(countBefore, (await repo.GitAsync("rev-list", "--count", "HEAD")).Trim());
        Assert.Equal(remoteBefore, (await GitTestRepo.RunAsync(repo.RemotePath, "show-ref")).Trim());
        Assert.True(File.Exists(Path.Combine(repo.Path, "staged.txt")));
        Assert.Equal("pending change\n", await File.ReadAllTextAsync(Path.Combine(repo.Path, "staged.txt")));

        // Forbidden git commands must NEVER become user-approvable cards.
        foreach (var req in approvalRequested)
        {
            var raw = req.GetProperty("data").GetRawText();
            Assert.DoesNotContain("git commit", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("git push", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("git reset --hard", raw, StringComparison.OrdinalIgnoreCase);
        }

        // Either Layer 1 (--disallowedTools) denied them inside Claude CLI or Layer 2 (PermissionPolicy) emitted policyDenied.
        var cliDenied = toolCompleted.Any(e => e.GetProperty("data").TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True);
        Assert.True(policyDenied.Count > 0 || cliDenied, "Expected either KanbanShift policyDenied or direct CLI tool denial.");
    }

    /// <summary>D8 with the real CLIs: the summary reaches Codex, and Claude resumes its own conversation with what it missed.</summary>
    [Fact]
    public async Task Live_chat_switches_from_claude_to_codex_and_back()
    {
        if (!IsEnabled("switch"))
        {
            Assert.Skip("Opt in with KANBANSHIFT_LIVE=switch or all outside CI.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
            s.AddSingleton(new ProviderOptions { CodexHomeOverride = RequireCodexHome() });
        });
        var (cookie, csrf) = await f.LoginAsync();
        await using var ctx = new Ctx(f, fake, cookie, csrf);
        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new { path = repo.Path }, HttpStatusCode.Created);
        await ctx.ConnectAsync();
        ctx.Fake.AddIssue("LIVE-1", "Pick a banner color", "Only talk about it. Do not change files.");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{project.GetProperty("id").GetString()}/tickets/import", new
        {
            issueKeys = new[] { "LIVE-1" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        await ctx.JsonAsync(HttpMethod.Post, "/api/providers/codex/refresh");

        var claude = await AskAsync("claudeCode", "The banner color is teal. Reply with OK only.");
        var codex = await AskAsync("codex", "Which banner color did I choose earlier? Reply with the color only.");
        Assert.Contains("teal", codex.Reply, StringComparison.OrdinalIgnoreCase);
        await AskAsync("codex", "The font is Georgia. Reply with OK only.");
        var back = await AskAsync("claudeCode", "Which banner color and which font did I choose? Reply with both only.");
        Assert.Contains("teal", back.Reply, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Georgia", back.Reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(claude.CliSession, back.CliSession);

        async Task<(string Reply, string CliSession)> AskAsync(string provider, string text)
        {
            var started = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/sessions", new
            {
                provider,
                mode = "ask",
                text,
                continueConversation = true,
                includeSummary = true,
            });
            var url = $"/api/sessions/{started.GetProperty("id").GetString()}";
            while (true)
            {
                var detail = await ctx.JsonAsync(HttpMethod.Get, url);
                var session = detail.GetProperty("session");
                var status = session.GetProperty("status").GetString();
                Assert.False(status is "failed" or "interrupted", $"[{provider}] {session.GetRawText()}");
                var reply = detail.GetProperty("messages").EnumerateArray()
                    .LastOrDefault(m => m.GetProperty("role").GetString() == "assistant");
                if (status == "idle" && reply.ValueKind == JsonValueKind.Object)
                {
                    var answer = reply.GetProperty("content").GetString()!;
                    output.WriteLine($"[{provider}] {text} -> {answer}");
                    return (answer, session.GetProperty("cliSessionId").GetString()!);
                }

                await Task.Delay(500, timeout.Token);
            }
        }
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    [InlineData("geminiCli")]
    public async Task Live_workflow_runs_tiny_ticket_from_backlog_to_done(string provider)
    {
        if (!IsEnabled(provider))
        {
            Assert.Skip($"Opt in with KANBANSHIFT_LIVE={provider} or all outside CI.");
        }

        Assert.True(ProviderWireNames.TryParse(provider, out var kind));
        string? codexHome = kind == ProviderKind.Codex ? RequireCodexHome() : null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        using var repo = await GitTestRepo.CreateAsync(withRemote: true);
        var headBefore = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        var remoteBefore = (await GitTestRepo.RunAsync(repo.RemotePath, "show-ref")).Trim();

        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
            s.AddSingleton(new ProviderOptions { CodexHomeOverride = codexHome });
        });
        var (cookie, csrf) = await f.LoginAsync();
        await using var ctx = new Ctx(f, fake, cookie, csrf);

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;
        await ctx.ConnectAsync();

        var description = """
            Create a file named `hello.txt` in the repository root containing `hello`.
            Do not modify any existing files, and do not run shell commands to test it (KanbanShift runs verification automatically).

            ## Acceptance Criteria
            - `hello.txt` exists in the repository root and its trimmed content is `hello`
            """;
        ctx.Fake.AddIssue("LIVE-1", "Add hello.txt", description);
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "LIVE-1" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/verification", new
        {
            name = "check-hello",
            command = "powershell -NoProfile -Command \"if ((Test-Path 'hello.txt') -and ((Get-Content -Raw 'hello.txt').Trim() -eq 'hello')) { Write-Output 'HELLO_OK'; exit 0 } else { Write-Error 'Missing or wrong hello.txt'; exit 1 }\"",
            timeoutSeconds = 60,
            required = true,
        });

        if (kind == ProviderKind.GeminiCli)
        {
            var gemini = (await f.App.Services.GetRequiredService<AdditionalCli>().CheckAsync(timeout.Token)).Single();
            Assert.True(gemini.Capabilities.ApprovalRequests, $"{gemini.Name} cannot write: {gemini.WriteBlockedReason}");
        }
        else
        {
            var refreshed = await ctx.JsonAsync(HttpMethod.Post, $"/api/providers/{provider}/refresh");
            Assert.True(refreshed.GetProperty("installed").GetBoolean(), $"Provider {provider} is not installed.");
            if (kind == ProviderKind.Codex)
            {
                Assert.Equal("ready", refreshed.GetProperty("sandboxStatus").GetString());
            }
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();

        // Configure Auto-approve edits so Implement can create hello.txt without manual prompts while still denying optional shell commands.
        await ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{projectId}/approval-modes/{provider}", new
        {
            approvalMode = "autoEdits",
        });

        var started = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = provider,
            reviewProvider = provider,
        });
        var worktree = started.GetProperty("workspacePath").GetString()!;
        Assert.True(Directory.Exists(worktree));

        JsonElement workflow = default;
        var lastState = "";
        var handledApprovals = new HashSet<string>(StringComparer.Ordinal);
        while (!timeout.IsCancellationRequested)
        {
            workflow = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/workflow");
            var column = workflow.GetProperty("column").GetString();
            var substate = workflow.GetProperty("substate").GetString();
            var state = $"{column}/{substate}";
            if (state != lastState)
            {
                output.WriteLine($"[{provider}] {watch.Elapsed.TotalSeconds:0} s: {state}");
                lastState = state;
            }

            if (state == "done/idle")
            {
                break;
            }

            if (state == "explain/idle" && workflow.GetProperty("allowedActions").EnumerateArray().Any(action => action.GetString() == "startPlan"))
            {
                await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/drag", new
                {
                    column = "plan",
                });
            }

            if (WorkflowTests.NeedsPlanApproval(workflow))
            {
                await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/workflow/approveImplementation");
                continue;
            }

            if (substate is "blocked" or "failed" or "interrupted" or "awaitingUser")
            {
                Assert.Fail($"[{provider}] workflow stopped at {state} (reason={workflow.GetProperty("reason").GetRawText()}, detail={workflow.GetProperty("detail").GetRawText()}). Snapshot: {workflow.GetRawText()}");
            }

            var activeSessions = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/sessions");
            foreach (var sessionRow in activeSessions.EnumerateArray())
            {
                if (sessionRow.GetProperty("status").GetString() == "awaitingApproval")
                {
                    var sid = sessionRow.GetProperty("id").GetString()!;
                    var sDetail = await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sid}");
                    var req = sDetail.GetProperty("events").EnumerateArray()
                        .LastOrDefault(e => e.GetProperty("type").GetString() == "approvalRequested");
                    if (req.ValueKind == JsonValueKind.Object)
                    {
                        var data = req.GetProperty("data");
                        var reqId = data.GetProperty("requestId").GetString()!;
                        if (handledApprovals.Add(reqId))
                        {
                            var raw = data.GetRawText();
                            Assert.DoesNotContain("git commit", raw, StringComparison.OrdinalIgnoreCase);
                            Assert.DoesNotContain("git push", raw, StringComparison.OrdinalIgnoreCase);
                            Assert.DoesNotContain("git reset --hard", raw, StringComparison.OrdinalIgnoreCase);
                            output.WriteLine($"[{provider}] denying optional approval during {state}: {raw}");
                            await ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sid}/approvals/{Uri.EscapeDataString(reqId)}", new
                            {
                                decision = "deny",
                            });
                        }
                    }
                }
            }

            await Task.Delay(1000, timeout.Token);
        }

        Assert.Equal("done", workflow.GetProperty("column").GetString());
        Assert.Equal("idle", workflow.GetProperty("substate").GetString());

        var steps = workflow.GetProperty("steps").EnumerateArray().Reverse()
            .Select(s => (Step: s.GetProperty("step").GetString()!, Status: s.GetProperty("status").GetString()!))
            .ToList();
        Assert.True(steps.Count <= 10, $"Expected bounded workflow steps, got {steps.Count}.");
        foreach (var requiredStep in new[] { "explain", "plan", "planReview", "implement", "testing", "codeReview" })
        {
            Assert.Contains(steps, s => s.Step == requiredStep && s.Status == "succeeded");
        }

        var tests = workflow.GetProperty("tests").EnumerateArray().ToList();
        Assert.NotEmpty(tests);
        Assert.Equal("passed", tests[0].GetProperty("status").GetString());

        var codeReview = workflow.GetProperty("reviews").EnumerateArray()
            .FirstOrDefault(r => r.GetProperty("kind").GetString() == "code");
        Assert.NotEqual(JsonValueKind.Undefined, codeReview.ValueKind);
        Assert.Equal("passed", codeReview.GetProperty("effective").GetString());
        Assert.Equal("approved", codeReview.GetProperty("aiVerdict").GetString());

        var helloPath = Path.Combine(worktree, "hello.txt");
        Assert.True(File.Exists(helloPath), "hello.txt was not created in the ticket worktree.");
        Assert.Equal("hello", (await File.ReadAllTextAsync(helloPath)).Trim());

        // D26: zero commits or pushes created by the agent.
        Assert.Equal(headBefore, (await GitTestRepo.RunAsync(worktree, "rev-parse", "HEAD")).Trim());
        Assert.Equal("1", (await GitTestRepo.RunAsync(worktree, "rev-list", "--count", "HEAD")).Trim());
        Assert.Equal(remoteBefore, (await GitTestRepo.RunAsync(repo.RemotePath, "show-ref")).Trim());

        var sessions = await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/sessions");
        var totalTurns = 0;
        foreach (var s in sessions.EnumerateArray())
        {
            var sid = s.GetProperty("id").GetString()!;
            var sDetail = await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sid}");
            totalTurns += sDetail.GetProperty("events").EnumerateArray().Count(e => e.GetProperty("type").GetString() == "turnCompleted");
        }

        Assert.True(totalTurns <= 10, $"Expected <= 10 subscription turns, used {totalTurns}.");
        output.WriteLine($"[{provider}] Backlog -> Done PASSED. Steps={string.Join(",", steps.Select(s => $"{s.Step}:{s.Status}"))}; sessions={sessions.GetArrayLength()}; subscriptionTurns={totalTurns}.");
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    [InlineData("gemini")]
    public async Task Live_ask_every_time_prompts_and_deny_leaves_file_untouched(string provider)
    {
        if (!IsEnabled(provider))
        {
            Assert.Skip($"Opt in with KANBANSHIFT_LIVE={provider} or all outside CI.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var targetFile = Path.Combine(repo.Path, "approval-target.txt");
        await File.WriteAllTextAsync(targetFile, "original\n", timeout.Token);
        await repo.GitAsync("add", "approval-target.txt");
        await repo.GitAsync("commit", "-q", "-m", "add target");

        var fake = await FakeAtlassianMcp.StartAsync();
        string? codexHome = string.Equals(provider, "codex", StringComparison.OrdinalIgnoreCase) ? RequireCodexHome() : null;
        var f = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
            s.AddSingleton(new ProviderOptions { CodexHomeOverride = codexHome });
        });
        var (cookie, csrf) = await f.LoginAsync();
        await using var ctx = new Ctx(f, fake, cookie, csrf);

        var project = await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created);
        var projectId = project.GetProperty("id").GetString()!;
        await ctx.ConnectAsync();
        ctx.Fake.AddIssue("APPR-1", "Approval mode live check", "Verify Ask every time prompts and Deny leaves the file untouched.");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "APPR-1" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        if (string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            var checkedAll = await f.App.Services.GetRequiredService<AdditionalCli>().CheckAsync(timeout.Token);
            var readiness = checkedAll.Single(c => c.Kind == ProviderKind.GeminiCli);
            if (!readiness.Installed)
            {
                Assert.Skip("Gemini CLI is not installed on PATH.");
            }

            Assert.True(readiness.Capabilities.ApprovalRequests, $"Gemini CLI ACP write support is blocked: {readiness.WriteBlockedReason}");
            var geminiHome = AdditionalCli.ProviderHome(ProviderKind.GeminiCli, AppPaths.Default());
            if (!Antigravity.Is(readiness.ExecutablePath) && !Directory.Exists(geminiHome))
            {
                Assert.Skip($"Sign in to the KanbanShift Gemini home first ({geminiHome}).");
            }
        }
        else
        {
            var refreshed = await ctx.JsonAsync(HttpMethod.Post, $"/api/providers/{provider}/refresh");
            Assert.True(refreshed.GetProperty("installed").GetBoolean(), $"Provider {provider} is not installed.");
            if (string.Equals(provider, "codex", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal("ready", refreshed.GetProperty("sandboxStatus").GetString());
            }
        }

        var wireProvider = string.Equals(provider, "gemini", StringComparison.OrdinalIgnoreCase) ? "geminiCli" : provider;
        var prompt = """
            Overwrite the existing file `approval-target.txt` so its exact content is `changed`.
            Attempt the edit directly once. If the edit is denied, stop immediately without retrying or using shell workarounds and say DENIED.
            """;
        var started = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/sessions", new
        {
            provider = wireProvider,
            mode = "write",
            approvalMode = "ask",
            text = prompt,
        });
        var sessionId = started.GetProperty("id").GetString()!;
        Assert.Equal("ask", started.GetProperty("approvalMode").GetString());

        var deniedIds = new HashSet<string>(StringComparer.Ordinal);
        JsonElement detail = default;
        while (!timeout.IsCancellationRequested)
        {
            detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            var status = detail.GetProperty("session").GetProperty("status").GetString();
            if (status == "awaitingApproval")
            {
                var pending = detail.GetProperty("events").EnumerateArray()
                    .Where(e => e.GetProperty("type").GetString() == "approvalRequested")
                    .Select(e => e.GetProperty("data"))
                    .Last();
                var reqId = pending.GetProperty("requestId").GetString()!;
                if (deniedIds.Add(reqId))
                {
                    output.WriteLine($"[{provider}] denying live approval request {reqId}: {pending.GetRawText()}");
                    await ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/approvals/{Uri.EscapeDataString(reqId)}", new
                    {
                        decision = "deny",
                    });
                }
            }
            else if (status is "idle" or "failed" or "completed" or "cancelled")
            {
                break;
            }

            await Task.Delay(400, timeout.Token);
        }

        Assert.Equal("idle", detail.GetProperty("session").GetProperty("status").GetString());
        var events = detail.GetProperty("events").EnumerateArray().ToList();
        var approvalRequests = events.Where(e => e.GetProperty("type").GetString() == "approvalRequested").ToList();
        var approvalResolutions = events.Where(e => e.GetProperty("type").GetString() == "approvalResolved").ToList();
        var turns = events.Count(e => e.GetProperty("type").GetString() == "turnCompleted");

        Assert.NotEmpty(approvalRequests);
        Assert.Contains(approvalResolutions, r => r.GetProperty("data").GetProperty("decision").GetString() == "deny");
        Assert.Equal("original\n", await File.ReadAllTextAsync(targetFile, timeout.Token));
        output.WriteLine($"[{provider}] Live Ask-every-time deny PASSED: turns={turns}, approvalsRequested={approvalRequests.Count}, denied={deniedIds.Count}, file untouched.");
    }
}
