using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.AgentSummaries;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Sessions.SessionLogs;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

/// <summary>Phase 2: CLI session-log tailers, redaction, 2s SignalR coalescing, and GET /api/projects/{projectId}/agents.</summary>
public sealed class AgentSummaryTests
{
    /// <summary>A path of macOS has no drive.</summary>
    private static string Drive => OperatingSystem.IsWindows() ? "C-" : "";

    [Fact]
    public void Claude_workspace_slug_encodes_paths_deterministically()
    {
        Assert.Equal(Drive + "-Users-dev-repo", SessionLogLocator.ClaudeWorkspaceSlug(TestOs.Rooted(@"C:\Users\dev\repo")));
        Assert.Equal(Drive + "-Users-dev-repo", SessionLogLocator.ClaudeWorkspaceSlug(TestOs.Rooted(@"C:\Users\dev\repo\")));
        Assert.Equal(Drive + "-Users-dev-repo-worktrees-SHOP-1054", SessionLogLocator.ClaudeWorkspaceSlug(TestOs.Rooted(@"C:\Users\dev\repo.worktrees\SHOP-1054")));
        Assert.Equal(Drive + "-My-Work-my-app-v2", SessionLogLocator.ClaudeWorkspaceSlug(TestOs.Rooted(@"C:\My Work\my_app.v2")));
    }

    [Fact]
    public void Session_log_locator_rejects_traversal_and_never_touches_credentials()
    {
        using var tmp = new TempDir();
        var claudeRoot = Path.Combine(tmp.Path, ".claude", "projects");
        var slugDir = Path.Combine(claudeRoot, SessionLogLocator.ClaudeWorkspaceSlug(TestOs.Rooted(@"C:\work\app")));
        Directory.CreateDirectory(slugDir);
        File.WriteAllText(Path.Combine(tmp.Path, ".claude", ".credentials.json"), "{\"token\":\"secret\"}");
        var sessionFile = Path.Combine(slugDir, "sess-1234.jsonl");
        File.WriteAllText(sessionFile, "{}\n");

        Assert.Equal(sessionFile, SessionLogLocator.FindClaudeSessionLog(TestOs.Rooted(@"C:\work\app"), "sess-1234", claudeRoot));
        Assert.Null(SessionLogLocator.FindClaudeSessionLog(TestOs.Rooted(@"C:\work\app"), "../.credentials", claudeRoot));
        Assert.Null(SessionLogLocator.FindClaudeSessionLog(TestOs.Rooted(@"C:\work\app"), @"..\..\.credentials", claudeRoot));
        Assert.Null(SessionLogLocator.FindClaudeSessionLog(TestOs.Rooted(@"C:\work\app"), ".credentials.json", claudeRoot));
    }

    [Fact]
    public async Task Claude_tailer_handles_incremental_writes_redaction_truncation_context_and_needs_user()
    {
        using var tmp = new TempDir();
        var logFile = Path.Combine(tmp.Path, "claude-session.jsonl");
        var redactor = new SecretRedactor();
        redactor.Register("ks_secret_token_987654321");
        var time = new ManualTime(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var reader = new SessionLogReader(redactor, time);

        var tailer = reader.CreateTailer(ProviderKind.ClaudeCode, logFile, permissionMode: "default");
        Assert.Null(await tailer.PollAsync());

        // Write a partial line without trailing newline: tailer must wait and keep byte offset at 0.
        var line1 = JsonSerializer.Serialize(new
        {
            type = "assistant",
            sessionId = "claude-sess-1",
            timestamp = "2026-12-18T10:00:05.000Z",
            effort = "high",
            message = new
            {
                id = "msg_1",
                model = "claude-sonnet-5-6",
                stop_reason = (string?)null,
                content = new object[]
                {
                    new
                    {
                        type = "text",
                        text = "\x1b[32mReading\x1b[0m src/Service.cs with Authorization: Bearer ks_secret_token_987654321 and sk-ant-api03-abcdef1234567890 " + new string('a', 190),
                    },
                },
                usage = new
                {
                    input_tokens = 2000,
                    cache_creation_input_tokens = 40000,
                    cache_read_input_tokens = 100000,
                    output_tokens = 8000,
                },
            },
        });
        await File.WriteAllTextAsync(logFile, line1[..40], Encoding.UTF8);
        Assert.Null(await tailer.PollAsync());
        Assert.Equal(0, tailer.ByteOffset);

        // Complete the line while holding an active writer stream (proves FileShare.ReadWrite | FileShare.Delete never locks the CLI).
        await using (var writerStream = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var rest = Encoding.UTF8.GetBytes(line1[40..] + "\n");
            await writerStream.WriteAsync(rest);
            await writerStream.FlushAsync();

            var snap1 = await tailer.PollAsync();
            Assert.NotNull(snap1);
            Assert.Equal("claude-sess-1", snap1!.CliSessionId);
            Assert.Equal("claude-sonnet-5-6", snap1.Model);
            Assert.Equal("high", snap1.Effort);
            Assert.Equal(15, snap1.ContextPercent); // (2000+40000+100000+8000) / 1000000 = 15%
            Assert.False(snap1.NeedsUser);
            Assert.NotNull(snap1.LastLine);
            Assert.True(snap1.LastLine!.Length <= 160, $"Expected <= 160 chars, got {snap1.LastLine.Length}");
            Assert.DoesNotContain("\x1b", snap1.LastLine, StringComparison.Ordinal);
            Assert.DoesNotContain("ks_secret_token_987654321", snap1.LastLine, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-ant-api03-abcdef1234567890", snap1.LastLine, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", snap1.LastLine, StringComparison.Ordinal);
            Assert.True(tailer.ByteOffset > 0);
        }

        // Poll again with no new bytes -> null (unchanged).
        Assert.Null(await tailer.PollAsync());

        // Append pending Bash tool_use in default mode -> NeedsUser = true ("Approval needed").
        var bashToolLine = JsonSerializer.Serialize(new
        {
            type = "assistant",
            sessionId = "claude-sess-1",
            timestamp = "2026-12-18T10:00:10.000Z",
            message = new
            {
                id = "msg_1",
                model = "claude-sonnet-5-6",
                stop_reason = "tool_use",
                content = new object[]
                {
                    new
                    {
                        type = "tool_use",
                        id = "toolu_1",
                        name = "Bash",
                        input = new
                        {
                            command = "git stash push -m \"test\"",
                        },
                    },
                },
                usage = new
                {
                    input_tokens = 2000,
                    cache_creation_input_tokens = 40000,
                    cache_read_input_tokens = 100000,
                    output_tokens = 8050,
                },
            },
        });
        await File.AppendAllTextAsync(logFile, bashToolLine + "\n", Encoding.UTF8);

        var snap2 = await tailer.PollAsync();
        Assert.NotNull(snap2);
        Assert.True(snap2!.NeedsUser);
        Assert.Equal("Approval needed", snap2.NeedsUserReason);
        Assert.Contains("Wants to run: git stash push", snap2.LastLine, StringComparison.Ordinal);

        // Append progress -> clears NeedsUser while tool executes.
        var progressLine = JsonSerializer.Serialize(new
        {
            type = "progress",
            parentToolUseID = "toolu_1",
            timestamp = "2026-12-18T10:00:12.000Z",
            data = new
            {
                output = "Saved working directory",
            },
        });
        await File.AppendAllTextAsync(logFile, progressLine + "\n", Encoding.UTF8);
        var snap3 = await tailer.PollAsync();
        Assert.NotNull(snap3);
        Assert.False(snap3!.NeedsUser);

        // Append tool_result + AskUserQuestion + cost-state.
        var questionLines = string.Join("\n",
            JsonSerializer.Serialize(new
            {
                type = "user",
                timestamp = "2026-12-18T10:00:13.000Z",
                message = new
                {
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "tool_result",
                            tool_use_id = "toolu_1",
                            content = "ok",
                        },
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "assistant",
                sessionId = "claude-sess-1",
                timestamp = "2026-12-18T10:00:15.000Z",
                message = new
                {
                    id = "msg_2",
                    model = "claude-sonnet-5-6",
                    stop_reason = "tool_use",
                    content = new object[]
                    {
                        new
                        {
                            type = "tool_use",
                            id = "toolu_2",
                            name = "AskUserQuestion",
                            input = new
                            {
                                questions = new object[]
                                {
                                    new
                                    {
                                        question = "Which layer should own the retry?",
                                    },
                                },
                            },
                        },
                    },
                    usage = new
                    {
                        input_tokens = 1000,
                        cache_creation_input_tokens = 0,
                        cache_read_input_tokens = 150000,
                        output_tokens = 500,
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "cost-state",
                sessionId = "claude-sess-1",
                totalCostUSD = 0.145m,
            }));
        await File.AppendAllTextAsync(logFile, questionLines + "\n", Encoding.UTF8);

        var snap4 = await tailer.PollAsync();
        Assert.NotNull(snap4);
        Assert.True(snap4!.NeedsUser);
        Assert.Equal("Needs your answer", snap4.NeedsUserReason);
        Assert.Equal("Which layer should own the retry?", snap4.LastLine);
    }

    [Fact]
    public async Task Claude_tailer_in_bypass_mode_does_not_flag_shell_tools_as_needs_user()
    {
        using var tmp = new TempDir();
        var logFile = Path.Combine(tmp.Path, "claude-bypass.jsonl");
        var reader = new SessionLogReader(new SecretRedactor(), new ManualTime(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero)));
        var tailer = reader.CreateTailer(ProviderKind.ClaudeCode, logFile, permissionMode: "bypassPermissions");

        var bashLine = JsonSerializer.Serialize(new
        {
            type = "assistant",
            sessionId = "claude-bypass-1",
            timestamp = "2026-12-18T10:00:05.000Z",
            message = new
            {
                id = "msg_b1",
                model = "claude-sonnet-5-6",
                stop_reason = "tool_use",
                content = new object[]
                {
                    new
                    {
                        type = "tool_use",
                        id = "toolu_b1",
                        name = "Bash",
                        input = new
                        {
                            command = "dotnet test",
                        },
                    },
                },
            },
        });
        await File.WriteAllTextAsync(logFile, bashLine + "\n", Encoding.UTF8);

        var snap = await tailer.PollAsync();
        Assert.NotNull(snap);
        Assert.False(snap!.NeedsUser);
        Assert.Equal("Running: dotnet test", snap.LastLine);
    }

    [Fact]
    public void Codex_card_keeps_token_counts_when_a_response_record_follows()
    {
        var parser = new CodexRolloutLogParser(new SecretRedactor());
        parser.FeedLine(JsonSerializer.Serialize(new
        {
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = new
                    {
                        input_tokens = 900,
                        output_tokens = 100,
                        total_tokens = 1000,
                    },
                    last_token_usage = new
                    {
                        input_tokens = 0,
                        output_tokens = 0,
                        total_tokens = 0,
                    },
                },
            },
        }), 1);
        parser.FeedLine(JsonSerializer.Serialize(new
        {
            type = "token_usage_record",
            payload = new
            {
                response_id = "resp_1",
                usage = new
                {
                    input_tokens = 500,
                    output_tokens = 5,
                    total_tokens = 505,
                },
            },
        }), 2);

        Assert.Equal(0, parser.BuildSnapshot(2)?.LatestUsage?.TotalTokens);
    }

    [Fact]
    public async Task Codex_rollout_tailer_extracts_context_percent_approvals_questions_and_deduplicates_usage()
    {
        using var tmp = new TempDir();
        var codexHome = Path.Combine(tmp.Path, "codex-home");
        var dayDir = Path.Combine(codexHome, "sessions", "2026", "12", "18");
        Directory.CreateDirectory(dayDir);
        File.WriteAllText(Path.Combine(codexHome, "auth.json"), "{\"access_token\":\"do-not-touch\"}");

        var rollout = Path.Combine(dayDir, "rollout-2026-12-18T10-00-00-codex-sess-7.jsonl");
        var redactor = new SecretRedactor();
        var time = new ManualTime(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var reader = new SessionLogReader(redactor, time);

        var initial = string.Join("\n",
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:00:01.000Z",
                type = "session_meta",
                payload = new
                {
                    id = "codex-sess-7",
                    cwd = TestOs.Rooted(@"C:\work\proj-a"),
                    context_window = 258400,
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:00:02.000Z",
                type = "turn_context",
                payload = new
                {
                    model = "gpt-6-luna",
                    model_reasoning_effort = "medium",
                    cwd = TestOs.Rooted(@"C:\work\proj-a"),
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:00:03.000Z",
                type = "token_usage_record",
                payload = new
                {
                    response_id = "resp_1",
                    model = "gpt-6-luna",
                    usage = new
                    {
                        input_tokens = 185000,
                        cached_input_tokens = 120000,
                        output_tokens = 1000,
                        total_tokens = 186000,
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:00:04.000Z",
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        total_token_usage = new
                        {
                            input_tokens = 185000,
                            cached_input_tokens = 120000,
                            output_tokens = 1000,
                            total_tokens = 186000,
                        },
                        last_token_usage = new
                        {
                            input_tokens = 185000,
                            cached_input_tokens = 120000,
                            output_tokens = 1000,
                            total_tokens = 186000,
                        },
                        model_context_window = 258400,
                    },
                },
            }),
            // Duplicate token_count event with identical cumulative total_tokens must not double-count.
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:00:05.000Z",
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        total_token_usage = new
                        {
                            input_tokens = 185000,
                            cached_input_tokens = 120000,
                            output_tokens = 1000,
                            total_tokens = 186000,
                        },
                        last_token_usage = new
                        {
                            input_tokens = 185000,
                            cached_input_tokens = 120000,
                            output_tokens = 1000,
                            total_tokens = 186000,
                        },
                        model_context_window = 258400,
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:00:06.000Z",
                type = "event_msg",
                payload = new
                {
                    type = "exec_approval_request",
                    command = new[] { "git", "stash", "push", "sk-proj-1234567890abcdefghijklmnop" },
                },
            }));
        await File.WriteAllTextAsync(rollout, initial + "\n", Encoding.UTF8);

        var discovered = SessionLogLocator.FindCodexRolloutLog(codexHome, cliSessionId: null, workspacePath: TestOs.Rooted(@"C:\work\proj-a"));
        Assert.Equal(rollout, discovered);

        var tailer = reader.CreateTailer(ProviderKind.Codex, rollout);
        var snap1 = await tailer.PollAsync();
        Assert.NotNull(snap1);
        Assert.Equal("codex-sess-7", snap1!.CliSessionId);
        Assert.Equal("gpt-6-luna", snap1.Model);
        Assert.Equal("medium", snap1.Effort);
        Assert.Equal(72, snap1.ContextPercent); // 186000 / 258400 = 71.98% -> 72%
        Assert.True(snap1.NeedsUser);
        Assert.Equal("Approval needed", snap1.NeedsUserReason);
        Assert.Contains("Wants to run: git stash push [REDACTED]", snap1.LastLine, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-1234567890", snap1.LastLine, StringComparison.Ordinal);

        // Append user input question and then task_complete.
        var question = JsonSerializer.Serialize(new
        {
            timestamp = "2026-12-18T10:00:08.000Z",
            type = "event_msg",
            payload = new
            {
                type = "request_user_input",
                questions = new object[]
                {
                    new
                    {
                        question = "Which retry backoff should we use?",
                    },
                },
            },
        });
        await File.AppendAllTextAsync(rollout, question + "\n", Encoding.UTF8);
        var snap2 = await tailer.PollAsync();
        Assert.NotNull(snap2);
        Assert.True(snap2!.NeedsUser);
        Assert.Equal("Needs your answer", snap2.NeedsUserReason);
        Assert.Equal("Which retry backoff should we use?", snap2.LastLine);

        var done = JsonSerializer.Serialize(new
        {
            timestamp = "2026-12-18T10:00:12.000Z",
            type = "event_msg",
            payload = new
            {
                type = "task_complete",
                last_agent_message = "Approved. 0 blockers, 2 minor findings answered.",
            },
        });
        await File.AppendAllTextAsync(rollout, done + "\n", Encoding.UTF8);
        var snap3 = await tailer.PollAsync();
        Assert.NotNull(snap3);
        Assert.False(snap3!.NeedsUser);
        Assert.True(snap3.TurnCompleted);
        Assert.Equal("Approved. 0 blockers, 2 minor findings answered.", snap3.LastLine);
    }

    [Fact]
    public void Agent_summary_throttler_caps_emissions_to_once_per_2_seconds_with_trailing_flush()
    {
        var clock = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var emitted = new List<(DateTimeOffset At, AgentSummaryDto Summary)>();
        using var throttler = new AgentSummaryThrottler(TimeSpan.FromSeconds(2), clock, s => emitted.Add((clock.GetUtcNow(), s)));

        AgentSummaryDto Make(string ticketId, string status, string line, bool needsUser = false) =>
            new(ticketId, "proj-1", status, ProviderKind.ClaudeCode, "sonnet", "medium", line, 40, needsUser, needsUser ? "Needs your answer" : null,
                clock.GetUtcNow().ToUnixTimeMilliseconds());

        // Burst 10 updates within 900ms for ticket-1, ending in needs_user.
        throttler.Publish(Make("t1", AgentSummaryStatuses.Running, "Step 1"));
        Assert.Single(emitted);
        Assert.Equal("Step 1", emitted[0].Summary.LastLine);

        for (var i = 2; i <= 9; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            throttler.Publish(Make("t1", AgentSummaryStatuses.Running, $"Step {i}"));
        }

        clock.Advance(TimeSpan.FromMilliseconds(100)); // t = 0.9s
        throttler.Publish(Make("t1", AgentSummaryStatuses.NeedsUser, "Final question?", needsUser: true));

        // Another ticket emits immediately on its own independent 2s bucket.
        throttler.Publish(Make("t2", AgentSummaryStatuses.Running, "Ticket 2 started"));
        Assert.Equal(2, emitted.Count);
        Assert.Equal("t2", emitted[1].Summary.TicketId);

        // Advance to t = 1.9s: ticket 1 still has not emitted a second time.
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(emitted, x => x.Summary.TicketId == "t1");

        // Advance past t = 2.0s: trailing flush fires with the final needsUser state (never dropped).
        clock.Advance(TimeSpan.FromMilliseconds(150));
        var t1Events = emitted.Where(x => x.Summary.TicketId == "t1").ToList();
        Assert.Equal(2, t1Events.Count);
        Assert.Equal(AgentSummaryStatuses.NeedsUser, t1Events[1].Summary.Status);
        Assert.True(t1Events[1].Summary.NeedsUser);
        Assert.Equal("Final question?", t1Events[1].Summary.LastLine);
        Assert.True(t1Events[1].At - t1Events[0].At >= TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Endpoint_and_signalr_emit_terminal_jsonl_summaries_without_raw_terminal_bytes()
    {
        using var tmp = new TempDir();
        var claudeProjectsRoot = Path.Combine(tmp.Path, "claude-projects");
        var codexHome = Path.Combine(tmp.Path, "codex-home");
        var fakeTerminals = new FakeTerminalSource();

        await using var env = await SessionsTests.SetupAsync(tickets: 2, configure: services =>
        {
            services.AddSingleton(new AgentSummaryOptions
            {
                EmitMinInterval = TimeSpan.FromMilliseconds(50),
                TerminalPollInterval = TimeSpan.FromMilliseconds(100),
                ClaudeProjectsRoot = claudeProjectsRoot,
            });
            services.AddSingleton<ITerminalSessionSource>(fakeTerminals);
        });

        var claudeTicket = env.Tickets[0];
        var codexTicket = env.Tickets[1];
        var workspaceA = Path.Combine(tmp.Path, "repo.worktrees", "PROJ-1");
        var workspaceB = Path.Combine(tmp.Path, "repo.worktrees", "PROJ-2");
        Directory.CreateDirectory(workspaceA);
        Directory.CreateDirectory(workspaceB);

        var claudeDir = Path.Combine(claudeProjectsRoot, SessionLogLocator.ClaudeWorkspaceSlug(workspaceA));
        Directory.CreateDirectory(claudeDir);
        var claudeLog = Path.Combine(claudeDir, "cli-claude-1.jsonl");
        await File.WriteAllTextAsync(claudeLog, JsonSerializer.Serialize(new
        {
            type = "assistant",
            sessionId = "cli-claude-1",
            timestamp = "2026-12-18T10:05:00.000Z",
            effort = "high",
            message = new
            {
                id = "m1",
                model = "claude-opus-5-6",
                content = new object[]
                {
                    new
                    {
                        type = "text",
                        text = "Edited DiscountRules.cs (+42 -8). Running dotnet build...",
                    },
                },
                usage = new
                {
                    input_tokens = 10000,
                    cache_creation_input_tokens = 50000,
                    cache_read_input_tokens = 62000,
                    output_tokens = 0,
                },
            },
        }) + "\n", Encoding.UTF8);

        var codexDayDir = Path.Combine(codexHome, "sessions", "2026", "12", "18");
        Directory.CreateDirectory(codexDayDir);
        var codexLog = Path.Combine(codexDayDir, "rollout-2026-12-18T10-05-00-cli-codex-2.jsonl");
        await File.WriteAllTextAsync(codexLog, string.Join("\n",
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:05:00.000Z",
                type = "session_meta",
                payload = new
                {
                    id = "cli-codex-2",
                    cwd = workspaceB,
                    context_window = 200000,
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:05:01.000Z",
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        total_token_usage = new
                        {
                            input_tokens = 155000,
                            output_tokens = 1000,
                            total_tokens = 156000,
                        },
                        last_token_usage = new
                        {
                            input_tokens = 155000,
                            output_tokens = 1000,
                            total_tokens = 156000,
                        },
                        model_context_window = 200000,
                    },
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-12-18T10:05:02.000Z",
                type = "event_msg",
                payload = new
                {
                    type = "request_user_input",
                    question = "Which layer should own the retry?",
                },
            })) + "\n", Encoding.UTF8);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var hub = new HubConnectionBuilder()
            .WithUrl(env.Ctx.F.Origin + "/hubs/app", o =>
            {
                o.Headers["Cookie"] = env.Ctx.Cookie;
                o.Headers["Origin"] = env.Ctx.F.Origin;
            })
            .Build();
        var received = new ConcurrentQueue<JsonElement>();
        var codexArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<JsonElement[]>("events", batch =>
        {
            foreach (var item in batch)
            {
                received.Enqueue(item);
                if (item.GetProperty("type").GetString() == AgentSummaryEventTypes.Changed
                    && item.GetProperty("payload").GetProperty("ticketId").GetString() == codexTicket
                    && item.GetProperty("payload").GetProperty("needsUser").GetBoolean())
                {
                    codexArrived.TrySetResult();
                }
            }
        });
        await hub.StartAsync();
        await hub.InvokeAsync("SubscribeProject", env.ProjectId);

        fakeTerminals.Upsert(new TerminalSessionDescriptor(
            "term-1", env.ProjectId, claudeTicket, "PROJ-1", ProviderKind.ClaudeCode, "claude-opus-5-6", "high",
            "code", IsReadOnly: false, PermissionMode: "acceptEdits", CliSessionId: "cli-claude-1",
            WorkspacePath: workspaceA, CodexHomePath: null, Status: "running", WaitingCode: null, WaitingDetail: null,
            HoldsWorkspaceLease: true, ErrorDetail: null, CreatedAt: nowMs, StartedAt: nowMs, EndedAt: null));
        fakeTerminals.Upsert(new TerminalSessionDescriptor(
            "term-2", env.ProjectId, codexTicket, "PROJ-2", ProviderKind.Codex, "gpt-6.2-sol", "medium",
            "review", IsReadOnly: true, PermissionMode: "readOnly", CliSessionId: "cli-codex-2",
            WorkspacePath: workspaceB, CodexHomePath: codexHome, Status: "running", WaitingCode: null, WaitingDetail: null,
            HoldsWorkspaceLease: false, ErrorDetail: null, CreatedAt: nowMs, StartedAt: nowMs, EndedAt: null));

        var summaryService = env.Ctx.F.App.Services.GetRequiredService<AgentSummaryService>();
        await summaryService.PollTerminalsOnceAsync();

        var agents = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents");
        Assert.Equal(JsonValueKind.Array, agents.ValueKind);
        var list = agents.EnumerateArray().ToList();
        var claudeCard = Assert.Single(list, x => x.GetProperty("ticketId").GetString() == claudeTicket);
        Assert.Equal("running", claudeCard.GetProperty("status").GetString());
        Assert.Equal("claudeCode", claudeCard.GetProperty("provider").GetString());
        Assert.Equal("claude-opus-5-6", claudeCard.GetProperty("model").GetString());
        Assert.Equal("high", claudeCard.GetProperty("effort").GetString());
        Assert.Equal(12, claudeCard.GetProperty("contextPercent").GetInt32());
        Assert.False(claudeCard.GetProperty("needsUser").GetBoolean());
        Assert.Contains("Edited DiscountRules.cs", claudeCard.GetProperty("lastLine").GetString(), StringComparison.Ordinal);

        var codexCard = Assert.Single(list, x => x.GetProperty("ticketId").GetString() == codexTicket);
        Assert.Equal("needs_user", codexCard.GetProperty("status").GetString());
        Assert.Equal("codex", codexCard.GetProperty("provider").GetString());
        Assert.Equal("review", codexCard.GetProperty("activeRole").GetString());
        Assert.Equal(78, codexCard.GetProperty("contextPercent").GetInt32());
        Assert.True(codexCard.GetProperty("needsUser").GetBoolean());
        Assert.Equal("Needs your answer", codexCard.GetProperty("needsUserReason").GetString());
        Assert.Equal("Which layer should own the retry?", codexCard.GetProperty("lastLine").GetString());

        // SignalR project group receives AgentSummaryChanged events (never raw PTY bytes).
        await codexArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var captured = received.ToArray();
        Assert.Contains(captured, e => e.GetProperty("type").GetString() == AgentSummaryEventTypes.Changed
            && e.GetProperty("payload").GetProperty("ticketId").GetString() == codexTicket
            && e.GetProperty("payload").GetProperty("needsUser").GetBoolean());
        Assert.DoesNotContain(captured, e => e.GetProperty("type").GetString() == "terminalOutput");
    }

    [Fact]
    public async Task Structured_session_reports_paused_terminal_when_terminal_holds_workspace_lease()
    {
        await using var env = await SessionsTests.SetupAsync();
        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        var conflict = await leases.TryAcquireAsync(env.Repo.Path, "session", "terminal:term-holder-1", env.Tickets[0]);
        Assert.Null(conflict);

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "codex",
            mode = "write",
            text = "Implement fix while terminal is open",
        });
        Assert.Equal("queued", started.GetProperty("status").GetString());
        Assert.Equal(SessionQueueCodes.WorkspaceBusy, started.GetProperty("statusCode").GetString());

        var agents = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents");
        var card = Assert.Single(agents.EnumerateArray(), x => x.GetProperty("ticketId").GetString() == env.Tickets[0]);
        Assert.Equal(AgentSummaryStatuses.PausedTerminal, card.GetProperty("status").GetString());
        Assert.True(card.GetProperty("isTerminalPaused").GetBoolean());

        await leases.ReleaseAsync("terminal:term-holder-1");
    }

    [Fact]
    public async Task Structured_session_populates_agents_endpoint_with_summary_and_context_percent()
    {
        await using var env = await SessionsTests.SetupAsync();
        var events = JsonElement.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "codex-0.175.0.json")));
        WorkflowTests.Script(env.Codex, new
        {
            events,
        });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "codex",
            mode = "ask",
            effort = "high",
            text = "Inspect structured summary parity",
        });
        var sessionId = started.GetProperty("id").GetString()!;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            if (detail.GetProperty("session").GetProperty("status").GetString() is "idle" or "completed" or "failed")
            {
                break;
            }

            await Task.Delay(100);
        }

        var agents = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents");
        var card = Assert.Single(agents.EnumerateArray(), x => x.GetProperty("ticketId").GetString() == env.Tickets[0]);
        Assert.Equal("codex", card.GetProperty("provider").GetString());
        Assert.Equal("high", card.GetProperty("effort").GetString());
        Assert.Equal("session", card.GetProperty("source").GetString());
        Assert.Equal(new string('x', 39), card.GetProperty("lastLine").GetString());
        Assert.Equal(10, card.GetProperty("contextPercent").GetInt32()); // 28289 / 272000 = 10.4% -> 10%
        Assert.False(card.GetProperty("needsUser").GetBoolean());
    }

    [Fact]
    public async Task Structured_session_surfaces_approval_needs_user_and_clears_after_resolution()
    {
        await using var env = await SessionsTests.SetupAsync();
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "write",
            approvalMode = "ask",
            text = "Run it [approval:make deploy]",
        });
        var sessionId = started.GetProperty("id").GetString()!;

        string? requestId = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            if (detail.GetProperty("session").GetProperty("status").GetString() == "awaitingApproval")
            {
                requestId = detail.GetProperty("events").EnumerateArray()
                    .First(e => e.GetProperty("type").GetString() == "approvalRequested")
                    .GetProperty("data").GetProperty("requestId").GetString();
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(requestId);
        var before = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents");
        var pendingCard = Assert.Single(before.EnumerateArray(), x => x.GetProperty("ticketId").GetString() == env.Tickets[0]);
        Assert.Equal(AgentSummaryStatuses.NeedsUser, pendingCard.GetProperty("status").GetString());
        Assert.True(pendingCard.GetProperty("needsUser").GetBoolean());
        Assert.Equal("Approval needed", pendingCard.GetProperty("needsUserReason").GetString());
        Assert.Contains("make deploy", pendingCard.GetProperty("lastLine").GetString(), StringComparison.Ordinal);

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/approvals/{requestId}", new
        {
            decision = "allow",
            scope = "once",
        });

        while (DateTime.UtcNow < deadline)
        {
            var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            if (detail.GetProperty("session").GetProperty("status").GetString() is "idle" or "completed" or "failed")
            {
                break;
            }

            await Task.Delay(100);
        }

        var after = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents");
        var resolvedCard = Assert.Single(after.EnumerateArray(), x => x.GetProperty("ticketId").GetString() == env.Tickets[0]);
        Assert.False(resolvedCard.GetProperty("needsUser").GetBoolean());
    }

    [Theory]
    [InlineData("starting")]
    [InlineData("running")]
    public void Terminal_without_a_transcript_waits_for_input(string status)
    {
        Assert.Equal(AgentSummaryStatuses.Waiting, AgentSummaryService.MapTerminalStatus(status, null, false, false));
    }

    [Fact]
    public async Task Active_running_terminal_takes_precedence_over_stale_failed_structured_session_and_ended_readonly_terminal()
    {
        using var tmp = new TempDir();
        var claudeProjectsRoot = Path.Combine(tmp.Path, "claude-projects");
        var fakeTerminals = new FakeTerminalSource();

        await using var env = await SessionsTests.SetupAsync(configure: services =>
        {
            services.AddSingleton(new AgentSummaryOptions
            {
                EmitMinInterval = TimeSpan.FromMilliseconds(50),
                TerminalPollInterval = TimeSpan.FromMilliseconds(100),
                ClaudeProjectsRoot = claudeProjectsRoot,
            });
            services.AddSingleton<ITerminalSessionSource>(fakeTerminals);
        });

        // Create a failed structured session on ticket 0 (auth_expired).
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Run [auth-expired]",
        });
        var failedSessionId = started.GetProperty("id").GetString()!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{failedSessionId}");
            if (detail.GetProperty("session").GetProperty("status").GetString() == "failed")
            {
                break;
            }

            await Task.Delay(100);
        }

        // Open an active writable interactive terminal on the same ticket + an ended read-only review terminal.
        var workspace = Path.Combine(tmp.Path, "wt-precedence");
        Directory.CreateDirectory(workspace);
        var slugDir = Path.Combine(claudeProjectsRoot, SessionLogLocator.ClaudeWorkspaceSlug(workspace));
        Directory.CreateDirectory(slugDir);
        await File.WriteAllTextAsync(Path.Combine(slugDir, "term-live-cli.jsonl"), JsonSerializer.Serialize(new
        {
            type = "assistant",
            sessionId = "term-live-cli",
            timestamp = "2026-12-18T11:00:00.000Z",
            message = new
            {
                id = "m_live",
                model = "claude-sonnet-5-6",
                content = new object[]
                {
                    new
                    {
                        type = "text",
                        text = "Editing TerminalManager.cs interactively",
                    },
                },
            },
        }) + "\n", Encoding.UTF8);

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        fakeTerminals.Upsert(new TerminalSessionDescriptor(
            "term-active-rw", env.ProjectId, env.Tickets[0], "PROJ-1", ProviderKind.ClaudeCode, "claude-sonnet-5-6", "high",
            "code", IsReadOnly: false, PermissionMode: "acceptEdits", CliSessionId: "term-live-cli",
            WorkspacePath: workspace, CodexHomePath: null, Status: "running", WaitingCode: null, WaitingDetail: null,
            HoldsWorkspaceLease: true, ErrorDetail: null, CreatedAt: nowMs - 5000, StartedAt: nowMs - 4000, EndedAt: null));

        // Add a newer ended read-only review terminal: active writable terminal must still lead.
        fakeTerminals.Upsert(new TerminalSessionDescriptor(
            "term-ended-ro", env.ProjectId, env.Tickets[0], "PROJ-1", ProviderKind.Codex, "gpt-6.2-sol", "medium",
            "review", IsReadOnly: true, PermissionMode: "readOnly", CliSessionId: null,
            WorkspacePath: workspace, CodexHomePath: null, Status: "exited", WaitingCode: null, WaitingDetail: null,
            HoldsWorkspaceLease: false, ErrorDetail: null, CreatedAt: nowMs - 1000, StartedAt: nowMs - 900, EndedAt: nowMs));

        var summaryService = env.Ctx.F.App.Services.GetRequiredService<AgentSummaryService>();
        await summaryService.PollTerminalsOnceAsync();

        var agents = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/agents");
        var card = Assert.Single(agents.EnumerateArray(), x => x.GetProperty("ticketId").GetString() == env.Tickets[0]);
        Assert.Equal("terminal", card.GetProperty("source").GetString());
        Assert.Equal("term-active-rw", card.GetProperty("terminalId").GetString());
        Assert.Equal(AgentSummaryStatuses.Running, card.GetProperty("status").GetString());
        Assert.Contains("Editing TerminalManager.cs interactively", card.GetProperty("lastLine").GetString(), StringComparison.Ordinal);
    }

    private sealed class FakeTerminalSource : ITerminalSessionSource
    {
        private readonly ConcurrentDictionary<string, TerminalSessionDescriptor> _items = new(StringComparer.Ordinal);

        public event Action<TerminalSessionDescriptor>? Changed;

        public void Upsert(TerminalSessionDescriptor descriptor)
        {
            _items[descriptor.TerminalId] = descriptor;
            Changed?.Invoke(descriptor);
        }

        public IReadOnlyList<TerminalSessionDescriptor> ListAll(bool includeEnded = true) =>
            [.. _items.Values.Where(d => includeEnded || d.Status is "queued" or "starting" or "running")];

        public IReadOnlyList<TerminalSessionDescriptor> ListForProject(string projectId, bool includeEnded = true) =>
            [.. ListAll(includeEnded).Where(d => string.Equals(d.ProjectId, projectId, StringComparison.Ordinal))];
    }

    /// <summary>Deterministic <see cref="TimeProvider"/> supporting <see cref="CreateTimer"/> so throttling tests run instantaneously.</summary>
    private sealed class ControllableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            DateTimeOffset target;
            lock (_gate)
            {
                target = _now + by;
            }

            while (true)
            {
                FakeTimer? next = null;
                lock (_gate)
                {
                    foreach (var timer in _timers)
                    {
                        if (!timer.Disposed && timer.DueAt is { } due && due <= target)
                        {
                            if (next is null || due < next.DueAt!.Value)
                            {
                                next = timer;
                            }
                        }
                    }

                    if (next is null)
                    {
                        _now = target;
                        return;
                    }

                    _now = next.DueAt!.Value;
                    next.ClearDue();
                }

                next.Fire();
            }
        }

        private sealed class FakeTimer(ControllableTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; private set; }
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public void ClearDue() => DueAt = null;

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._gate)
                {
                    Disposed = true;
                    DueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
