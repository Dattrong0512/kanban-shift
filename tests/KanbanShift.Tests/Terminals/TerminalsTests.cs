using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Cli;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals;
using KanbanShift.Modules.Terminals.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Tests;

/// <summary>Phase 1 Backend: Windows ConPTY, scrollback ring buffer, review read-only resume, MCP grants, and writer-lease coordination (D33).</summary>
public sealed partial class TerminalsTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    [Fact]
    public void Scrollback_ring_buffer_replays_offsets_and_handles_2mb_wraparound_and_utf8_boundaries()
    {
        var ring = new ScrollbackRingBuffer(2 * 1024 * 1024);
        var chunk = Encoding.UTF8.GetBytes(new string('A', 256 * 1024));
        for (var i = 0; i < 8; i++)
        {
            ring.Append(chunk);
        }

        var atExactCap = ring.ReadSince(0);
        Assert.False(atExactCap.Truncated);
        Assert.Equal(0, atExactCap.StartOffset);
        Assert.Equal(2 * 1024 * 1024, atExactCap.EndOffset);

        // Push past 2 MB to force wraparound.
        var tailMarker = Encoding.UTF8.GetBytes("TAIL_MARKER_2MB");
        ring.Append(tailMarker);

        var missed = ring.ReadSince(5);
        Assert.True(missed.Truncated);
        Assert.Equal(tailMarker.Length, missed.StartOffset);
        Assert.Equal((2 * 1024 * 1024) + tailMarker.Length, missed.EndOffset);
        Assert.EndsWith("TAIL_MARKER_2MB", missed.Text, StringComparison.Ordinal);

        var caughtUp = ring.ReadSince(missed.EndOffset);
        Assert.False(caughtUp.Truncated);
        Assert.Equal(string.Empty, caughtUp.Text);

        // Multi-byte UTF-8 boundary check: "€" is 3 bytes (E2 82 AC).
        // Buffer size 5: write "€€" (6 bytes) -> drops byte 0 (E2), leaving continuation bytes 82 AC followed by E2 82 AC.
        var small = new ScrollbackRingBuffer(5);
        small.Append(Encoding.UTF8.GetBytes("€€"));
        var replay = small.ReadSince(0);
        Assert.True(replay.Truncated);
        Assert.Equal("€", replay.Text);
    }

    [Fact]
    public void Command_builder_emits_expected_claude_and_codex_flags_without_leaking_tokens()
    {
        using var tmp = new TempDir();
        var mcp = new AgentMcpAccess(new Uri("http://127.0.0.1:43210/mcp/agent"), "ks-secret-bearer-token-xyz");

        var claudeProfile = new ResolvedProfile(
            ProviderKind.ClaudeCode,
            @"C:\tools\claude.exe",
            "prof-1",
            ProfileAuthMode.Subscription,
            null,
            "sonnet",
            null);
        var claudePlan = TerminalCommandBuilder.Build(new TerminalCommandInput(
            "TERM01",
            claudeProfile,
            "opus",
            "high",
            TerminalPermissionMode.AcceptEdits,
            IsReadOnly: false,
            ResumeCliSessionId: null,
            McpAccess: mcp,
            McpConfigDirectory: tmp.Path));
        try
        {
            Assert.Empty(claudePlan.Environment);
            var longLived = TerminalCommandBuilder.Build(new TerminalCommandInput("TERM01", claudeProfile with
            {
                SignInEnvironment = new Dictionary<string, string>
                {
                    ["CLAUDE_CODE_OAUTH_TOKEN"] = "sk-ant-oat01-test",
                    ["ANTHROPIC_MODEL"] = "never-passed-on",
                },
            }, "opus", "high", TerminalPermissionMode.AcceptEdits, IsReadOnly: false, ResumeCliSessionId: null, McpAccess: null, McpConfigDirectory: tmp.Path));
            Assert.Equal("CLAUDE_CODE_OAUTH_TOKEN", Assert.Single(longLived.Environment).Key);
            Assert.NotNull(claudePlan.CliSessionId);
            Assert.True(Guid.TryParse(claudePlan.CliSessionId, out _));
            Assert.Contains("--session-id", claudePlan.Arguments);
            Assert.Contains(claudePlan.CliSessionId, claudePlan.Arguments);
            Assert.Contains("--model", claudePlan.Arguments);
            Assert.Contains("opus", claudePlan.Arguments);
            Assert.Contains("--effort", claudePlan.Arguments);
            Assert.Contains("high", claudePlan.Arguments);
            Assert.Contains("--permission-mode", claudePlan.Arguments);
            Assert.Contains("acceptEdits", claudePlan.Arguments);
            Assert.Contains("--strict-mcp-config", claudePlan.Arguments);
            Assert.Contains("--mcp-config", claudePlan.Arguments);
            Assert.Contains("--allowedTools", claudePlan.Arguments);
            Assert.Contains("mcp__kanbanshift__*", claudePlan.Arguments);
            Assert.DoesNotContain(claudePlan.Arguments, a => a.Contains(mcp.BearerToken, StringComparison.Ordinal));
            Assert.NotNull(claudePlan.McpConfigPath);
            Assert.True(File.Exists(claudePlan.McpConfigPath));
            Assert.Contains(mcp.BearerToken, File.ReadAllText(claudePlan.McpConfigPath));
        }
        finally
        {
            KanbanShift.Infrastructure.Security.PrivateFile.Delete(claudePlan.McpConfigPath);
        }

        var claudeReview = TerminalCommandBuilder.Build(new TerminalCommandInput(
            "TERM02",
            claudeProfile,
            "sonnet",
            "medium",
            TerminalPermissionMode.BypassPermissions,
            IsReadOnly: true,
            ResumeCliSessionId: "11111111-2222-3333-4444-555555555555",
            McpAccess: null,
            McpConfigDirectory: tmp.Path));
        Assert.Contains("--resume", claudeReview.Arguments);
        Assert.Contains("11111111-2222-3333-4444-555555555555", claudeReview.Arguments);
        Assert.Contains("plan", claudeReview.Arguments);
        Assert.DoesNotContain("bypassPermissions", claudeReview.Arguments);

        var codexProfile = new ResolvedProfile(
            ProviderKind.Codex,
            @"C:\tools\codex.exe",
            "prof-2",
            ProfileAuthMode.Subscription,
            null,
            "gpt-6.2-sol",
            Path.Combine(tmp.Path, "codex-home"));
        var codexFull = TerminalCommandBuilder.Build(new TerminalCommandInput(
            "TERM03",
            codexProfile,
            "gpt-6.2-sol",
            "high",
            TerminalPermissionMode.FullAccess,
            IsReadOnly: false,
            ResumeCliSessionId: null,
            McpAccess: mcp,
            McpConfigDirectory: tmp.Path));
        Assert.Contains("--model", codexFull.Arguments);
        Assert.Contains("gpt-6.2-sol", codexFull.Arguments);
        Assert.Contains("model_reasoning_effort=high", codexFull.Arguments);
        Assert.Contains("mcp_servers.kanbanshift.url=" + mcp.Endpoint, codexFull.Arguments);
        Assert.Contains("mcp_servers.kanbanshift.bearer_token_env_var=KANBANSHIFT_MCP_TOKEN", codexFull.Arguments);
        Assert.Contains("--dangerously-bypass-approvals-and-sandbox", codexFull.Arguments);
        Assert.DoesNotContain(codexFull.Arguments, a => a.Contains(mcp.BearerToken, StringComparison.Ordinal));
        Assert.Equal(mcp.BearerToken, codexFull.Environment["KANBANSHIFT_MCP_TOKEN"]);
        Assert.Equal(codexProfile.CodexHome, codexFull.Environment["CODEX_HOME"]);

        var codexReview = TerminalCommandBuilder.Build(new TerminalCommandInput(
            "TERM04",
            codexProfile,
            "gpt-6.2-sol",
            null,
            TerminalPermissionMode.ReadOnly,
            IsReadOnly: true,
            ResumeCliSessionId: "thread-abc-123",
            McpAccess: null,
            McpConfigDirectory: tmp.Path));
        Assert.Equal("resume", codexReview.Arguments[0]);
        Assert.Equal("thread-abc-123", codexReview.Arguments[1]);
        Assert.Contains("--sandbox", codexReview.Arguments);
        Assert.Contains("read-only", codexReview.Arguments);
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", codexReview.Arguments);

        Assert.Throws<TerminalException>(() => TerminalCommandBuilder.ValidateOptions(
            ProviderKind.GeminiCli, null, null, TerminalPermissionMode.Default, false, null));
        Assert.Throws<TerminalException>(() => TerminalCommandBuilder.ValidateOptions(
            ProviderKind.Codex, null, null, TerminalPermissionMode.AcceptEdits, false, null));
        Assert.Throws<TerminalException>(() => TerminalCommandBuilder.ValidateOptions(
            ProviderKind.ClaudeCode, null, "not-valid!", TerminalPermissionMode.Default, false, null));
        Assert.Throws<TerminalException>(() => TerminalCommandBuilder.ValidateOptions(
            ProviderKind.ClaudeCode, null, null, TerminalPermissionMode.Default, false, "--inject"));
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Conpty_start_input_echo_resize_mcp_and_tree_kill_stop_end_to_end(string provider)
    {
        var previousLeak = Environment.GetEnvironmentVariable("KANBANSHIFT_SECRET_TEST_LEAK");
        Environment.SetEnvironmentVariable("KANBANSHIFT_SECRET_TEST_LEAK", "must-not-reach-pty");
        try
        {
            await using var env = await SessionsTests.SetupAsync();
            var terminalChunks = new ConcurrentQueue<JsonElement>();
            var boardReceivedTerminalOutput = false;

            await using var terminalHub = CreateHub(env);
            terminalHub.On<JsonElement>(TerminalEventTypes.OutputMethod, chunk => terminalChunks.Enqueue(chunk));
            await terminalHub.StartAsync();

            await using var boardHub = CreateHub(env);
            boardHub.On<JsonElement>(TerminalEventTypes.OutputMethod, _ => boardReceivedTerminalOutput = true);
            await boardHub.StartAsync();
            await boardHub.InvokeAsync("SubscribeProject", env.ProjectId);
            await boardHub.InvokeAsync("SubscribeTicket", env.Tickets[0]);

            var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
            {
                provider,
                model = provider == "claudeCode" ? "sonnet" : "gpt-6.2-sol",
                effort = "medium",
                permissionMode = provider == "claudeCode" ? "acceptEdits" : "fullAccess",
                cols = 100,
                rows = 30,
            });
            var terminalId = started.GetProperty("terminalId").GetString()!;
            Assert.Equal("running", started.GetProperty("status").GetString());
            Assert.Equal("code", started.GetProperty("role").GetString());
            Assert.False(started.GetProperty("isReadOnly").GetBoolean());
            Assert.True(started.GetProperty("holdsWorkspaceLease").GetBoolean());
            Assert.Equal("PROJ-1", started.GetProperty("ticketKey").GetString());

            await terminalHub.InvokeAsync("SubscribeTerminal", terminalId);

            // Wait for banner in scrollback snapshot.
            var readySnap = await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");
            Assert.Contains("cols=100 rows=30", readySnap.GetProperty("scrollback").GetString(), StringComparison.Ordinal);

            // D4 allowlist check + MCP proxy live call check.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
            {
                data = "ENV:KANBANSHIFT_SECRET_TEST_LEAK\r",
            }, HttpStatusCode.NoContent);
            await WaitScrollbackContainsAsync(env, terminalId, "ENV:KANBANSHIFT_SECRET_TEST_LEAK=absent");

            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
            {
                data = "MCP_CALL\r",
            }, HttpStatusCode.NoContent);
            await WaitScrollbackContainsAsync(env, terminalId, "MCP_RESULT:200:hasTool=True");

            // Interactive input via REST and via SignalR hub.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
            {
                data = "ECHO hello-rest\r",
            }, HttpStatusCode.NoContent);
            await WaitScrollbackContainsAsync(env, terminalId, "ECHOED:hello-rest");
            await terminalHub.InvokeAsync("SendTerminalInput", terminalId, "ECHO hello-hub\r");
            await WaitScrollbackContainsAsync(env, terminalId, "ECHOED:hello-hub");

            // Resize ConPTY and confirm the child console sees the new dimensions.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/resize", new
            {
                cols = 144,
                rows = 42,
            }, HttpStatusCode.NoContent);
            // macOS tells the program with a signal, so the program can answer once with the old size. Ask until it knows.
            JsonElement sized;
            var asked = DateTime.UtcNow;
            do
            {
                await terminalHub.InvokeAsync("SendTerminalInput", terminalId, "SIZE\r");
                await Task.Delay(500);
                sized = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
            }
            while (!sized.GetProperty("scrollback").GetString()!.Contains("SIZE:144x42", StringComparison.Ordinal) && DateTime.UtcNow - asked < WaitLimit);

            Assert.Contains("SIZE:144x42", sized.GetProperty("scrollback").GetString(), StringComparison.Ordinal);

            // Spawn a grandchild inside the ConPTY job and verify Stop terminates the entire process tree.
            await terminalHub.InvokeAsync("SendTerminalInput", terminalId, "SPAWN_CHILD\r");
            var childSnap = await WaitScrollbackContainsAsync(env, terminalId, "CHILD_PID:");
            var match = ChildPidPattern().Match(childSnap.GetProperty("scrollback").GetString()!);
            Assert.True(match.Success, "Expected CHILD_PID in terminal output.");
            var childPid = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(ProcessInfo.IsAlive(childPid), "Grandchild process should be alive before Stop.");

            // SignalR terminalOutput was delivered ONLY to the subscribed terminal connection, never the board connection.
            await WaitConditionAsync(() => !terminalChunks.IsEmpty, "terminalOutput chunk on terminalHub");
            Assert.False(boardReceivedTerminalOutput, "Board connection must never receive raw terminal bytes.");

            var stopped = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop", new
            {
                reason = "stopped_by_user",
            });
            Assert.Equal("stopped", stopped.GetProperty("status").GetString());
            Assert.False(stopped.GetProperty("holdsWorkspaceLease").GetBoolean());

            await WaitConditionAsync(() => !ProcessInfo.IsAlive(childPid), "grandchild process killed by Job Object");

            // Claude's private MCP config file is deleted on exit.
            if (provider == "claudeCode")
            {
                var logEntries = env.Claude.Log();
                var lastCall = logEntries[^1];
                var args = lastCall["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
                var idx = args.IndexOf("--mcp-config");
                Assert.True(idx >= 0 && idx + 1 < args.Count);
                Assert.False(File.Exists(args[idx + 1]), "Claude private MCP config file must be deleted on terminal exit.");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("KANBANSHIFT_SECRET_TEST_LEAK", previousLeak);
        }
    }

    [Fact]
    public async Task Scrollback_replays_after_reconnect_including_wraparound()
    {
        await using var env = await SessionsTests.SetupAsync(configure: services =>
        {
            services.AddSingleton(new TerminalOptions
            {
                ScrollbackCapacityBytes = 32 * 1024,
                OutputFlushInterval = TimeSpan.FromMilliseconds(5),
            });
        });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var terminalId = started.GetProperty("terminalId").GetString()!;
        var initial = await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");
        var cursorBeforeBurst = initial.GetProperty("endOffset").GetInt64();
        Assert.True(cursorBeforeBurst > 0);

        // Emit > 80 KB into a 32 KB ring buffer to guarantee wraparound.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
        {
            data = "BURST:80000\r",
        }, HttpStatusCode.NoContent);
        await WaitScrollbackContainsAsync(env, terminalId, "BURST_DONE:");

        // Reconnecting with the stale cursor detects truncation and replays the intact tail.
        var reconnected = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}?afterOffset={cursorBeforeBurst}");
        Assert.True(reconnected.GetProperty("truncated").GetBoolean());
        Assert.True(reconnected.GetProperty("startOffset").GetInt64() > cursorBeforeBurst);
        Assert.Contains("BURST_DONE:", reconnected.GetProperty("scrollback").GetString(), StringComparison.Ordinal);

        // Subsequent incremental reconnect from the new cursor is NOT truncated and returns only new output.
        var afterBurstCursor = reconnected.GetProperty("endOffset").GetInt64();
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
        {
            data = "ECHO incremental-tail\r",
        }, HttpStatusCode.NoContent);
        await WaitScrollbackContainsAsync(env, terminalId, "ECHOED:incremental-tail");

        var incremental = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}?afterOffset={afterBurstCursor}");
        Assert.False(incremental.GetProperty("truncated").GetBoolean());
        var incrementalText = incremental.GetProperty("scrollback").GetString()!;
        Assert.Contains("ECHOED:incremental-tail", incrementalText, StringComparison.Ordinal);
        Assert.DoesNotContain("BURST_DONE:", incrementalText, StringComparison.Ordinal);

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop");
    }

    [Theory]
    [InlineData("claudeCode")]
    [InlineData("codex")]
    public async Task Read_only_review_resume_uses_read_only_flags_and_takes_no_workspace_lease(string provider)
    {
        using var claudeRoot = new TempDir();
        await using var env = await SessionsTests.SetupAsync(configure: services =>
        {
            services.AddSingleton(new TerminalOptions
            {
                ClaudeProjectsRoot = claudeRoot.Path,
            });
        });
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        var paths = env.Ctx.F.App.Services.GetRequiredService<AppPaths>();

        // Run a real structured review session so agent_sessions has a recorded CLI session id.
        var review = await sessions.StartAsync(new StartSessionRequest(
            env.Tickets[0],
            provider == "claudeCode" ? ProviderKind.ClaudeCode : ProviderKind.Codex,
            AgentMode.Review,
            "Review this change.")
        {
            WorkflowStep = "codeReview",
        });

        await WaitConditionAsync(async () =>
        {
            var s = await sessions.GetAsync(review.Id);
            return s is { Status: SessionStatus.Idle, CliSessionId.Length: > 0 };
        }, "review session idle with cliSessionId");

        var reviewFinished = await sessions.EndAsync(review.Id, SessionStatus.Completed, "step_completed");
        Assert.False(string.IsNullOrWhiteSpace(reviewFinished.CliSessionId));

        // Seed the CLI transcript file on disk so TerminalResumeAssessor validates resume readiness.
        if (provider == "claudeCode")
        {
            var slugDir = Path.Combine(claudeRoot.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.Repo.Path));
            Directory.CreateDirectory(slugDir);
            await File.WriteAllTextAsync(Path.Combine(slugDir, reviewFinished.CliSessionId + ".jsonl"), "{\"type\":\"assistant\"}\n");
        }
        else
        {
            var codexDir = Path.Combine(paths.Providers, "codex", "sessions", "2026", "12", "18");
            Directory.CreateDirectory(codexDir);
            var rolloutPath = Path.Combine(codexDir, $"rollout-2026-12-18T10-00-00-{reviewFinished.CliSessionId}.jsonl");
            await File.WriteAllTextAsync(rolloutPath, JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:00:00.000Z",
                type = "session_meta",
                payload = new
                {
                    id = reviewFinished.CliSessionId,
                    cwd = env.Repo.Path,
                },
            }) + "\n");
        }

        // Even if a caller passes bypassPermissions, resuming a review session ALWAYS enforces read-only & no writer lease.
        var resumed = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            resumeSessionId = review.Id,
            permissionMode = "bypassPermissions",
        });
        var terminalId = resumed.GetProperty("terminalId").GetString()!;
        Assert.Equal("review", resumed.GetProperty("role").GetString());
        Assert.True(resumed.GetProperty("isReadOnly").GetBoolean());
        Assert.Equal("readOnly", resumed.GetProperty("permissionMode").GetString());
        Assert.False(resumed.GetProperty("holdsWorkspaceLease").GetBoolean());
        Assert.Equal(reviewFinished.CliSessionId, resumed.GetProperty("cliSessionId").GetString());
        Assert.Equal(review.Id, resumed.GetProperty("resumedFromSessionId").GetString());

        var workspace = resumed.GetProperty("workspacePath").GetString()!;
        Assert.Null(await leases.HolderAsync(workspace));

        await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");
        var agent = provider == "claudeCode" ? env.Claude : env.Codex;
        var logEntries = agent.Log();
        var launchedArgs = logEntries[^1]["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        if (provider == "claudeCode")
        {
            var resumeIdx = launchedArgs.IndexOf("--resume");
            Assert.True(resumeIdx >= 0 && resumeIdx + 1 < launchedArgs.Count);
            Assert.Equal(reviewFinished.CliSessionId, launchedArgs[resumeIdx + 1]);
            var permIdx = launchedArgs.IndexOf("--permission-mode");
            Assert.True(permIdx >= 0 && permIdx + 1 < launchedArgs.Count);
            Assert.Equal("plan", launchedArgs[permIdx + 1]);
            Assert.DoesNotContain("bypassPermissions", launchedArgs);
        }
        else
        {
            Assert.Equal("resume", launchedArgs[0]);
            Assert.Equal(reviewFinished.CliSessionId, launchedArgs[1]);
            var sandboxIdx = launchedArgs.IndexOf("--sandbox");
            Assert.True(sandboxIdx >= 0 && sandboxIdx + 1 < launchedArgs.Count);
            Assert.Equal("read-only", launchedArgs[sandboxIdx + 1]);
            Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", launchedArgs);
        }

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop");
    }

    [Fact]
    public async Task Explain_can_read_while_another_ticket_holds_the_shared_workspace()
    {
        await using var env = await SessionsTests.SetupAsync(tickets: 2, description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Add a sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan });

        var writerTicket = $"/api/tickets/{env.Tickets[0]}";
        var explainTicket = $"/api/tickets/{env.Tickets[1]}";
        var writer = await env.Ctx.JsonAsync(HttpMethod.Post, $"{writerTicket}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = true,
            branchName = "main",
            codeProvider = "claudeCode",
            openTerminal = true,
        });
        var terminal = await env.Ctx.JsonAsync(HttpMethod.Post, $"{writerTicket}/terminals", new { provider = "claudeCode" });
        var terminalId = terminal.GetProperty("terminalId").GetString()!;
        Assert.True(terminal.GetProperty("holdsWorkspaceLease").GetBoolean());

        var explain = await env.Ctx.JsonAsync(HttpMethod.Post, $"{explainTicket}/workflow/start", new
        {
            workspaceMode = "localBranch",
            reuseExisting = true,
            branchName = "main",
            codeProvider = "claudeCode",
        });
        Assert.Equal(writer.GetProperty("workspacePath").GetString(), explain.GetProperty("workspacePath").GetString());
        await WorkflowTests.MoveToPlanAfterExplainAsync(env, ticket: 1);

        await WaitConditionAsync(async () =>
        {
            var workflow = await WorkflowTests.GetAsync(env, ticket: 1);
            return workflow.GetProperty("column").GetString() == "plan"
                   && workflow.GetProperty("waiting").GetString() == WorkflowWaiting.WorkspaceBusy;
        }, "Explain finishes and Plan waits for the shared workspace writer");
        var workflow = await WorkflowTests.GetAsync(env, ticket: 1);
        Assert.Equal("Add a sign-in form.", workflow.GetProperty("explain").GetProperty("summary").GetString());

        var active = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
        Assert.True(active.GetProperty("terminal").GetProperty("holdsWorkspaceLease").GetBoolean());
    }

    [Fact]
    public async Task Editing_terminal_holds_workspace_lease_pausing_workflow_until_hand_back()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = new[] { "app.txt" } }, writeFiles = new Dictionary<string, string> { ["app.txt"] = "v1" } },
            new { match = "Current step: CodeReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var workspace = blocked.GetProperty("workspacePath").GetString()!;

        // Open an editing terminal on the ticket workspace; it acquires the workspace writer lease.
        var terminal = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var terminalId = terminal.GetProperty("terminalId").GetString()!;
        Assert.True(terminal.GetProperty("holdsWorkspaceLease").GetBoolean());
        await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");

        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        var holder = await leases.HolderAsync(workspace);
        Assert.NotNull(holder);
        Assert.True(WorkspaceLeaseHolders.IsTerminal(holder));
        Assert.Equal(WorkspaceLeaseHolders.ForTerminal(terminalId), holder.HolderId);

        // Request a rework (enters Implement): step waits with waiting_workspace / "Terminal open · workflow paused".
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Adjust the sign-in validation message.",
        });

        await WaitConditionAsync(async () =>
        {
            var wf = await WorkflowTests.GetAsync(env);
            return wf.TryGetProperty("waiting", out var w)
                   && w.GetString() == WorkflowWaiting.WorkspaceBusy
                   && wf.TryGetProperty("waitingDetail", out var d)
                   && d.GetString() == "Terminal open · workflow paused";
        }, "workflow waiting on editing terminal lease");

        var sessions = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
        var queuedImplement = sessions.EnumerateArray().First(s => s.GetProperty("status").GetString() == "queued");
        Assert.Equal(SessionQueueCodes.WorkspaceBusy, queuedImplement.GetProperty("statusCode").GetString());

        // Hand back to workflow: releases the lease and immediately wakes the queued Implement step.
        var handedBack = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/hand-back");
        Assert.Equal("stopped", handedBack.GetProperty("status").GetString());
        Assert.False(handedBack.GetProperty("holdsWorkspaceLease").GetBoolean());

        await WorkflowTests.WaitAsync(env, "testing/blocked");

        // Also verify Testing (verification) pauses while an editing terminal holds the lease and resumes when it exits.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "smoke",
            command = "echo ok",
            timeoutSeconds = 30,
            required = true,
        });
        var term2 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "acceptEdits",
        });
        var term2Id = term2.GetProperty("terminalId").GetString()!;
        await WaitScrollbackContainsAsync(env, term2Id, "FAKE_TERM_READY");

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/retry");
        await WaitConditionAsync(async () =>
        {
            var wf = await WorkflowTests.GetAsync(env);
            return wf.TryGetProperty("waiting", out var w)
                   && w.GetString() == WorkflowWaiting.WorkspaceBusy
                   && wf.TryGetProperty("waitingDetail", out var d)
                   && d.GetString() == "Terminal open · workflow paused";
        }, "verification waiting on editing terminal lease");

        // Exiting the CLI naturally releases the lease and lets Testing + CodeReview finish cleanly.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{term2Id}/input", new
        {
            data = "EXIT:0\r",
        }, HttpStatusCode.NoContent);

        await WorkflowTests.WaitAsync(env, "done/idle");
    }

    [Fact]
    public async Task Parallel_limits_and_single_terminal_per_ticket_enforced_with_live_capacity_wakeup()
    {
        using var wtRoot = new TempDir();
        var limits = new MutableLimitsProvider(maxConcurrent: 2, maxPerSubscription: 2);
        var workspacesByTicket = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        await using var env = await SessionsTests.SetupAsync(tickets: 3, configure: services =>
        {
            services.AddSingleton<IAgentLimitsProvider>(limits);
            services.AddSingleton<ITicketWorkspaceLookup>(new MapWorkspaceLookup(workspacesByTicket));
        });
        for (var i = 0; i < env.Tickets.Length; i++)
        {
            var dir = Path.Combine(wtRoot.Path, "wt-" + i);
            Directory.CreateDirectory(dir);
            workspacesByTicket[env.Tickets[i]] = dir;
        }

        var t0 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var t0Id = t0.GetProperty("terminalId").GetString()!;
        Assert.Equal("running", t0.GetProperty("status").GetString());

        // Maximum 1 active writable terminal per ticket (returns 409 with activeTerminalId).
        var conflict = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        }, HttpStatusCode.Conflict);
        Assert.Equal("terminal_already_open", conflict.GetProperty("code").GetString());
        Assert.Equal(t0Id, conflict.GetProperty("activeTerminalId").GetString());

        var t1 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var t1Id = t1.GetProperty("terminalId").GetString()!;
        Assert.Equal("running", t1.GetProperty("status").GetString());

        // 3rd terminal exceeds MaxConcurrent=2 -> queues with waiting_slot.
        var t2 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[2]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var t2Id = t2.GetProperty("terminalId").GetString()!;
        Assert.Equal("queued", t2.GetProperty("status").GetString());
        Assert.Equal(SessionQueueCodes.ConcurrencyLimit, t2.GetProperty("waitingCode").GetString());

        var terminalsFacade = env.Ctx.F.App.Services.GetRequiredService<ITerminalsModule>();
        Assert.Equal((2, 1), terminalsFacade.GetLiveCounts());

        // Raising live limits wakes the queued terminal immediately without restarting.
        limits.SetLimits(3, 3);
        await WaitScrollbackContainsAsync(env, t2Id, "FAKE_TERM_READY");
        Assert.Equal((3, 0), terminalsFacade.GetLiveCounts());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{t0Id}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{t1Id}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{t2Id}/stop");
    }

    [Fact]
    public async Task Html_responses_carry_per_request_style_csp_nonce_without_unsafe_inline()
    {
        using var spaDir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(spaDir.Path, "index.html"), "<!doctype html><html><head><title>KanbanShift</title></head><body></body></html>");
        using var spaFiles = new PhysicalFileProvider(spaDir.Path);
        await using var f = await HostFixture.StartAsync(spaFiles: spaFiles);
        using var c = f.Client();

        using var res = await c.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var csp = res.Headers.GetValues("Content-Security-Policy").Single();
        Assert.DoesNotContain("unsafe-inline", csp.Replace("style-src-attr 'unsafe-inline'", "", StringComparison.Ordinal), StringComparison.Ordinal);
        var nonceMatch = CspNoncePattern().Match(csp);
        Assert.True(nonceMatch.Success, $"Expected style-src nonce in CSP: {csp}");
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains($"<meta name=\"csp-nonce\" content=\"{nonceMatch.Groups[1].Value}\" />", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Malformed_json_on_terminal_endpoints_returns_400_instead_of_500()
    {
        await using var env = await SessionsTests.SetupAsync();
        using var client = env.Ctx.F.Client();

        using var startReq = new HttpRequestMessage(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals")
        {
            Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
        };
        startReq.Headers.Add("Cookie", env.Ctx.Cookie);
        startReq.Headers.Add("Origin", env.Ctx.F.Origin);
        startReq.Headers.Add(KanbanShift.Infrastructure.Security.LocalSecurityMiddleware.CsrfHeader, env.Ctx.Csrf);
        using var startRes = await client.SendAsync(startReq);
        Assert.Equal(HttpStatusCode.BadRequest, startRes.StatusCode);

        using var stopReq = new HttpRequestMessage(HttpMethod.Post, "/api/terminals/01AAAAAAAAAAAAAAAAAAAAAAAA/stop")
        {
            Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
        };
        stopReq.Headers.Add("Cookie", env.Ctx.Cookie);
        stopReq.Headers.Add("Origin", env.Ctx.F.Origin);
        stopReq.Headers.Add(KanbanShift.Infrastructure.Security.LocalSecurityMiddleware.CsrfHeader, env.Ctx.Csrf);
        using var stopRes = await client.SendAsync(stopReq);
        Assert.Equal(HttpStatusCode.BadRequest, stopRes.StatusCode);
    }

    [Fact]
    public async Task Realtime_terminal_changed_and_rest_serialize_enums_as_camel_case_strings_and_delete_dismisses_terminal()
    {
        await using var env = await SessionsTests.SetupAsync();
        var events = new ConcurrentQueue<JsonElement>();

        await using var boardHub = CreateHub(env);
        boardHub.On<JsonElement[]>("events", batch =>
        {
            foreach (var item in batch)
            {
                events.Enqueue(item.Clone());
            }
        });
        await boardHub.StartAsync(TestContext.Current.CancellationToken);
        await boardHub.InvokeAsync("SubscribeProject", env.ProjectId, TestContext.Current.CancellationToken);
        await boardHub.InvokeAsync("SubscribeTicket", env.Tickets[0], TestContext.Current.CancellationToken);

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            model = "claude-opus-4-6",
            effort = "high",
            permissionMode = "acceptEdits",
        });
        var terminalId = started.GetProperty("terminalId").GetString()!;
        await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");

        // REST list must serialize enums as camelCase strings, never integers.
        var projectTerminals = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/terminals");
        var listed = projectTerminals.EnumerateArray().Single(t => t.GetProperty("terminalId").GetString() == terminalId);
        Assert.Equal(JsonValueKind.String, listed.GetProperty("provider").ValueKind);
        Assert.Equal("claudeCode", listed.GetProperty("provider").GetString());
        Assert.Equal(JsonValueKind.String, listed.GetProperty("status").ValueKind);
        Assert.Equal("running", listed.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.String, listed.GetProperty("role").ValueKind);
        Assert.Equal("code", listed.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.String, listed.GetProperty("permissionMode").ValueKind);
        Assert.Equal("acceptEdits", listed.GetProperty("permissionMode").GetString());

        // SignalR RealtimeBatcher TerminalChanged event must also serialize enums as camelCase strings, never numbers (0 / 2).
        JsonElement startedEvent = default;
        await WaitConditionAsync(() =>
        {
            foreach (var e in events)
            {
                if (e.GetProperty("type").GetString() == TerminalEventTypes.Changed
                    && e.GetProperty("payload").GetProperty("action").GetString() == "started"
                    && e.GetProperty("payload").GetProperty("terminal").GetProperty("terminalId").GetString() == terminalId)
                {
                    startedEvent = e;
                    return true;
                }
            }

            return false;
        }, "SignalR TerminalChanged(started) event");

        var rtTerm = startedEvent.GetProperty("payload").GetProperty("terminal");
        Assert.Equal(JsonValueKind.String, rtTerm.GetProperty("provider").ValueKind);
        Assert.Equal("claudeCode", rtTerm.GetProperty("provider").GetString());
        Assert.Equal(JsonValueKind.String, rtTerm.GetProperty("status").ValueKind);
        Assert.Equal("running", rtTerm.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.String, rtTerm.GetProperty("role").ValueKind);
        Assert.Equal("code", rtTerm.GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.String, rtTerm.GetProperty("permissionMode").ValueKind);
        Assert.Equal("acceptEdits", rtTerm.GetProperty("permissionMode").GetString());

        // DELETE /api/terminals/{terminalId} stops the active terminal, removes it from in-memory listings, and broadcasts dismissal.
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/terminals/{terminalId}", expected: HttpStatusCode.NoContent);

        var afterDismiss = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/terminals");
        Assert.DoesNotContain(afterDismiss.EnumerateArray(), t => t.GetProperty("terminalId").GetString() == terminalId);
        await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}", expected: HttpStatusCode.NotFound);
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/terminals/{terminalId}", expected: HttpStatusCode.NotFound);

        await WaitConditionAsync(() =>
        {
            var sawChangedDismissed = false;
            var sawDismissedEvent = false;
            foreach (var e in events)
            {
                var type = e.GetProperty("type").GetString();
                var payload = e.GetProperty("payload");
                if (type == TerminalEventTypes.Changed
                    && payload.GetProperty("action").GetString() == "dismissed"
                    && payload.GetProperty("terminal").GetProperty("terminalId").GetString() == terminalId)
                {
                    Assert.Equal(JsonValueKind.String, payload.GetProperty("terminal").GetProperty("provider").ValueKind);
                    Assert.Equal("claudeCode", payload.GetProperty("terminal").GetProperty("provider").GetString());
                    sawChangedDismissed = true;
                }
                else if (type == TerminalEventTypes.Dismissed
                         && payload.GetProperty("terminalId").GetString() == terminalId)
                {
                    sawDismissedEvent = true;
                }
            }

            return sawChangedDismissed && sawDismissedEvent;
        }, "SignalR TerminalChanged(dismissed) and TerminalDismissed events");
    }

    [Fact]
    public async Task Conpty_batch_shim_stays_attached_to_child_tree_and_captures_exit_code()
    {
        using var tmp = new TempDir();
        using var fakeClaude = FakeAgent.Create(ProviderKind.ClaudeCode);
        var shimPath = TestOs.WriteScript(tmp.Path, "claude-shim", $"@echo off\r\n\"{fakeClaude.Exe}\" %*\r\n", $"\"{fakeClaude.Exe}\" \"$@\"\n");
        if (OperatingSystem.IsWindows())
        {
            var (appName, cmdLine) = ConPtyLauncher.BuildProcessCommand(shimPath, ["--model", "claude-opus-4-6"]);
            Assert.NotNull(appName);
            Assert.EndsWith("cmd.exe", appName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/d /s /c", cmdLine, StringComparison.Ordinal);
        }

        await using var env = await SessionsTests.SetupAsync();
        var conPtyLauncher = env.Ctx.F.App.Services.GetRequiredService<ConPtyLauncher>();
        var output = new StringBuilder();
        var outputLock = new Lock();
        var exitCodeTcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var proc = await conPtyLauncher.StartAsync(
            new ConPtySpec(shimPath, ["--model", "claude-opus-4-6"], tmp.Path, "terminal", 100, 30),
            bytes =>
            {
                var text = Encoding.UTF8.GetString(bytes.Span);
                lock (outputLock)
                {
                    output.Append(text);
                }
            },
            code => exitCodeTcs.TrySetResult(code),
            TestContext.Current.CancellationToken);

        await WaitConditionAsync(() =>
        {
            lock (outputLock)
            {
                return output.ToString().Contains("FAKE_TERM_READY", StringComparison.Ordinal);
            }
        }, "batch shim FAKE_TERM_READY");

        await proc.WriteInputAsync("ECHO via-cmd-shim\r", TestContext.Current.CancellationToken);
        await WaitConditionAsync(() =>
        {
            lock (outputLock)
            {
                return output.ToString().Contains("ECHOED:via-cmd-shim", StringComparison.Ordinal);
            }
        }, "batch shim ECHO response");

        await proc.WriteInputAsync("EXIT:7\r", TestContext.Current.CancellationToken);
        var captured = await exitCodeTcs.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        Assert.Equal(7, captured);
        Assert.Equal(7, proc.ExitCode);
    }

    [Fact]
    public async Task Fake_burst_arrives_in_blocks_instead_of_one_console_write_per_line()
    {
        using var tmp = new TempDir();
        using var fakeClaude = FakeAgent.Create(ProviderKind.ClaudeCode);
        await using var env = await SessionsTests.SetupAsync();
        var conPtyLauncher = env.Ctx.F.App.Services.GetRequiredService<ConPtyLauncher>();
        var output = new StringBuilder();
        var outputLock = new Lock();
        var reads = 0;

        await using var proc = await conPtyLauncher.StartAsync(
            new ConPtySpec(fakeClaude.Exe, [], tmp.Path, "terminal", 100, 30),
            bytes =>
            {
                var text = Encoding.UTF8.GetString(bytes.Span);
                lock (outputLock)
                {
                    output.Append(text);
                    reads++;
                }
            },
            ct: TestContext.Current.CancellationToken);

        bool Received(string expected)
        {
            lock (outputLock)
            {
                return output.ToString().Contains(expected, StringComparison.Ordinal);
            }
        }

        await WaitConditionAsync(() => Received("FAKE_TERM_READY"), "FAKE_TERM_READY");

        // 262,144 bytes at 215 bytes per line.
        const int lines = 1220;
        await proc.WriteInputAsync("BURST:262144\r", TestContext.Current.CancellationToken);
        await WaitConditionAsync(() => Received($"BURST_DONE:{lines}"), "BURST_DONE");

        // One write per line needs one conhost handoff per line, which starves while Chromium renders in software.
        Assert.True(Received($"BURST_{lines:D6}_"), "The last burst line must arrive.");
        Assert.InRange(reads, 1, lines / 4);
    }

    [Fact]
    public async Task Starting_second_terminal_for_same_ticket_returns_409_with_activeTerminalId()
    {
        await using var env = await SessionsTests.SetupAsync();
        var first = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "codex",
            model = "gpt-6.2-sol",
            permissionMode = "default",
        });
        var firstId = first.GetProperty("terminalId").GetString()!;
        await WaitScrollbackContainsAsync(env, firstId, "FAKE_TERM_READY");

        var conflict = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            model = "sonnet",
            permissionMode = "acceptEdits",
        }, HttpStatusCode.Conflict);

        Assert.Equal("terminal_already_open", conflict.GetProperty("code").GetString());
        Assert.Equal(firstId, conflict.GetProperty("activeTerminalId").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{firstId}/stop", new { reason = "test_cleanup" });
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public async Task Conpty_batch_shim_that_exits_after_spawning_child_stays_running_and_accepts_input()
    {
        using var tmp = new TempDir();
        using var fakeCodex = FakeAgent.Create(ProviderKind.Codex);
        var shimPath = Path.Combine(tmp.Path, "codex-async-shim.cmd");
        await File.WriteAllTextAsync(
            shimPath,
            $"@echo off\r\nstart \"\" /b \"{fakeCodex.Exe}\" %*\r\nexit /b 0\r\n",
            TestContext.Current.CancellationToken);

        await using var env = await SessionsTests.SetupAsync();
        var conPtyLauncher = env.Ctx.F.App.Services.GetRequiredService<ConPtyLauncher>();
        var output = new StringBuilder();
        var outputLock = new Lock();
        var exitCodeTcs = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var proc = await conPtyLauncher.StartAsync(
            new ConPtySpec(shimPath, ["--model", "gpt-6.2-sol"], tmp.Path, "terminal", 100, 30),
            bytes =>
            {
                var text = Encoding.UTF8.GetString(bytes.Span);
                lock (outputLock)
                {
                    output.Append(text);
                }
            },
            code => exitCodeTcs.TrySetResult(code),
            TestContext.Current.CancellationToken);

        await WaitConditionAsync(() =>
        {
            lock (outputLock)
            {
                return output.ToString().Contains("FAKE_TERM_READY", StringComparison.Ordinal);
            }
        }, "async shim FAKE_TERM_READY");

        Assert.False(proc.HasExited);
        Assert.False(exitCodeTcs.Task.IsCompleted);

        await proc.WriteInputAsync("ECHO shim-child-alive\r", TestContext.Current.CancellationToken);
        await WaitConditionAsync(() =>
        {
            lock (outputLock)
            {
                return output.ToString().Contains("ECHOED:shim-child-alive", StringComparison.Ordinal);
            }
        }, "async shim child echo");

        await proc.WriteInputAsync("EXIT:5\r", TestContext.Current.CancellationToken);
        var captured = await exitCodeTcs.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        Assert.Equal(5, captured);
    }

    [Fact]
    public void Scrollback_ring_buffer_preserves_utf8_character_boundaries_across_vietnamese_box_drawing_and_emoji_cuts()
    {
        var sample = $"{VietnameseSamples.TerminalUtf8Result} | ┌──┐ | \U0001F680\U0001F525";
        var utf8 = Encoding.UTF8.GetBytes(sample);
        Assert.True(utf8.Length > sample.Length, "Sample must contain multi-byte UTF-8 sequences.");

        for (var cut = 1; cut < utf8.Length; cut++)
        {
            var ring = new ScrollbackRingBuffer(4096);
            ring.Append(utf8.AsSpan(0, cut));

            var first = ring.ReadSince(null);
            Assert.False(first.Truncated);
            Assert.DoesNotContain('\uFFFD', first.Text);
            Assert.Equal(Encoding.UTF8.GetByteCount(first.Text), first.EndOffset);
            Assert.True(first.EndOffset <= cut, $"Cut {cut}: EndOffset {first.EndOffset} exceeded appended byte count.");

            ring.Append(utf8.AsSpan(cut));
            var second = ring.ReadSince(first.EndOffset);
            Assert.False(second.Truncated);
            Assert.DoesNotContain('\uFFFD', second.Text);
            Assert.Equal(utf8.Length, second.EndOffset);
            Assert.Equal(sample, first.Text + second.Text);
        }
    }

    [Fact]
    public void Scrollback_ring_buffer_tail_bytes_truncates_cleanly_on_newline_boundary()
    {
        var ring = new ScrollbackRingBuffer(256 * 1024);
        var builder = new StringBuilder();
        for (var i = 0; i < 80; i++)
        {
            builder.Append("line-");
            builder.Append(i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture));
            builder.Append(" ┌──┐ ");
            builder.Append(VietnameseSamples.TerminalUtf8Result);
            builder.Append(" \U0001F680\n");
        }

        var fullText = builder.ToString();
        var fullBytes = Encoding.UTF8.GetBytes(fullText);
        ring.Append(fullBytes);

        // Request a tail that lands in the middle of a multi-byte line.
        const int tailBytes = 300;
        var tail = ring.ReadSince(afterOffset: null, tailBytes: tailBytes);
        Assert.True(tail.Truncated);
        Assert.Equal(fullBytes.Length, tail.EndOffset);
        Assert.True(tail.StartOffset > 0);
        Assert.DoesNotContain('\uFFFD', tail.Text);
        Assert.StartsWith("line-", tail.Text, StringComparison.Ordinal);
        Assert.EndsWith("line-079 ┌──┐ " + VietnameseSamples.TerminalUtf8Result + " \U0001F680\n", tail.Text, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(tail.Text) <= tailBytes);
        Assert.Equal(tail.EndOffset - tail.StartOffset, Encoding.UTF8.GetByteCount(tail.Text));

        // Exact line-boundary tail must keep the line starting at that boundary.
        var lastLine = "line-079 ┌──┐ " + VietnameseSamples.TerminalUtf8Result + " \U0001F680\n";
        var exactLineBytes = Encoding.UTF8.GetByteCount(lastLine);
        var exactTail = ring.ReadSince(afterOffset: null, tailBytes: exactLineBytes);
        Assert.True(exactTail.Truncated);
        Assert.Equal(lastLine, exactTail.Text);
    }

    [Fact]
    public async Task Rest_terminal_snapshot_supports_tail_bytes_query_parameter()
    {
        await using var env = await SessionsTests.SetupAsync();
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var terminalId = started.GetProperty("terminalId").GetString()!;
        await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
        {
            data = "BURST:4000\r",
        }, HttpStatusCode.NoContent);
        await WaitScrollbackContainsAsync(env, terminalId, "BURST_DONE:");

        var full = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
        var fullLen = Encoding.UTF8.GetByteCount(full.GetProperty("scrollback").GetString()!);
        Assert.True(fullLen > 1024);

        var tailed = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}?tailBytes=512");
        Assert.True(tailed.GetProperty("truncated").GetBoolean());
        var tailedText = tailed.GetProperty("scrollback").GetString()!;
        Assert.True(Encoding.UTF8.GetByteCount(tailedText) <= 512);
        Assert.Contains("BURST_DONE:", tailedText, StringComparison.Ordinal);

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop");
    }

    [Fact]
    public void Flush_delay_flushes_immediately_on_recent_input_or_interval_and_coalesces_otherwise()
    {
        var interval = TimeSpan.FromMilliseconds(16);
        var t0 = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        // First flush always goes out immediately.
        Assert.Equal(TimeSpan.Zero, TerminalManager.ComputeFlushDelay(128, interval, t0, lastFlushUtc: null, lastInputUtc: null));

        // >= 16 ms since last flush -> immediate.
        Assert.Equal(TimeSpan.Zero, TerminalManager.ComputeFlushDelay(128, interval, t0.AddMilliseconds(16), t0, lastInputUtc: null));

        // < 16 ms since last flush, but keystroke arrived within 250 ms -> immediate.
        Assert.Equal(TimeSpan.Zero, TerminalManager.ComputeFlushDelay(128, interval, t0.AddMilliseconds(4), t0, lastInputUtc: t0.AddMilliseconds(-200)));

        // < 16 ms since last flush and no recent keystroke (> 250 ms) -> coalesce for remaining window.
        var coalesceDelay = TerminalManager.ComputeFlushDelay(128, interval, t0.AddMilliseconds(4), t0, lastInputUtc: t0.AddMilliseconds(-300));
        Assert.Equal(TimeSpan.FromMilliseconds(12), coalesceDelay);

        // Large pending output always flushes immediately.
        Assert.Equal(TimeSpan.Zero, TerminalManager.ComputeFlushDelay(32 * 1024, interval, t0.AddMilliseconds(1), t0, lastInputUtc: null));
    }

    [Fact]
    public async Task Per_ticket_limits_allow_one_writable_and_three_read_only_terminals()
    {
        var limits = new MutableLimitsProvider(maxConcurrent: 6, maxPerSubscription: 6);
        await using var env = await SessionsTests.SetupAsync(configure: services =>
        {
            services.AddSingleton<IAgentLimitsProvider>(limits);
        });

        // Start a read-only terminal first: must NOT take the workspace lease or block a writable terminal.
        var ro1 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "readOnly",
            role = "review",
        });
        var ro1Id = ro1.GetProperty("terminalId").GetString()!;
        Assert.True(ro1.GetProperty("isReadOnly").GetBoolean());
        Assert.False(ro1.GetProperty("holdsWorkspaceLease").GetBoolean());

        var rw = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "acceptEdits",
        });
        var rwId = rw.GetProperty("terminalId").GetString()!;
        Assert.False(rw.GetProperty("isReadOnly").GetBoolean());
        Assert.True(rw.GetProperty("holdsWorkspaceLease").GetBoolean());

        // 2nd writable terminal is blocked with 409 + activeTerminalId.
        var rw2 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "codex",
            permissionMode = "default",
        }, HttpStatusCode.Conflict);
        Assert.Equal("terminal_already_open", rw2.GetProperty("code").GetString());
        Assert.Equal(rwId, rw2.GetProperty("activeTerminalId").GetString());

        // 2nd and 3rd read-only terminals succeed alongside the writable terminal.
        var ro2 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "codex",
            permissionMode = "readOnly",
            role = "review",
        });
        var ro2Id = ro2.GetProperty("terminalId").GetString()!;
        Assert.True(ro2.GetProperty("isReadOnly").GetBoolean());
        Assert.False(ro2.GetProperty("holdsWorkspaceLease").GetBoolean());

        var ro3 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "readOnly",
        });
        var ro3Id = ro3.GetProperty("terminalId").GetString()!;
        Assert.True(ro3.GetProperty("isReadOnly").GetBoolean());
        Assert.False(ro3.GetProperty("holdsWorkspaceLease").GetBoolean());

        // 4th read-only terminal exceeds the per-ticket cap of 3.
        var ro4 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "codex",
            permissionMode = "readOnly",
        }, HttpStatusCode.Conflict);
        Assert.Equal("terminal_limit_reached", ro4.GetProperty("code").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{rwId}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{ro1Id}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{ro2Id}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{ro3Id}/stop");
    }

    [Fact]
    public async Task Terminal_sessions_persist_across_restart_as_interrupted_without_storing_pty_bytes()
    {
        using var dataDir = new TempDir();
        using var claudeRoot = new TempDir();
        using var repo = await GitTestRepo.CreateAsync();
        using var claude = FakeAgent.Create(ProviderKind.ClaudeCode, new { loggedIn = true });
        using var codex = FakeAgent.Create(ProviderKind.Codex, new { loggedIn = true });
        await using var fakeJira = await FakeAtlassianMcp.StartAsync();
        var creds = new KanbanShift.Infrastructure.Credentials.CredentialStore("KanbanShift-Test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {

            async Task<Microsoft.AspNetCore.Builder.WebApplication> StartHostAsync()
            {
                var identity = new InstanceIdentity("term-persist-" + Guid.NewGuid().ToString("N")[..8]);
                var app = KanbanShiftHost.Build(new KanbanShiftHostOptions(
                    dataDir.AppPaths,
                    0,
                    identity,
                    _ => { },
                    Modules: AppModules.All(),
                    ConfigureServices: s =>
                    {
                        s.AddLogging(logging =>
                        {
                            logging.SetMinimumLevel(LogLevel.Warning);
                            logging.AddFilter("KanbanShift", LogLevel.Warning);
                        });
                        s.AddSingleton(creds);
                        s.AddSingleton(HostFixture.IsolatedProviders);
                        s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
                        {
                            Endpoint = fakeJira.Endpoint,
                            CallTimeout = TimeSpan.FromSeconds(20),
                        });
                        s.AddSingleton(new TerminalOptions
                        {
                            ClaudeProjectsRoot = claudeRoot.Path,
                        });
                    }));
                dataDir.AppPaths.EnsureCreated();
                await KanbanShiftHost.InitializeAsync(app);
                await app.StartAsync();
                return app;
            }

            string projectId;
            string ticketId;
            string termId;
            string cliSessionId;
            string crashedId = "01ZZZZZZZZZZZZZZZZZZZZZZZZ";

            await using (var app1 = await StartHostAsync())
            {
                var origin1 = app1.Services.GetRequiredService<LocalEndpoint>().Origin;
                using var http1 = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(origin1) };
                var (cookie1, csrf1) = await LoginHostAsync(app1, http1, origin1);

                var project = await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Post, "/api/projects", new { path = repo.Path }, HttpStatusCode.Created);
                projectId = project.GetProperty("id").GetString()!;
                await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Post, "/api/jira/connection/api-token", new
                {
                    email = FakeAtlassianMcp.Email,
                    token = FakeAtlassianMcp.Token,
                });
                fakeJira.AddIssue("DUR-1", "Durable terminals", "Persist metadata.");
                var imported = await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new { issueKeys = new[] { "DUR-1" } });
                ticketId = imported[0].GetProperty("ticketId").GetString()!;
                await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Put, "/api/providers/claudeCode/path", new { path = claude.Exe });
                await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Put, "/api/providers/codex/path", new { path = codex.Exe });

                var started = await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Post, $"/api/tickets/{ticketId}/terminals", new
                {
                    provider = "claudeCode",
                    model = "sonnet",
                    effort = "high",
                    permissionMode = "acceptEdits",
                });
                termId = started.GetProperty("terminalId").GetString()!;
                cliSessionId = started.GetProperty("cliSessionId").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(cliSessionId));

                await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Post, $"/api/terminals/{termId}/input", new
                {
                    data = "ECHO secret-keystroke-d33-check\r",
                }, HttpStatusCode.NoContent);

                var deadline = DateTime.UtcNow + WaitLimit;
                while (DateTime.UtcNow < deadline)
                {
                    var snap = await SendJsonAsync(http1, origin1, cookie1, csrf1, HttpMethod.Get, $"/api/terminals/{termId}");
                    if (snap.GetProperty("scrollback").GetString()?.Contains("ECHOED:secret-keystroke-d33-check", StringComparison.Ordinal) == true)
                    {
                        break;
                    }

                    await Task.Delay(50);
                }

                // Simulate an ungracefully crashed 'running' row in SQLite alongside our live terminal.
                var db1 = app1.Services.GetRequiredService<SqliteDatabase>();
                await db1.WriteAsync((c, tx) => c.ExecuteAsync(
                    """
                INSERT INTO terminal_sessions (
                    id, project_id, ticket_id, provider_kind, role, permission_mode, workspace_path, status, created_at, started_at
                )
                VALUES (@id, @projectId, @ticketId, 'claudeCode', 'code', 'default', @workspacePath, 'running', @now, @now)
                """,
                    new
                    {
                        id = crashedId,
                        projectId,
                        ticketId,
                        workspacePath = repo.Path,
                        now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000,
                    }, tx));

                // D33: verify SQLite schema and persisted metadata contain ZERO terminal output or keystrokes.
                await using (var read = await db1.OpenReadAsync())
                {
                    var persistedText = await read.QuerySingleAsync<string>(
                        "SELECT COALESCE(error_detail, '') || '|' || COALESCE(cli_session_id, '') FROM terminal_sessions WHERE id = @id",
                        new { id = termId });
                    Assert.DoesNotContain("secret-keystroke-d33-check", persistedText, StringComparison.Ordinal);
                    Assert.DoesNotContain("ECHOED:", persistedText, StringComparison.Ordinal);
                }

                await app1.StopAsync();
            }

            // Write transcript file for the interrupted terminal so Resume is 'ready' after restart.
            var slugDir = Path.Combine(claudeRoot.Path, SessionLogLocator.ClaudeWorkspaceSlug(repo.Path));
            Directory.CreateDirectory(slugDir);
            await File.WriteAllLinesAsync(Path.Combine(slugDir, cliSessionId + ".jsonl"),
                Enumerable.Range(1, 12).Select(i => JsonSerializer.Serialize(new
                {
                    type = "assistant",
                    message = new { content = $"Reply {i}" },
                })));

            // Start a brand-new host over the SAME SQLite database (empty RAM).
            await using (var app2 = await StartHostAsync())
            {
                var origin2 = app2.Services.GetRequiredService<LocalEndpoint>().Origin;
                using var http2 = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(origin2) };
                var (cookie2, csrf2) = await LoginHostAsync(app2, http2, origin2);

                var restored = await SendJsonAsync(http2, origin2, cookie2, csrf2, HttpMethod.Get, $"/api/tickets/{ticketId}/terminals");
                var list = restored.EnumerateArray().ToList();
                var restoredGraceful = Assert.Single(list, t => t.GetProperty("terminalId").GetString() == termId);
                Assert.Equal("interrupted", restoredGraceful.GetProperty("status").GetString());
                Assert.Equal(cliSessionId, restoredGraceful.GetProperty("cliSessionId").GetString());
                Assert.Equal(ResumeStates.Ready, restoredGraceful.GetProperty("resume").GetProperty("state").GetString());
                var preview = await SendJsonAsync(http2, origin2, cookie2, csrf2, HttpMethod.Get, $"/api/terminals/{termId}");
                Assert.Equal("", preview.GetProperty("scrollback").GetString());
                var turns = preview.GetProperty("transcript");
                Assert.Equal(10, turns.GetArrayLength());
                Assert.Equal("Reply 3", turns[0].GetProperty("text").GetString());
                Assert.Equal("Reply 12", turns[9].GetProperty("text").GetString());

                var restoredCrashed = Assert.Single(list, t => t.GetProperty("terminalId").GetString() == crashedId);
                Assert.Equal("interrupted", restoredCrashed.GetProperty("status").GetString());
                Assert.Equal(ResumeStates.TranscriptMissing, restoredCrashed.GetProperty("resume").GetProperty("state").GetString());

                // Resume the interrupted terminal with the persisted cliSessionId.
                var resumed = await SendJsonAsync(http2, origin2, cookie2, csrf2, HttpMethod.Post, $"/api/tickets/{ticketId}/terminals", new
                {
                    provider = "claudeCode",
                    cliSessionId,
                    permissionMode = "acceptEdits",
                });
                var resumedId = resumed.GetProperty("terminalId").GetString()!;
                Assert.Equal("running", resumed.GetProperty("status").GetString());
                Assert.Equal(cliSessionId, resumed.GetProperty("cliSessionId").GetString());

                await SendJsonAsync(http2, origin2, cookie2, csrf2, HttpMethod.Post, $"/api/terminals/{resumedId}/stop");
                await app2.StopAsync();
            }
        }
        finally
        {
            creds.DeleteAll();
        }
    }

    [Fact]
    public async Task Hide_keeps_terminal_running_while_delete_stops_and_preserves_resumable_history()
    {
        using var claudeRoot = new TempDir();
        await using var env = await SessionsTests.SetupAsync(configure: services =>
        {
            services.AddSingleton(new TerminalOptions
            {
                ClaudeProjectsRoot = claudeRoot.Path,
            });
        });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "acceptEdits",
        });
        var terminalId = started.GetProperty("terminalId").GetString()!;
        var cliSessionId = started.GetProperty("cliSessionId").GetString()!;
        await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");

        var slugDir = Path.Combine(claudeRoot.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.Repo.Path));
        Directory.CreateDirectory(slugDir);
        await File.WriteAllTextAsync(Path.Combine(slugDir, cliSessionId + ".jsonl"), "{\"type\":\"assistant\"}\n");

        // Q2 "Keep running": An active background PTY stays discoverable after a reload.
        var hidden = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/hide");
        Assert.Equal("running", hidden.GetProperty("status").GetString());
        Assert.True(hidden.GetProperty("hiddenAt").GetInt64() > 0);

        var visibleList = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/terminals");
        var background = Assert.Single(visibleList.EnumerateArray(), t => t.GetProperty("terminalId").GetString() == terminalId);
        Assert.True(background.GetProperty("hiddenAt").GetInt64() > 0);

        // PTY is still alive, accepts input, and still blocks a 2nd writable terminal.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new { data = "ECHO still-alive\r" }, HttpStatusCode.NoContent);
        await WaitScrollbackContainsAsync(env, terminalId, "ECHOED:still-alive");

        var conflict = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        }, HttpStatusCode.Conflict);
        Assert.Equal(terminalId, conflict.GetProperty("activeTerminalId").GetString());

        var shown = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/show");
        Assert.Equal(terminalId, shown.GetProperty("terminalId").GetString());
        Assert.Equal(cliSessionId, shown.GetProperty("cliSessionId").GetString());
        Assert.False(shown.TryGetProperty("hiddenAt", out var at) && at.ValueKind == JsonValueKind.Number);

        // DELETE stops the active terminal, hides/dismisses it, and keeps its cli_session_id resumable in resumable-sessions.
        await env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/terminals/{terminalId}", expected: HttpStatusCode.NoContent);
        await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}", expected: HttpStatusCode.NotFound);

        var resumable = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/resumable-sessions");
        var entry = Assert.Single(resumable.EnumerateArray(), s => s.GetProperty("id").GetString() == terminalId);
        Assert.Equal("terminal", entry.GetProperty("source").GetString());
        Assert.Equal(cliSessionId, entry.GetProperty("cliSessionId").GetString());
        Assert.Equal(ResumeStates.Ready, entry.GetProperty("resume").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Codex_rollout_id_discovery_captures_unowned_session_excludes_owned_and_verifies_exact_id()
    {
        await using var env = await SessionsTests.SetupAsync(configure: services =>
        {
            services.AddSingleton(new TerminalOptions
            {
                CodexDiscoveryDelays = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(150)],
            });
        });

        var paths = env.Ctx.F.App.Services.GetRequiredService<AppPaths>();
        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        var codexHome = Path.Combine(paths.Providers, "codex");
        var dayDir = Path.Combine(codexHome, "sessions", "2026", "12", "18");
        Directory.CreateDirectory(dayDir);

        // Create a rollout file owned by an older terminal in SQLite.
        var ownedRollout = Path.Combine(dayDir, "rollout-2026-12-18T10-00-00-codex-owned-1.jsonl");
        await File.WriteAllTextAsync(ownedRollout, JsonSerializer.Serialize(new
        {
            timestamp = "2026-12-18T10:00:00.000Z",
            type = "session_meta",
            payload = new { id = "codex-owned-1", cwd = env.Repo.Path },
        }) + "\n");

        await db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO terminal_sessions (
                id, project_id, ticket_id, provider_kind, role, permission_mode, cli_session_id,
                workspace_path, codex_home_path, status, created_at, ended_at
            )
            VALUES ('01OWNEDTERMINAL00000000000', @projectId, @ticketId, 'codex', 'code', 'default', 'codex-owned-1',
                    @workspacePath, @codexHome, 'exited', @now, @now)
            """,
            new
            {
                projectId = env.ProjectId,
                ticketId = env.Tickets[0],
                workspacePath = env.Repo.Path,
                codexHome,
                now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5000,
            }, tx));

        var events = new ConcurrentQueue<JsonElement>();
        await using var hub = CreateHub(env);
        hub.On<JsonElement[]>("events", batch =>
        {
            foreach (var item in batch)
            {
                events.Enqueue(item.Clone());
            }
        });
        await hub.StartAsync();
        await hub.InvokeAsync("SubscribeProject", env.ProjectId);
        await hub.InvokeAsync("SubscribeTicket", env.Tickets[0]);

        // Launch a fresh Codex terminal with no cliSessionId: must NOT claim codex-owned-1.
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "codex",
            permissionMode = "default",
        });
        var terminalId = started.GetProperty("terminalId").GetString()!;
        await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");
        await Task.Delay(200);
        var beforeFresh = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
        var beforeFreshTerm = beforeFresh.GetProperty("terminal");
        Assert.False(beforeFreshTerm.TryGetProperty("cliSessionId", out var beforeId) && beforeId.ValueKind == JsonValueKind.String);

        // Now write a brand-new rollout file matching cwd and createdAt -> watcher discovers and broadcasts it.
        var freshRollout = Path.Combine(dayDir, "rollout-2026-12-18T10-00-05-codex-fresh-2.jsonl");
        await File.WriteAllTextAsync(freshRollout, JsonSerializer.Serialize(new
        {
            timestamp = "2026-12-18T10:00:05.000Z",
            type = "session_meta",
            payload = new { id = "codex-fresh-2", cwd = env.Repo.Path },
        }) + "\n");

        await WaitConditionAsync(() =>
        {
            foreach (var e in events)
            {
                if (e.GetProperty("type").GetString() == TerminalEventTypes.Changed
                    && e.GetProperty("payload").TryGetProperty("terminal", out var term)
                    && term.GetProperty("terminalId").GetString() == terminalId
                    && term.TryGetProperty("cliSessionId", out var cid)
                    && cid.GetString() == "codex-fresh-2")
                {
                    return true;
                }
            }

            return false;
        }, "TerminalChanged with discovered Codex cliSessionId");

        // Verify persisted in SQLite.
        await using (var read = await db.OpenReadAsync())
        {
            var storedId = await read.QuerySingleAsync<string?>(
                "SELECT cli_session_id FROM terminal_sessions WHERE id = @id",
                new { id = terminalId });
            Assert.Equal("codex-fresh-2", storedId);
        }

        // Exact verification MUST return null when an explicit cliSessionId file is missing (never guess a recent file).
        Assert.Null(SessionLogLocator.FindCodexRolloutLog(codexHome, cliSessionId: "missing-codex-id", workspacePath: env.Repo.Path));
        Assert.Equal(freshRollout, SessionLogLocator.FindCodexRolloutLog(codexHome, cliSessionId: "codex-fresh-2", workspacePath: env.Repo.Path));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop");
    }

    [Fact]
    public async Task Resume_assessor_reports_all_states_blocks_missing_transcript_and_merges_resumable_sessions()
    {
        using var claudeRoot = new TempDir();
        await using var env = await SessionsTests.SetupAsync(configure: services =>
        {
            services.AddSingleton(new TerminalOptions
            {
                ClaudeProjectsRoot = claudeRoot.Path,
            });
        });

        var assessor = env.Ctx.F.App.Services.GetRequiredService<TerminalResumeAssessor>();
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var snapshot = await assessor.RefreshProvidersAsync();

        // 1. unsupported (GeminiCli)
        var unsupported = assessor.AssessWithSnapshot(
            new ResumeAssessmentInput(ProviderKind.GeminiCli, null, "gem-1", env.Repo.Path, null, false),
            snapshot);
        Assert.Equal(ResumeStates.Unsupported, unsupported.State);

        // 2. workspace_missing (reason includes missing path)
        var missingPath = Path.Combine(claudeRoot.Path, "does-not-exist-wt");
        var missingWs = assessor.AssessWithSnapshot(
            new ResumeAssessmentInput(ProviderKind.ClaudeCode, null, "cli-1", missingPath, null, false),
            snapshot);
        Assert.Equal(ResumeStates.WorkspaceMissing, missingWs.State);
        Assert.Contains(missingPath, missingWs.Reason, StringComparison.Ordinal);

        // 3. transcript_missing (exact reason + blocks launching Claude --resume via POST /terminals)
        var missingTx = assessor.AssessWithSnapshot(
            new ResumeAssessmentInput(ProviderKind.ClaudeCode, null, "cli-deleted-1", env.Repo.Path, null, false),
            snapshot);
        Assert.Equal(ResumeStates.TranscriptMissing, missingTx.State);
        Assert.Equal("The CLI no longer has this conversation", missingTx.Reason);

        var claudeCallsBefore = env.Claude.Log().Count;
        var blockedResume = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            cliSessionId = "cli-deleted-1",
            permissionMode = "default",
        }, HttpStatusCode.BadRequest);
        Assert.Equal(ResumeStates.TranscriptMissing, blockedResume.GetProperty("code").GetString());
        Assert.Equal("The CLI no longer has this conversation", blockedResume.GetProperty("error").GetString());
        Assert.Equal(claudeCallsBefore, env.Claude.Log().Count);

        // Create a structured workflow session and write its transcript on disk.
        var wfSession = await sessions.StartAsync(new StartSessionRequest(env.Tickets[0], ProviderKind.ClaudeCode, AgentMode.Write, "Plan work")
        {
            WorkflowStep = "implement",
        });
        await WaitConditionAsync(async () =>
        {
            var s = await sessions.GetAsync(wfSession.Id);
            return s is { Status: SessionStatus.Idle, CliSessionId.Length: > 0 };
        }, "workflow session idle");
        var wfEnded = await sessions.EndAsync(wfSession.Id, SessionStatus.Completed, "step_completed");
        var slugDir = Path.Combine(claudeRoot.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.Repo.Path));
        Directory.CreateDirectory(slugDir);
        await File.WriteAllTextAsync(Path.Combine(slugDir, wfEnded.CliSessionId + ".jsonl"), "{\"type\":\"assistant\"}\n");

        // 4. ready when transcript + workspace exist, logged in, and no writable terminal open.
        var ready = assessor.AssessWithSnapshot(
            new ResumeAssessmentInput(ProviderKind.ClaudeCode, null, wfEnded.CliSessionId, env.Repo.Path, null, false),
            snapshot);
        Assert.Equal(ResumeStates.Ready, ready.State);

        // 5. busy when another writable terminal is open on the ticket (includes activeTerminalId); read-only review stays ready.
        var openTerm = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "codex",
            permissionMode = "default",
        });
        var openTermId = openTerm.GetProperty("terminalId").GetString()!;

        var resumableBusy = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/resumable-sessions");
        var merged = resumableBusy.EnumerateArray().ToList();
        Assert.True(merged.Count >= 2);
        Assert.Contains(merged, x => x.GetProperty("id").GetString() == openTermId && x.GetProperty("source").GetString() == "terminal");
        var wfItem = Assert.Single(merged, x => x.GetProperty("id").GetString() == wfSession.Id);
        Assert.Equal("workflow", wfItem.GetProperty("source").GetString());
        Assert.Equal("implement", wfItem.GetProperty("workflowStep").GetString());
        Assert.Equal(ResumeStates.Busy, wfItem.GetProperty("resume").GetProperty("state").GetString());
        Assert.Equal(openTermId, wfItem.GetProperty("resume").GetProperty("activeTerminalId").GetString());

        var roReady = assessor.AssessWithSnapshot(
            new ResumeAssessmentInput(ProviderKind.ClaudeCode, null, wfEnded.CliSessionId, env.Repo.Path, null, IsReadOnly: true, ActiveWritableTerminalId: openTermId),
            snapshot);
        Assert.Equal(ResumeStates.Ready, roReady.State);

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{openTermId}/stop");

        // 6. signed_out when provider loses login.
        env.Claude.SetState(new { loggedIn = false });
        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/providers/claudeCode/refresh");
        var resumableSignedOut = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/resumable-sessions");
        var wfSignedOut = Assert.Single(resumableSignedOut.EnumerateArray(), x => x.GetProperty("id").GetString() == wfSession.Id);
        Assert.Equal(ResumeStates.SignedOut, wfSignedOut.GetProperty("resume").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Atomic_replace_terminal_transfers_lease_continuously_blocking_queued_workflow()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = new[] { "app.txt" } }, writeFiles = new Dictionary<string, string> { ["app.txt"] = "v1" } });

        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var workspace = blocked.GetProperty("workspacePath").GetString()!;

        // Open an editing terminal holding the workspace writer lease.
        var oldTerm = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            model = "sonnet",
            permissionMode = "acceptEdits",
        });
        var oldTermId = oldTerm.GetProperty("terminalId").GetString()!;
        await WaitScrollbackContainsAsync(env, oldTermId, "FAKE_TERM_READY");

        // Queue a workflow rework step that waits on the workspace writer lease.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Keep waiting during atomic replace.",
        });
        await WaitConditionAsync(async () =>
        {
            var wf = await WorkflowTests.GetAsync(env);
            return wf.TryGetProperty("waiting", out var w) && w.GetString() == WorkflowWaiting.WorkspaceBusy;
        }, "workflow queued on workspace lease");

        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        var releasedCount = 0;
        Action onReleased = () => Interlocked.Increment(ref releasedCount);
        leases.Released += onReleased;
        try
        {
            // Atomically replace the terminal (e.g. model/effort switch) while workflow is waiting.
            var replacement = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
            {
                provider = "claudeCode",
                model = "opus",
                effort = "high",
                permissionMode = "acceptEdits",
                replaceTerminalId = oldTermId,
            });
            var newTermId = replacement.GetProperty("terminalId").GetString()!;
            Assert.NotEqual(oldTermId, newTermId);
            Assert.Equal("running", replacement.GetProperty("status").GetString());
            Assert.True(replacement.GetProperty("holdsWorkspaceLease").GetBoolean());
            Assert.Equal(oldTermId, replacement.GetProperty("replacedTerminalId").GetString());
            await WaitScrollbackContainsAsync(env, newTermId, "FAKE_TERM_READY");

            // Workspace lease was NEVER released between stop and start, and now belongs to the replacement terminal.
            Assert.Equal(0, Volatile.Read(ref releasedCount));
            var holder = await leases.HolderAsync(workspace);
            Assert.NotNull(holder);
            Assert.Equal(WorkspaceLeaseHolders.ForTerminal(newTermId), holder!.HolderId);

            // Workflow step must STILL be queued waiting on workspace lease (never hijacked!).
            var sessionsAfter = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions");
            var queuedImplement = Assert.Single(sessionsAfter.EnumerateArray(), s => s.GetProperty("status").GetString() == "queued");
            Assert.Equal(SessionQueueCodes.WorkspaceBusy, queuedImplement.GetProperty("statusCode").GetString());

            // Verify replaced_terminal_id persisted in SQLite.
            var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
            await using (var read = await db.OpenReadAsync())
            {
                var recordedReplaced = await read.QuerySingleAsync<string?>(
                    "SELECT replaced_terminal_id FROM terminal_sessions WHERE id = @id",
                    new { id = newTermId });
                Assert.Equal(oldTermId, recordedReplaced);
            }

            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{newTermId}/hand-back");
        }
        finally
        {
            leases.Released -= onReleased;
        }
    }

    private static async Task<(string Cookie, string Csrf)> LoginHostAsync(Microsoft.AspNetCore.Builder.WebApplication app, HttpClient client, string origin)
    {
        var token = app.Services.GetRequiredService<KanbanShift.Infrastructure.Security.BootstrapTokens>().Issue();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/exchange")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { token }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("Origin", origin);
        using var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var cookie = res.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var body = JsonElement.Parse(await res.Content.ReadAsStringAsync());
        return (cookie, body.GetProperty("csrfToken").GetString()!);
    }

    private static async Task<JsonElement> SendJsonAsync(
        HttpClient client,
        string origin,
        string cookie,
        string csrf,
        HttpMethod method,
        string path,
        object? body = null,
        HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var req = new HttpRequestMessage(method, path);
        req.Headers.Add("Cookie", cookie);
        req.Headers.Add("Origin", origin);
        if (method != HttpMethod.Get)
        {
            req.Headers.Add(KanbanShift.Infrastructure.Security.LocalSecurityMiddleware.CsrfHeader, csrf);
        }

        if (body is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var res = await client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(res.StatusCode == expected, $"{method} {path} returned {(int)res.StatusCode} ({res.StatusCode}), expected {(int)expected}: {text}");
        return string.IsNullOrWhiteSpace(text) ? default : JsonElement.Parse(text);
    }

    private sealed class MapWorkspaceLookup(ConcurrentDictionary<string, string> map) : ITicketWorkspaceLookup
    {
        public Task<string?> PlanContextAsync(string ticketId, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<bool> IsPlanningAsync(string ticketId, CancellationToken ct) => Task.FromResult(false);

        public Task<string?> FindWorkspacePathAsync(string ticketId, CancellationToken ct = default) =>
            Task.FromResult(map.TryGetValue(ticketId, out var path) ? path : null);
    }

    private sealed class MutableLimitsProvider(int maxConcurrent, int maxPerSubscription) : IAgentLimitsProvider
    {
        private AgentConcurrencyLimits _current = new(maxConcurrent, maxPerSubscription);

        public event Action? Changed;

        public Task<AgentConcurrencyLimits> GetLimitsAsync(CancellationToken ct = default) => Task.FromResult(_current);

        public void SetLimits(int maxConcurrent, int maxPerSubscription)
        {
            _current = new AgentConcurrencyLimits(maxConcurrent, maxPerSubscription);
            Changed?.Invoke();
        }
    }

    private static HubConnection CreateHub(SessionsTests.Env env) => new HubConnectionBuilder()
        .WithUrl(env.Ctx.F.Origin + "/hubs/app", o =>
        {
            o.Headers["Cookie"] = env.Ctx.Cookie;
            o.Headers["Origin"] = env.Ctx.F.Origin;
        })
        .Build();

    [Fact]
    public async Task Terminal_start_uses_ticket_workflow_defaults_when_options_are_omitted()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            codeProvider = "claudeCode",
            codeModel = "opus",
            codeEffort = "high",
            openTerminal = true,
            targetColumn = "explain",
        });

        // Omit provider, model, effort, and permissionMode completely (skipping any launch dialog).
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new { });
        var terminalId = started.GetProperty("terminalId").GetString()!;
        Assert.Equal("running", started.GetProperty("status").GetString());
        Assert.Equal("claudeCode", started.GetProperty("provider").GetString());
        Assert.Equal("opus", started.GetProperty("model").GetString());
        Assert.Equal("high", started.GetProperty("effort").GetString());
        Assert.Equal("default", started.GetProperty("permissionMode").GetString());
        Assert.True(started.GetProperty("holdsWorkspaceLease").GetBoolean());

        await WaitScrollbackContainsAsync(env, terminalId, "FAKE_TERM_READY");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop");
    }

    [Fact(Skip = "Windows only", SkipUnless = nameof(TestOs.IsWindows), SkipType = typeof(TestOs))]
    public void Shell_command_builder_prefers_pwsh_on_path_and_falls_back_to_windows_powershell_with_no_logo()
    {
        using var tmp = new TempDir();
        var pwshDir = Path.Combine(tmp.Path, "pwsh-bin");
        Directory.CreateDirectory(pwshDir);
        var fakePwsh = Path.Combine(pwshDir, "pwsh.exe");
        File.WriteAllText(fakePwsh, string.Empty);

        var fakeWinRoot = Path.Combine(tmp.Path, "Windows");
        var psDir = Path.Combine(fakeWinRoot, "System32", "WindowsPowerShell", "v1.0");
        Directory.CreateDirectory(psDir);
        var fakePowerShell = Path.Combine(psDir, "powershell.exe");
        File.WriteAllText(fakePowerShell, string.Empty);

        var expectedArgs = new[]
        {
            "-NoLogo",
            "-NoExit",
            "-Command",
            TerminalCommandBuilder.ShellUtf8InitCommand,
        };

        var preferred = TerminalCommandBuilder.BuildShell(pathVariable: pwshDir, systemRoot: fakeWinRoot);
        Assert.Equal(fakePwsh, preferred.ExecutablePath);
        Assert.Equal(expectedArgs, preferred.Arguments);
        Assert.Single(preferred.Environment);
        Assert.Equal("1", preferred.Environment["PYTHONUTF8"]);
        Assert.Null(preferred.CliSessionId);
        Assert.Null(preferred.McpConfigPath);

        var emptyPathDir = Path.Combine(tmp.Path, "empty-bin");
        Directory.CreateDirectory(emptyPathDir);
        var fallback = TerminalCommandBuilder.BuildShell(pathVariable: emptyPathDir, systemRoot: fakeWinRoot);
        Assert.Equal(fakePowerShell, fallback.ExecutablePath);
        Assert.Equal(expectedArgs, fallback.Arguments);
        Assert.Single(fallback.Environment);
        Assert.Equal("1", fallback.Environment["PYTHONUTF8"]);
        Assert.Null(fallback.CliSessionId);
        Assert.Null(fallback.McpConfigPath);

        var missingRoot = Path.Combine(tmp.Path, "missing-windows");
        var ex = Assert.Throws<TerminalException>(() => TerminalCommandBuilder.BuildShell(pathVariable: emptyPathDir, systemRoot: missingRoot));
        Assert.Equal("shell_unavailable", ex.Code);

        // Relative PATH entries (., .\sub, .., \rel) must be ignored so CWD binaries cannot hijack shell resolution.
        var relativeWithValidLater = string.Join(Path.PathSeparator, [".", ".\\pwsh-bin", "..", "\\pwsh-bin", pwshDir]);
        var resolved = TerminalCommandBuilder.ResolveShellExecutable(pathVariable: relativeWithValidLater, systemRoot: fakeWinRoot);
        Assert.Equal(fakePwsh, resolved);

        var relativeOnly = string.Join(Path.PathSeparator, [".", ".\\pwsh-bin", "..", "\\pwsh-bin"]);
        var relativeFallback = TerminalCommandBuilder.ResolveShellExecutable(pathVariable: relativeOnly, systemRoot: fakeWinRoot);
        Assert.Equal(fakePowerShell, relativeFallback);
    }

    [Fact]
    public async Task Workspace_shell_runs_command_receives_output_scrubs_secrets_and_cleans_up_job_object_on_stop_and_exit()
    {
        var previousLeak = Environment.GetEnvironmentVariable("KANBANSHIFT_SECRET_SHELL_LEAK");
        Environment.SetEnvironmentVariable("KANBANSHIFT_SECRET_SHELL_LEAK", "must-not-reach-shell");
        try
        {
            await using var env = await SessionsTests.SetupAsync();
            var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
            var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
            var terminalChunks = new ConcurrentQueue<JsonElement>();

            await using var terminalHub = CreateHub(env);
            terminalHub.On<JsonElement>(TerminalEventTypes.OutputMethod, chunk => terminalChunks.Enqueue(chunk));
            await terminalHub.StartAsync(TestContext.Current.CancellationToken);

            // Launch kind: "shell" with NO provider, NO model, and NO permissionMode.
            var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
            {
                kind = "shell",
                cols = 100,
                rows = 30,
            });
            var terminalId = started.GetProperty("terminalId").GetString()!;
            Assert.Equal("shell", started.GetProperty("kind").GetString());
            Assert.Equal("running", started.GetProperty("status").GetString());
            Assert.False(started.GetProperty("isReadOnly").GetBoolean());
            Assert.False(started.GetProperty("holdsWorkspaceLease").GetBoolean());
            Assert.Equal(env.Repo.Path, started.GetProperty("workspacePath").GetString(), StringComparer.OrdinalIgnoreCase);
            Assert.False(started.TryGetProperty("profileId", out var profProp) && profProp.ValueKind == JsonValueKind.String);
            Assert.False(started.TryGetProperty("cliSessionId", out var cliProp) && cliProp.ValueKind == JsonValueKind.String);
            Assert.False(started.TryGetProperty("resume", out var resumeProp) && resumeProp.ValueKind == JsonValueKind.Object);
            var shellModel = started.GetProperty("model").GetString();
            string[] shells = OperatingSystem.IsWindows() ? ["pwsh", "powershell"] : ["zsh", "bash"];
            Assert.Contains(shellModel, shells);
            Assert.Null(await leases.HolderAsync(env.Repo.Path));

            await terminalHub.InvokeAsync("SubscribeTerminal", terminalId, TestContext.Current.CancellationToken);

            // Run a command, check working directory, and confirm secret & MCP token env vars never leak into shell PTYs.
            // Split marker literals so the echo of the input cannot satisfy output assertions before the shell runs the command.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
            {
                data = OperatingSystem.IsWindows() ? "echo ('hello-' + 'workspace-shell')\r" : "echo 'hello-''workspace-shell'\r",
            }, HttpStatusCode.NoContent);
            await WaitScrollbackContainsAsync(env, terminalId, "hello-workspace-shell");
            await WaitConditionAsync(() => !terminalChunks.IsEmpty, "SignalR terminalOutput chunk for workspace shell");

            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
            {
                data = OperatingSystem.IsWindows()
                    ? "Write-Output ('CWD' + '=' + (Get-Location).Path); Write-Output ('LEAK' + '=' + $env:KANBANSHIFT_SECRET_SHELL_LEAK + '|MCP=' + $env:KANBANSHIFT_MCP_TOKEN + '=END')\r"
                    : "echo 'CWD''='\"$PWD\"; echo 'LEAK''='\"$KANBANSHIFT_SECRET_SHELL_LEAK|MCP=$KANBANSHIFT_MCP_TOKEN=END\"\r",
            }, HttpStatusCode.NoContent);
            await WaitScrollbackContainsAsync(env, terminalId, "LEAK=|MCP==END");
            var envSnap = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
            var snapText = envSnap.GetProperty("scrollback").GetString()!;
            Assert.Contains("CWD=" + env.Repo.Path, snapText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("must-not-reach-shell", snapText, StringComparison.Ordinal);

            // Clean natural exit updates terminal status and ProcessRegistry.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
            {
                data = "exit 0\r",
            }, HttpStatusCode.NoContent);
            await WaitConditionAsync(async () =>
            {
                var snap = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
                return snap.GetProperty("terminal").GetProperty("status").GetString() == "exited";
            }, "workspace shell natural exit");

            var exitedSnap = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
            Assert.Equal(0, exitedSnap.GetProperty("terminal").GetProperty("exitCode").GetInt32());

            await using (var read = await db.OpenReadAsync(TestContext.Current.CancellationToken))
            {
                var procStatus = await read.QuerySingleAsync<string>(
                    "SELECT status FROM processes WHERE session_id = @id",
                    new { id = terminalId });
                Assert.Equal("exited", procStatus);
            }

            // Spawn a long-running grandchild process inside a second shell (UseShellExecute=false via -NoNewWindow)
            // and verify Stop kills the entire Job Object process tree.
            var shell2 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
            {
                kind = "shell",
            });
            var shell2Id = shell2.GetProperty("terminalId").GetString()!;
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{shell2Id}/input", new
            {
                data = OperatingSystem.IsWindows()
                    ? "$p = Start-Process -NoNewWindow -FilePath cmd.exe -ArgumentList '/c','ping -n 60 127.0.0.1 >nul' -PassThru; Write-Output ('SHELL_CHILD_' + 'PID:' + $p.Id)\r"
                    : "sleep 60 & echo 'SHELL_CHILD_''PID:'$!\r",
            }, HttpStatusCode.NoContent);
            int childPid = 0;
            await WaitConditionAsync(async () =>
            {
                var snap = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{shell2Id}");
                var scrollback = snap.GetProperty("scrollback").GetString() ?? string.Empty;
                var m = ShellChildPidPattern().Match(scrollback);
                if (!m.Success)
                {
                    return false;
                }

                childPid = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                return childPid > 0;
            }, "SHELL_CHILD_PID in workspace shell output");
            Assert.True(ProcessInfo.IsAlive(childPid), "Grandchild spawned by workspace shell should be alive before Stop.");

            var stopped = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{shell2Id}/stop", new
            {
                reason = "stopped_by_user",
            });
            Assert.Equal("stopped", stopped.GetProperty("status").GetString());
            Assert.False(stopped.GetProperty("holdsWorkspaceLease").GetBoolean());

            await WaitConditionAsync(() => !ProcessInfo.IsAlive(childPid), "workspace shell grandchild killed by Job Object");
            await using (var read = await db.OpenReadAsync(TestContext.Current.CancellationToken))
            {
                var procStatus = await read.QuerySingleAsync<string>(
                    "SELECT status FROM processes WHERE session_id = @id",
                    new { id = shell2Id });
                Assert.Equal("killed", procStatus);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("KANBANSHIFT_SECRET_SHELL_LEAK", previousLeak);
        }
    }

    [Fact]
    public async Task Workspace_shell_takes_no_lease_no_agent_slot_never_pauses_workflow_allows_four_per_ticket_and_isolates_tickets()
    {
        var limits = new MutableLimitsProvider(maxConcurrent: 1, maxPerSubscription: 1);
        await using var env = await SessionsTests.SetupAsync(
            tickets: 2,
            description: WorkflowTests.WithAc,
            configure: services =>
            {
                services.AddSingleton<IAgentLimitsProvider>(limits);
            });
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = new[] { "app.txt" } }, writeFiles = new Dictionary<string, string> { ["app.txt"] = "v1" } });

        await WorkflowTests.StartAsync(env);
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        var blocked = await WorkflowTests.WaitAsync(env, "testing/blocked");
        var workspace0 = blocked.GetProperty("workspacePath").GetString()!;

        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        var terminalsFacade = env.Ctx.F.App.Services.GetRequiredService<ITerminalsModule>();

        // Open 4 active workspace shells on Tickets[0] even though maxConcurrentAgents == 1.
        var shellIds0 = new List<string>(4);
        for (var i = 0; i < 4; i++)
        {
            var shell = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
            {
                kind = "shell",
            });
            Assert.Equal("shell", shell.GetProperty("kind").GetString());
            Assert.Equal("running", shell.GetProperty("status").GetString());
            Assert.False(shell.GetProperty("holdsWorkspaceLease").GetBoolean());
            Assert.Equal(workspace0, shell.GetProperty("workspacePath").GetString(), StringComparer.OrdinalIgnoreCase);
            shellIds0.Add(shell.GetProperty("terminalId").GetString()!);
        }

        // 5th shell on the same ticket is rejected with 409 terminal_limit_reached.
        var fifthShell = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            kind = "shell",
        }, HttpStatusCode.Conflict);
        Assert.Equal("terminal_limit_reached", fifthShell.GetProperty("code").GetString());

        // ZERO workspace leases, ZERO agent slots consumed, and shells never leak into resumable-sessions.
        Assert.Null(await leases.HolderAsync(workspace0));
        Assert.Equal((0, 0), terminalsFacade.GetLiveCounts());
        var resumable = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/resumable-sessions");
        foreach (var item in resumable.EnumerateArray())
        {
            Assert.DoesNotContain(item.GetProperty("id").GetString()!, shellIds0);
        }

        // Workflow rework MUST proceed immediately to completion while all 4 shells are open (never "Terminal open · workflow paused").
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Adjust message while 4 workspace shells are open.",
        });
        var reworked = await WorkflowTests.WaitAsync(env, "testing/blocked");
        Assert.False(reworked.TryGetProperty("waiting", out var waitingProp) && waitingProp.ValueKind == JsonValueKind.String);

        // An opt-in interactive agent CLI terminal (kind: "agent") still opens cleanly alongside the 4 shells and takes the 1 agent slot.
        var agentTerm = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        });
        var agentTermId = agentTerm.GetProperty("terminalId").GetString()!;
        Assert.Equal("agent", agentTerm.GetProperty("kind").GetString());
        Assert.Equal("running", agentTerm.GetProperty("status").GetString());
        Assert.True(agentTerm.GetProperty("holdsWorkspaceLease").GetBoolean());
        Assert.Equal((1, 0), terminalsFacade.GetLiveCounts());
        await WaitScrollbackContainsAsync(env, agentTermId, "FAKE_TERM_READY");

        // Even with 1/1 agent slots full, launching a workspace shell on Tickets[1] starts immediately without queueing.
        var shellTicket1 = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[1]}/terminals", new
        {
            kind = "shell",
        });
        var shellTicket1Id = shellTicket1.GetProperty("terminalId").GetString()!;
        Assert.Equal("shell", shellTicket1.GetProperty("kind").GetString());
        Assert.Equal("running", shellTicket1.GetProperty("status").GetString());
        Assert.False(shellTicket1.GetProperty("holdsWorkspaceLease").GetBoolean());
        Assert.Equal((1, 0), terminalsFacade.GetLiveCounts());

        // Strict ticket scoping on GET /api/tickets/{id}/terminals: Tickets[0] sees its 4 shells + 1 agent; Tickets[1] sees ONLY its shell.
        var list0 = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/terminals");
        var items0 = list0.EnumerateArray().ToList();
        Assert.Equal(5, items0.Count);
        Assert.All(items0, item => Assert.Equal(env.Tickets[0], item.GetProperty("ticketId").GetString()));
        Assert.Equal(4, items0.Count(item => item.GetProperty("kind").GetString() == "shell"));
        Assert.Equal(1, items0.Count(item => item.GetProperty("kind").GetString() == "agent"));
        Assert.DoesNotContain(items0, item => item.GetProperty("terminalId").GetString() == shellTicket1Id);

        var list1 = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[1]}/terminals");
        var items1 = list1.EnumerateArray().ToList();
        var onlyItem1 = Assert.Single(items1);
        Assert.Equal(env.Tickets[1], onlyItem1.GetProperty("ticketId").GetString());
        Assert.Equal(shellTicket1Id, onlyItem1.GetProperty("terminalId").GetString());
        Assert.Equal("shell", onlyItem1.GetProperty("kind").GetString());

        // Validation guards: shells cannot resume CLI sessions or replace agent terminals.
        var badResume = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            kind = "shell",
            cliSessionId = "some-session-id",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_request", badResume.GetProperty("code").GetString());

        var badReplace = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            kind = "shell",
            replaceTerminalId = agentTermId,
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_request", badReplace.GetProperty("code").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{agentTermId}/stop");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{shellTicket1Id}/stop");
        foreach (var id in shellIds0)
        {
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{id}/stop");
        }
    }

    [Fact]
    public async Task Workspace_shell_persists_kind_in_terminal_sessions_without_leaking_internal_profile_marker()
    {
        await using var env = await SessionsTests.SetupAsync();
        var store = env.Ctx.F.App.Services.GetRequiredService<TerminalStore>();

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            kind = "shell",
        });
        var terminalId = started.GetProperty("terminalId").GetString()!;

        var persisted = await store.GetAsync(terminalId, TestContext.Current.CancellationToken);
        Assert.NotNull(persisted);
        Assert.Equal(TerminalKind.Shell, persisted!.Kind);
        Assert.Null(persisted.ProfileId);
        Assert.Null(persisted.CliSessionId);

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop");
    }

    [Fact]
    public async Task Workspace_shell_preserves_vietnamese_utf8_output_and_sets_pythonutf8_in_conpty()
    {
        await using var env = await SessionsTests.SetupAsync();

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            kind = "shell",
            cols = 120,
            rows = 30,
        });
        var terminalId = started.GetProperty("terminalId").GetString()!;

        // Wait for the PowerShell startup command (UTF-8 encoding + chcp 65001) to finish and print the prompt before typing.
        if (OperatingSystem.IsWindows())
        {
            await WaitScrollbackContainsAsync(env, terminalId, "PS ");
        }

        // Split the Vietnamese literal so the echo of the input cannot satisfy the assertion before the shell runs it.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/input", new
        {
            data = OperatingSystem.IsWindows()
                ? $"Write-Output ('VIET_OK:' + '{VietnameseSamples.TerminalVietnamesePart1}' + '{VietnameseSamples.TerminalVietnamesePart2}'); Write-Output ('PYUTF8' + '=' + $env:PYTHONUTF8 + '|CP=' + [Console]::OutputEncoding.CodePage)\r"
                : $"echo 'VIET_OK:''{VietnameseSamples.TerminalVietnamesePart1}''{VietnameseSamples.TerminalVietnamesePart2}'; echo 'PYUTF8''='\"$PYTHONUTF8|CP=$(locale charmap)\"\r",
        }, HttpStatusCode.NoContent);

        var snap = await WaitScrollbackContainsAsync(env, terminalId, $"VIET_OK:{VietnameseSamples.TerminalVietnameseFull}");
        await WaitScrollbackContainsAsync(env, terminalId, OperatingSystem.IsWindows() ? "PYUTF8=1|CP=65001" : "PYUTF8=1|CP=UTF-8");
        var text = snap.GetProperty("scrollback").GetString()!;
        Assert.DoesNotContain('\uFFFD', text);
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/stop");

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Explicitly verify Windows PowerShell 5.1 (powershell.exe) fallback and UTF-8 init command even when pwsh.exe is on PATH.
        var winPsPlan = TerminalCommandBuilder.BuildShell(pathVariable: string.Empty);
        Assert.EndsWith("powershell.exe", winPsPlan.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["-NoLogo", "-NoExit", "-Command", TerminalCommandBuilder.ShellUtf8InitCommand], winPsPlan.Arguments);

        var vietFile = Path.Combine(env.Repo.Path, "v.txt");
        await File.WriteAllTextAsync(
            vietFile,
            VietnameseSamples.TerminalVietnameseFull,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            TestContext.Current.CancellationToken);

        var escapedVietFile = vietFile.Replace("'", "''", StringComparison.Ordinal);
        var ps51CheckCommand =
            winPsPlan.Arguments[^1]
            + $"; [Console]::WriteLine('PS51_OK:' + [IO.File]::ReadAllText('{escapedVietFile}', [Text.UTF8Encoding]::new($false)))"
            + "; [Console]::WriteLine('PS51_CP=' + [Console]::OutputEncoding.CodePage + '|OUT=' + $OutputEncoding.CodePage + '|PYUTF8=' + $env:PYTHONUTF8)";

        var psi = new System.Diagnostics.ProcessStartInfo(winPsPlan.ExecutablePath)
        {
            WorkingDirectory = env.Repo.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-InputFormat");
        psi.ArgumentList.Add("None");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(ps51CheckCommand);
        psi.Environment.Clear();
        foreach (var (k, v) in ChildEnvironment.Build(winPsPlan.Environment))
        {
            psi.Environment[k] = v;
        }

        // Pin PSModulePath to built-in System32 modules so Windows Server CI never stalls scanning Program Files modules (e.g. Az.*).
        psi.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules");

        using var ps51Proc = System.Diagnostics.Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start Windows PowerShell 5.1.");
        ps51Proc.StandardInput.Close();
        var stdoutTask = ps51Proc.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderrTask = ps51Proc.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            await ps51Proc.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(WaitLimit);
        }
        catch (TimeoutException)
        {
            ps51Proc.Kill(entireProcessTree: true);
            var partialOut = await stdoutTask;
            var partialErr = await stderrTask;
            Assert.Fail($"Windows PowerShell 5.1 timed out after {WaitLimit}. Stdout=[{partialOut}] Stderr=[{partialErr}]");
            return;
        }
        var ps51Output = await stdoutTask;
        var ps51Error = await stderrTask;

        Assert.True(ps51Proc.ExitCode == 0, $"Windows PowerShell 5.1 exited with {ps51Proc.ExitCode}. Stderr: {ps51Error}");
        Assert.Contains($"PS51_OK:{VietnameseSamples.TerminalVietnameseFull}", ps51Output, StringComparison.Ordinal);
        Assert.Contains("PS51_CP=65001|OUT=65001|PYUTF8=1", ps51Output, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', ps51Output);
    }

    private static async Task<JsonElement> WaitScrollbackContainsAsync(SessionsTests.Env env, string terminalId, string expected)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement last = default;
        while (DateTime.UtcNow < deadline)
        {
            last = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{terminalId}");
            if (last.GetProperty("scrollback").GetString() is { } text && text.Contains(expected, StringComparison.Ordinal))
            {
                return last;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Terminal {terminalId} scrollback never contained '{expected}'. Last: {last.GetRawText()}");
    }

    private static Task WaitConditionAsync(Func<bool> predicate, string what) =>
        WaitConditionAsync(predicate, () => what);

    private static async Task WaitConditionAsync(Func<bool> predicate, Func<string> describe)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for: {describe()}.");
    }

    private static async Task WaitConditionAsync(Func<Task<bool>> predicate, string what)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Timed out waiting for: {what}.");
    }

    [GeneratedRegex(@"CHILD_PID:(\d+)")]
    private static partial Regex ChildPidPattern();

    [GeneratedRegex(@"SHELL_CHILD_PID:(\d+)")]
    private static partial Regex ShellChildPidPattern();

    [GeneratedRegex(@"style-src 'self' 'nonce-([^']+)'")]
    private static partial Regex CspNoncePattern();
}
