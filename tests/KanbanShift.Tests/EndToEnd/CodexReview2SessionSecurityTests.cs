using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Agents;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Round 2 Batch B session, approval, shell policy, redaction, and process findings.</summary>
public sealed class CodexReview2SessionSecurityTests
{
    private const string Workspace = @"C:\ks\wt\p1\PROJ-1";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private static string SessionStatusOf(JsonElement detail) => detail.GetProperty("session").GetProperty("status").GetString()!;

    private static IEnumerable<JsonElement> SessionEvents(JsonElement detail, string type) =>
        detail.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString() == type);

    private static IEnumerable<JsonElement> SessionMessages(JsonElement detail, string role) =>
        detail.GetProperty("messages").EnumerateArray().Where(m => m.GetProperty("role").GetString() == role);

    private static Task<JsonElement> StartSessionAsync(SessionsTests.Env env, string provider, string text, string mode = "write",
        string? approvalMode = null, int ticket = 0) =>
        env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[ticket]}/sessions", new
        {
            provider,
            mode,
            approvalMode,
            text,
        });

    private static async Task<JsonElement> WaitSessionAsync(SessionsTests.Env env, string sessionId, Func<JsonElement, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement detail = default;
        while (DateTime.UtcNow < deadline)
        {
            detail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");
            if (done(detail))
            {
                return detail;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Timed out waiting for {what}. Last: {detail}");
    }

    [Fact]
    public async Task R2_25_Undefined_approval_enum_integers_are_rejected_and_never_allow_or_persist_rules()
    {
        await using var env = await SessionsTests.SetupAsync();
        var id = (await StartSessionAsync(env, "claudeCode", "Deploy [approval:make deploy]", mode: "write"))
            .GetProperty("id").GetString()!;

        var detail = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "awaitingApproval", "awaitingApproval");
        var reqId = Assert.Single(SessionEvents(detail, "approvalRequested"))
            .GetProperty("data").GetProperty("requestId").GetString()!;

        // HTTP endpoint rejects integer enum values (allowIntegerValues: false).
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(reqId)}", new
        {
            decision = 999,
            scope = 999,
        }, HttpStatusCode.BadRequest);

        // Direct facade calls also fail closed on undefined enum values.
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();
        var badDecision = await Assert.ThrowsAsync<SessionException>(() =>
            sessions.ResolveApprovalAsync(id, reqId, (ApprovalDecision)999, (ApprovalScope)999));
        Assert.Equal("invalid_decision", badDecision.Code);

        var badScope = await Assert.ThrowsAsync<SessionException>(() =>
            sessions.ResolveApprovalAsync(id, reqId, ApprovalDecision.Allow, (ApprovalScope)999));
        Assert.Equal("invalid_scope", badScope.Code);

        // No permission rule was persisted and the approval remains pending for legitimate resolution.
        var rules = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/permission-rules");
        Assert.Empty(rules.GetProperty("rules").EnumerateArray());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(reqId)}", new
        {
            decision = "deny",
        });
        detail = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "idle after deny");
        Assert.Contains(SessionMessages(detail, "assistant"), m => m.GetProperty("content").GetString()!.Contains("denied make deploy", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ls\ngit push")]
    [InlineData("ls\r\ngit push origin main")]
    [InlineData("git status\ngit commit -m x")]
    [InlineData("bash -lc \"ls\ngit push\"")]
    [InlineData("bash -lc 'ls'\ngit push")]
    [InlineData("echo ok && bash -lc \"ls\ngit push\"")]
    [InlineData("powershell -Command \"git status\ngit reset --hard HEAD~1\"")]
    public void R2_26_Multiline_and_nested_shell_commands_preserve_boundaries_and_are_denied_in_all_modes(string command)
    {
        foreach (var mode in new[] { ApprovalMode.ReadOnly, ApprovalMode.Ask, ApprovalMode.AutoEdits, ApprovalMode.FullAccess })
        {
            var decision = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], mode));
            Assert.Equal(PolicyVerdict.Deny, decision.Verdict);
        }
    }

    [Fact]
    public void R2_26_Unwrap_preserves_multiline_separators_for_non_wrapper_commands()
    {
        Assert.Equal("ls\ngit push", ShellCommand.Unwrap("ls\ngit push"));
        Assert.Equal(["ls", "git push"], ShellCommand.Segments(ShellCommand.Unwrap("ls\ngit push")));
        Assert.Equal(["ls", "git push"], ShellCommand.Segments(ShellCommand.Unwrap("bash -lc \"ls\ngit push\"")));
    }

    [Theory]
    [InlineData("./ls")]
    [InlineData(".\\git.exe status")]
    [InlineData(@"C:\evil\ls.exe")]
    [InlineData("GIT_PAGER=calc git log")]
    [InlineData("git -c core.pager=calc status")]
    [InlineData("git --config-env=core.pager=P status")]
    [InlineData("git --exec-path=/tmp status")]
    [InlineData("git --git-dir=/tmp status")]
    [InlineData("git --work-tree=/tmp status")]
    [InlineData("git -C ../other status")]
    [InlineData("git grep -O calc foo")]
    [InlineData("rg --pre foo bar")]
    [InlineData("rg --pre=foo bar")]
    [InlineData("sed -i s/a/b/ file.txt")]
    [InlineData("sort -o out.txt in.txt")]
    [InlineData("sort --output=out.txt in.txt")]
    [InlineData("sort --compress-program=calc in.txt")]
    [InlineData("find . -fprintf out.txt %p")]
    [InlineData("find . -fls out.txt")]
    [InlineData("find . -fprint0 out.txt")]
    [InlineData("uniq in.txt out.txt")]
    [InlineData("Where-Object { Remove-Item x }")]
    public void R2_27_Path_qualified_executables_and_mutating_flags_are_never_auto_allowed_as_read_only(string command)
    {
        var ask = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], ApprovalMode.Ask));
        Assert.NotEqual(PolicyVerdict.Allow, ask.Verdict);

        var readOnly = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], ApprovalMode.ReadOnly));
        Assert.Equal(PolicyVerdict.Deny, readOnly.Verdict);
    }

    [Fact]
    public async Task R2_05_Queued_write_session_fails_with_branch_changed_without_spawning_when_branch_switches_before_launch()
    {
        await using var env = await SessionsTests.SetupAsync();
        var defaultBranch = (await env.Repo.GitAsync("rev-parse", "--abbrev-ref", "HEAD")).Trim();
        await env.Repo.GitAsync("checkout", "-b", "feat-a");

        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        var sessions = env.Ctx.F.App.Services.GetRequiredService<ISessions>();

        var spawnsBefore = env.Claude.Log().Count;

        // Hold the workspace writer lease so the write session stays queued until we switch branches.
        Assert.Null(await leases.TryAcquireAsync(env.Repo.Path, "verification", "lease-holder-1", null));
        try
        {
            var queued = await sessions.StartAsync(new StartSessionRequest(env.Tickets[0], ProviderKind.ClaudeCode, AgentMode.Write, "Edit app")
            {
                WorkspacePath = env.Repo.Path,
                ExpectedBranch = "feat-a",
            });
            Assert.Equal(SessionStatus.Queued, queued.Status);

            // Switch the checkout to another branch while the write session is queued.
            await env.Repo.GitAsync("checkout", defaultBranch);
            await leases.ReleaseAsync("lease-holder-1");

            var failed = await WaitSessionAsync(env, queued.Id, d => SessionStatusOf(d) == "failed", "failed with branch_changed");
            Assert.Equal("branch_changed", failed.GetProperty("session").GetProperty("statusCode").GetString());
            Assert.Equal(spawnsBefore, env.Claude.Log().Count);
            Assert.Null(await leases.HolderAsync(env.Repo.Path));
        }
        finally
        {
            await leases.ReleaseAsync("lease-holder-1");
        }
    }

    [Fact]
    public async Task R2_05_Migration_0028_adds_expected_branch_and_preserves_existing_sessions()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var before28 = all.Where(m => m.Version < 28).ToList();

        Assert.Equal(27, (await runner.MigrateAsync(before28)).Count);
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, mode, approval_mode, workspace_path, status, last_seq, created_at, queued_at)
            VALUES ('s-existing', 'p1', 't1', 'claudeCode', 'write', 'ask', 'C:\repo', 'completed', 1, 100, 100)
            """, transaction: tx));

        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(28, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await using var r = await t.Db.OpenReadAsync();
        var cols = (await r.QueryAsync<string>("SELECT name FROM pragma_table_info('agent_sessions')")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("expected_branch", cols);
        Assert.Null(await r.ExecuteScalarAsync<string?>("SELECT expected_branch FROM agent_sessions WHERE id = 's-existing'"));
    }

    [Fact]
    public async Task R2_08_Unresponsive_codex_startup_times_out_as_AgentStartException()
    {
        await using var env = await SessionsTests.SetupAsync();
        env.Codex.SetState(new
        {
            loggedIn = true,
            hangMethod = "windowsSandbox/readiness",
        });

        var launcher = env.Ctx.F.App.Services.GetRequiredService<ProcessLauncher>();
        var codexHome = Path.Combine(env.Repo.Path, ".codex-home-r208");
        Directory.CreateDirectory(codexHome);
        var profile = new ResolvedProfile(ProviderKind.Codex, env.Codex.Exe, "p1", ProfileAuthMode.Subscription, null, "gpt-6.2-sol", codexHome);
        var spec = new AgentSessionSpec("s-r208", env.Repo.Path, AgentMode.Write, profile, "gpt-6.2-sol", null, null, null, null, null, ApprovalMode.Ask);

        var ex = await Assert.ThrowsAsync<AgentStartException>(() =>
            CodexAgent.StartAsync(launcher, spec, codexHome, NullLogger.Instance, CancellationToken.None, TimeSpan.FromMilliseconds(350)));
        Assert.Equal("start_timeout", ex.Code);
    }

    [Fact]
    public async Task R2_08_SessionManager_startup_timeout_fails_session_and_releases_slot_lease_and_mcp_grant()
    {
        string? capturedMcpToken = null;
        var throwOnce = 1;
        await using var env = await SessionsTests.SetupAsync(
            options: new SessionOptions
            {
                MaxConcurrent = 1,
                MaxPerSubscriptionProvider = 1,
            },
            tickets: 2,
            configure: services =>
            {
                var existing = services.Last(d => d.ServiceType == typeof(IAgentLauncher));
                services.Remove(existing);
                services.AddSingleton<AgentLauncher>();
                services.AddSingleton<IAgentLauncher>(sp => new TimeoutOnceLauncher(
                    sp.GetRequiredService<AgentLauncher>(),
                    () => Interlocked.Exchange(ref throwOnce, 0) == 1,
                    token => capturedMcpToken = token));
            });

        var firstId = (await StartSessionAsync(env, "codex", "Trigger startup timeout", mode: "write"))
            .GetProperty("id").GetString()!;
        var failed = await WaitSessionAsync(env, firstId, d => SessionStatusOf(d) == "failed", "failed after startup timeout");
        Assert.Equal("start_timeout", failed.GetProperty("session").GetProperty("statusCode").GetString());

        var leases = env.Ctx.F.App.Services.GetRequiredService<IWorkspaceLeases>();
        Assert.Null(await leases.HolderAsync(env.Repo.Path));

        var tokens = env.Ctx.F.App.Services.GetRequiredService<AgentTokens>();
        Assert.NotNull(capturedMcpToken);
        Assert.Null(tokens.Validate(capturedMcpToken));

        var secondId = (await StartSessionAsync(env, "codex", "Run after timeout cleanup", mode: "write", ticket: 1))
            .GetProperty("id").GetString()!;
        var second = await WaitSessionAsync(env, secondId, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "second session starts cleanly");
        Assert.Equal("idle", SessionStatusOf(second));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{secondId}/stop");
    }

    private sealed class TimeoutOnceLauncher(IAgentLauncher inner, Func<bool> shouldTimeout, Action<string?> onMcpToken) : IAgentLauncher
    {
        public AgentCapabilities CapabilitiesOf(ProviderKind kind) => inner.CapabilitiesOf(kind);

        public Task<IAgentSession> StartAsync(AgentSessionSpec spec, CancellationToken ct = default)
        {
            if (shouldTimeout())
            {
                onMcpToken(spec.McpToken);
                throw new TimeoutException("Simulated unresponsive codex app-server startup.");
            }

            return inner.StartAsync(spec, ct);
        }
    }

    [Fact]
    public async Task R2_09_Resumed_codex_session_persists_and_resolves_new_approval_with_reused_rpc_id()
    {
        await using var env = await SessionsTests.SetupAsync();
        var id = (await StartSessionAsync(env, "codex", "First [approval:make first]", mode: "write"))
            .GetProperty("id").GetString()!;

        var firstWaiting = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "awaitingApproval", "first codex approval");
        var req1 = Assert.Single(SessionEvents(firstWaiting, "approvalRequested"))
            .GetProperty("data").GetProperty("requestId").GetString()!;

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(req1)}", new
        {
            decision = "allow",
        });
        await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "idle after first codex approval");

        // Stop the Codex process so the next message spawns a fresh process whose RPC request counter restarts at 0.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop");
        await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "cancelled", "stopped before resume");

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
        {
            text = "Second [approval:make second]",
            delivery = "queue",
        });
        var secondWaiting = await WaitSessionAsync(env, id,
            d => SessionStatusOf(d) == "awaitingApproval" && SessionEvents(d, "approvalRequested").Count() == 2,
            "second codex approval after resume");
        var req2 = SessionEvents(secondWaiting, "approvalRequested").Last()
            .GetProperty("data").GetProperty("requestId").GetString()!;
        Assert.NotEqual(req1, req2);

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(req2)}", new
        {
            decision = "allow",
        });
        var resumedDone = await WaitSessionAsync(env, id,
            d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(m => m.GetProperty("content").GetString()!.Contains("ran make second", StringComparison.Ordinal)),
            "second codex approval completed");
        Assert.Equal("idle", SessionStatusOf(resumedDone));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop");
    }

    [Fact]
    public async Task R2_10_Overlong_remember_validation_leaves_approval_pending_for_retry()
    {
        await using var env = await SessionsTests.SetupAsync();
        var longArg = new string('a', 520);
        var id = (await StartSessionAsync(env, "claudeCode", $"Run [approval:make {longArg}]", mode: "write"))
            .GetProperty("id").GetString()!;

        var waiting = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "awaitingApproval", "awaitingApproval for long command");
        var data = Assert.Single(SessionEvents(waiting, "approvalRequested")).GetProperty("data");
        var reqId = data.GetProperty("requestId").GetString()!;
        Assert.False(data.GetProperty("canRemember").GetBoolean());

        // Attempting to remember a >500-char rule fails with 400 and MUST NOT consume the approval.
        var bad = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(reqId)}", new
        {
            decision = "allow",
            scope = "project",
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_rule", bad.GetProperty("code").GetString());

        var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
        await using (var c = await db.OpenReadAsync())
        {
            var status = await c.ExecuteScalarAsync<string>(
                "SELECT status FROM approval_requests WHERE session_id = @id AND request_id = @reqId", new { id, reqId });
            Assert.Equal("pending", status);
        }

        // Retrying with Once succeeds and lets the CLI finish its turn cleanly.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/approvals/{Uri.EscapeDataString(reqId)}", new
        {
            decision = "allow",
            scope = "once",
        });
        var done = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "idle after retry with Once");
        Assert.Contains(SessionMessages(done, "assistant"), m => m.GetProperty("content").GetString()!.Contains("ran make ", StringComparison.Ordinal));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop");
    }

    [Fact]
    public async Task R2_11_Failed_approval_mode_switch_with_queued_followup_blocks_workflow_instead_of_advancing_to_testing()
    {
        await using var env = await SessionsTests.SetupAsync(description: WorkflowTests.WithAc);
        env.Claude.SetState(new
        {
            loggedIn = true,
            rejectPermissionMode = true,
        });

        WorkflowTests.Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", structured = WorkflowTests.Plan },
            new { match = "Current step: PlanReview.", structured = WorkflowTests.Review("approved", ("AC-1", "met"), ("AC-2", "met")) },
            new
            {
                match = "Current step: Implement.",
                delayMs = 3000,
                text = "Turn 1 finished.",
                structured = new { summary = "Turn 1 done.", filesChanged = Array.Empty<string>() },
            });

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/start", new
        {
            workspaceMode = "worktree",
            reuseExisting = false,
            codeProvider = "claudeCode",
            reviewProvider = "claudeCode",
        });
        await WorkflowTests.MoveToPlanAfterExplainAsync(env);
        await WorkflowTests.WaitAsync(env, "planReview/awaitingUser");
        await WorkflowTests.ApprovePlanAsync(env);

        string? implementSessionId = null;
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            var list = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions")).EnumerateArray().ToList();
            var impl = list.FirstOrDefault(s => s.GetProperty("mode").GetString() == "write" && s.GetProperty("status").GetString() == "running");
            if (impl.ValueKind == JsonValueKind.Object)
            {
                implementSessionId = impl.GetProperty("id").GetString()!;
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(implementSessionId);

        // Request an approval mode change (which FakeClaude rejects) and queue a follow-up while Implement is running.
        await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{implementSessionId}/approval-mode", new
        {
            approvalMode = "autoEdits",
        });
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{implementSessionId}/messages", new
        {
            text = "Important queued follow-up instruction",
            delivery = "queue",
        });

        // Workflow MUST block on Implement instead of publishing turn 1 success and advancing to Testing.
        var blocked = await WorkflowTests.WaitAsync(env, "implement/blocked");
        Assert.Equal("implement", blocked.GetProperty("column").GetString());
        Assert.Equal("blocked", blocked.GetProperty("substate").GetString());
        Assert.Contains("approval mode", blocked.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);

        var sessionDetail = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{implementSessionId}");
        var userMsgs = SessionMessages(sessionDetail, "user").ToList();
        Assert.Equal(2, userMsgs.Count);
        Assert.Equal("queued", userMsgs[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task R2_12_ListForTicket_orders_active_resumed_session_before_newer_completed_session()
    {
        await using var env = await SessionsTests.SetupAsync();

        var s1 = (await StartSessionAsync(env, "claudeCode", "Initial work", mode: "write"))
            .GetProperty("id").GetString()!;
        await WaitSessionAsync(env, s1, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "s1 idle");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{s1}/stop");
        await WaitSessionAsync(env, s1, d => SessionStatusOf(d) == "cancelled", "s1 stopped");

        // HostFixture freezes ManualTime; advance the clock so s2 is deterministically newer than s1.
        env.Ctx.F.Time.Advance(TimeSpan.FromSeconds(5));

        var s2 = (await StartSessionAsync(env, "claudeCode", "Newer review", mode: "ask"))
            .GetProperty("id").GetString()!;
        await WaitSessionAsync(env, s2, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "s2 idle");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{s2}/stop");
        await WaitSessionAsync(env, s2, d => SessionStatusOf(d) == "cancelled", "s2 stopped");

        var beforeResume = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions")).EnumerateArray().ToList();
        Assert.Equal([s2, s1], beforeResume.Select(s => s.GetProperty("id").GetString()!));

        // Resume older session s1: it becomes active with newer activity time and must appear at index 0.
        env.Ctx.F.Time.Advance(TimeSpan.FromSeconds(5));
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{s1}/messages", new
        {
            text = "Resume s1 after newer session finished",
            delivery = "queue",
        });
        await WaitSessionAsync(env, s1, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Count() >= 2, "s1 resumed idle");

        var whileActive = (await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.Tickets[0]}/sessions")).EnumerateArray().ToList();
        Assert.Equal([s1, s2], whileActive.Select(s => s.GetProperty("id").GetString()!));
        Assert.Equal("idle", whileActive[0].GetProperty("status").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{s1}/stop");
    }

    [Fact]
    public void R2_30_Streaming_and_partial_redaction_mask_incomplete_pem_keys_and_chunk_boundary_footers()
    {
        var redactor = new SecretRedactor();

        // 1. Incomplete PEM key interrupted before -----END must be masked on Redact() and StreamingRedactor.Flush().
        var incomplete = "Key:\n-----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKCAQEAsupersecretpembody";
        var partialRedacted = redactor.Redact(incomplete);
        Assert.DoesNotContain("supersecretpembody", partialRedacted, StringComparison.Ordinal);
        Assert.Equal("Key:\n[REDACTED]", partialRedacted);

        var stream = redactor.CreateStream();
        var emitted = stream.Feed("Key:\n-----BEGIN RSA PRIVATE KEY-----\n") + stream.Feed("MIIEpAIBAAKCAQEAsupersecretpembody");
        Assert.DoesNotContain("supersecretpembody", emitted, StringComparison.Ordinal);
        var flushed = stream.Flush();
        Assert.DoesNotContain("supersecretpembody", flushed, StringComparison.Ordinal);
        Assert.Equal("Key:\n[REDACTED]", emitted + flushed);

        // 2. Complete PEM ending right at a chunk boundary (no trailing whitespace) must not split "-----END PRIVATE KEY-----".
        var stream2 = redactor.CreateStream();
        var chunk1 = stream2.Feed("Before\n-----BEGIN PRIVATE KEY-----\nMIIEsecretbody\n-----END PRIVATE KEY-----");
        var chunk2 = stream2.Feed("\nAfter safe text") + stream2.Flush();
        Assert.DoesNotContain("MIIEsecretbody", chunk1, StringComparison.Ordinal);
        Assert.DoesNotContain("KEY-----", chunk2, StringComparison.Ordinal);
        Assert.Equal("Before\n[REDACTED]\nAfter safe text", chunk1 + chunk2);
    }

    [Fact]
    public async Task R2_31_User_chat_messages_are_redacted_in_sqlite_and_session_detail()
    {
        await using var env = await SessionsTests.SetupAsync();
        var redactor = env.Ctx.F.App.Services.GetRequiredService<SecretRedactor>();
        const string registeredSecret = "custom-registered-secret-value-98765";
        const string anthropicKey = "sk-ant-api03-abcdefghijklmnop123456";
        redactor.RegisterScope("test:r2-31", registeredSecret);
        try
        {
            var id = (await StartSessionAsync(env, "claudeCode", $"Check key {anthropicKey}", mode: "ask"))
                .GetProperty("id").GetString()!;
            await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "assistant").Any(), "initial idle");

            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/messages", new
            {
                text = $"Also check token {registeredSecret}",
                delivery = "queue",
            });
            var detail = await WaitSessionAsync(env, id, d => SessionStatusOf(d) == "idle" && SessionMessages(d, "user").Count() == 2, "follow-up idle");

            var userContents = SessionMessages(detail, "user").Select(m => m.GetProperty("content").GetString()!).ToList();
            Assert.All(userContents, c => Assert.DoesNotContain(anthropicKey, c, StringComparison.Ordinal));
            Assert.All(userContents, c => Assert.DoesNotContain(registeredSecret, c, StringComparison.Ordinal));
            Assert.Contains(userContents, c => c.Contains("[REDACTED]", StringComparison.Ordinal));

            var db = env.Ctx.F.App.Services.GetRequiredService<SqliteDatabase>();
            await using (var c = await db.OpenReadAsync())
            {
                var persisted = (await c.QueryAsync<string>("SELECT content FROM session_messages WHERE session_id = @id AND role = 'user'", new { id })).ToList();
                Assert.Equal(2, persisted.Count);
                Assert.All(persisted, row =>
                {
                    Assert.DoesNotContain(anthropicKey, row, StringComparison.Ordinal);
                    Assert.DoesNotContain(registeredSecret, row, StringComparison.Ordinal);
                    Assert.Contains("[REDACTED]", row, StringComparison.Ordinal);
                });
            }

            await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{id}/stop");
        }
        finally
        {
            redactor.UnregisterScope("test:r2-31");
        }
    }

    [Fact]
    public async Task R2_19_Process_recovery_keeps_row_running_when_termination_times_out_or_fails_and_retries_cleanly()
    {
        await using var t = await TestDb.CreateAsync();
        var registry = new ProcessRegistry(t.Db, TimeProvider.System, NullLogger<ProcessRegistry>.Instance);

        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        try
        {
            var startTicks = ProcessInfo.CreationTimeUtcTicks(child.SafeHandle)!.Value;
            var id = await registry.RegisterAsync("agent", child.Id, startTicks, "cmd", null, null);

            // 1. TimeoutException during termination must leave the DB row 'running' instead of marking 'gone'.
            registry.TerminateOrphanAsync = (_, _) => throw new TimeoutException("Simulated exit timeout.");
            var timeoutDecisions = await registry.RecoverAsync();
            Assert.Equal("kill-timeout", Assert.Single(timeoutDecisions).Decision);
            await using (var c = await t.Db.OpenReadAsync())
            {
                Assert.Equal("running", await c.ExecuteScalarAsync<string>("SELECT status FROM processes WHERE id = @id", new { id }));
            }

            // 2. Win32Exception with matching creation time (process still alive) must also keep row 'running'.
            registry.TerminateOrphanAsync = (_, _) => throw new Win32Exception(5, "Access denied.");
            var failedDecisions = await registry.RecoverAsync();
            Assert.Equal("kill-failed", Assert.Single(failedDecisions).Decision);
            await using (var c = await t.Db.OpenReadAsync())
            {
                Assert.Equal("running", await c.ExecuteScalarAsync<string>("SELECT status FROM processes WHERE id = @id", new { id }));
            }

            // 3. A subsequent recovery pass retries cleanly, kills the orphan, and marks it 'orphan_killed'.
            registry.TerminateOrphanAsync = null;
            var recovered = await registry.RecoverAsync();
            Assert.Equal("killed", Assert.Single(recovered).Decision);
            Assert.True(child.HasExited);
            await using (var c = await t.Db.OpenReadAsync())
            {
                Assert.Equal("orphan_killed", await c.ExecuteScalarAsync<string>("SELECT status FROM processes WHERE id = @id", new { id }));
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public async Task R2_39_Failed_and_disconnected_jira_api_tokens_are_not_retained_in_redactor()
    {
        await using var env = await SessionsTests.SetupAsync();
        var redactor = env.Ctx.F.App.Services.GetRequiredService<SecretRedactor>();

        // 1. Disconnecting the existing API-token connection removes its token from the redactor.
        Assert.Equal("[REDACTED]", redactor.Redact(FakeAtlassianMcp.Token));
        await env.Ctx.JsonAsync(HttpMethod.Delete, "/api/jira/connection", expected: HttpStatusCode.NoContent);
        Assert.Equal(FakeAtlassianMcp.Token, redactor.Redact(FakeAtlassianMcp.Token));

        // 2. A failed API-token connect must unregister both temporary connect and gateway scopes.
        const string badToken = "wrong-ephemeral-jira-token-r2-39";
        await env.Ctx.JsonAsync(HttpMethod.Post, "/api/jira/connection/api-token", new
        {
            email = FakeAtlassianMcp.Email,
            token = badToken,
        }, HttpStatusCode.FailedDependency);
        Assert.Equal(badToken, redactor.Redact(badToken));
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git --no-pager diff --stat")]
    [InlineData("rg -n TODO src")]
    [InlineData("sort -u in.txt")]
    [InlineData("uniq -c in.txt")]
    public void R2_27_Safe_bare_read_only_commands_remain_allowed(string command)
    {
        var readOnly = PermissionPolicy.EvaluateCommand(command, new PolicyContext(Workspace, [], [], ApprovalMode.ReadOnly));
        Assert.Equal(PolicyVerdict.Allow, readOnly.Verdict);
    }
}
