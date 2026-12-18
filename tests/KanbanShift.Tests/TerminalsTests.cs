using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Processes;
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
            await terminalHub.InvokeAsync("SendTerminalInput", terminalId, "ECHO hello-hub\r");

            await WaitScrollbackContainsAsync(env, terminalId, "ECHOED:hello-rest");
            await WaitScrollbackContainsAsync(env, terminalId, "ECHOED:hello-hub");

            // Resize ConPTY and confirm the child console sees the new dimensions.
            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{terminalId}/resize", new
            {
                cols = 144,
                rows = 42,
            }, HttpStatusCode.NoContent);
            await terminalHub.InvokeAsync("SendTerminalInput", terminalId, "SIZE\r");
            await WaitScrollbackContainsAsync(env, terminalId, "SIZE:144x42");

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
        await using var env = await SessionsTests.SetupAsync();
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();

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
    public async Task Editing_terminal_holds_workspace_lease_pausing_workflow_until_hand_back()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Sign-in form.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: PlanReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new { match = "Current step: Implement.", structured = new { summary = "Implemented.", filesChanged = new[] { "app.txt" } }, writeFiles = new Dictionary<string, string> { ["app.txt"] = "v1" } },
            new { match = "Current step: CodeReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) });

        await WorkflowTests.StartAsync(env);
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

        // Maximum 1 active terminal per ticket.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/terminals", new
        {
            provider = "claudeCode",
            permissionMode = "default",
        }, HttpStatusCode.Conflict);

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
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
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
        var shimPath = Path.Combine(tmp.Path, "claude-shim.cmd");
        await File.WriteAllTextAsync(shimPath, $"@echo off\r\n\"{fakeClaude.Exe}\" %*\r\n", TestContext.Current.CancellationToken);

        var (appName, cmdLine) = ConPtyLauncher.BuildProcessCommand(shimPath, ["--model", "claude-opus-4-6"]);
        Assert.NotNull(appName);
        Assert.EndsWith("cmd.exe", appName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/d /s /c", cmdLine, StringComparison.Ordinal);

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

    [Fact]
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

    private sealed class MapWorkspaceLookup(ConcurrentDictionary<string, string> map) : ITicketWorkspaceLookup
    {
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

    private static async Task WaitConditionAsync(Func<bool> predicate, string what)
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

        throw new TimeoutException($"Timed out waiting for: {what}.");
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

    [GeneratedRegex(@"style-src 'self' 'nonce-([^']+)'")]
    private static partial Regex CspNoncePattern();
}
