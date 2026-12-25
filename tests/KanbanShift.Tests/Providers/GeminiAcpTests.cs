using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>
/// Gemini CLI ACP integration tests exercising all three approval levels (Ask every time, Auto-approve edits,
/// Full access), Layer 1 + Layer 2 D15/D26 guardrails, live mid-session <c>session/set_mode</c>, and a full
/// Backlog → Done workflow run using Gemini CLI as both code and review provider.
/// </summary>
public sealed class GeminiAcpTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private sealed record Env(Ctx Ctx, GitTestRepo Repo, FakeAgent Gemini, string ProjectId, string TicketId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Ctx.DisposeAsync();
            Gemini.Dispose();
            Repo.Dispose();
        }
    }

    private static async Task<Env> SetupAsync()
    {
        var fake = await FakeAtlassianMcp.StartAsync();
        var f = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new KanbanShift.Modules.IssueTracking.JiraOptions
            {
                Endpoint = fake.Endpoint,
                CallTimeout = TimeSpan.FromSeconds(20),
            });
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
        ctx.Fake.AddIssue("GEM-1", "Gemini ACP write ticket", "As a user I want app.txt updated.\n\n## Acceptance Criteria\n- Update app.txt cleanly.");
        var imported = await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/tickets/import", new
        {
            issueKeys = new[] { "GEM-1" },
        });
        var ticketId = imported[0].GetProperty("ticketId").GetString()!;

        var ready = await ctx.JsonAsync(HttpMethod.Put, "/api/providers/additional/geminiCli/path", new
        {
            path = gemini.Exe,
        });
        Assert.True(ready.GetProperty("capabilities").GetProperty("approvalRequests").GetBoolean());

        return new Env(ctx, repo, gemini, projectId, ticketId);
    }

    private static Task<JsonElement> DetailAsync(Env env, string sessionId) =>
        env.Ctx.JsonAsync(HttpMethod.Get, $"/api/sessions/{sessionId}");

    private static string Status(JsonElement detail) =>
        detail.GetProperty("session").GetProperty("status").GetString()!;

    private static IEnumerable<JsonElement> Events(JsonElement detail, string type) =>
        detail.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString() == type);

    private static IEnumerable<string> Assistant(JsonElement detail) =>
        detail.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "assistant")
            .Select(m => m.GetProperty("content").GetString()!);

    private static async Task<JsonElement> WaitSessionAsync(Env env, string sessionId, Func<JsonElement, bool> done, string what)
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

    private static async Task<JsonElement> WaitWorkflowAsync(Env env, Func<JsonElement, bool> done, string what)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        JsonElement wf = default;
        while (DateTime.UtcNow < deadline)
        {
            wf = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{env.TicketId}/workflow");
            if (done(wf))
            {
                return wf;
            }

            if (WorkflowTests.NeedsPlanApproval(wf))
            {
                await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.TicketId}/workflow/approveImplementation");
            }

            await Task.Delay(120);
        }

        throw new TimeoutException($"Workflow {env.TicketId} never reached: {what}. Last: {wf.GetRawText()}");
    }

    private static IReadOnlyList<JsonObject> FakeEvents(FakeAgent fake)
    {
        var path = Path.Combine(fake.Dir, "fake-events.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        return [.. File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())];
    }

    [Fact]
    public async Task Gemini_acp_ask_every_time_approves_denies_and_blocks_d15_commands()
    {
        await using var env = await SetupAsync();

        // Project approval modes expose all 3 write levels for ACP-ready Gemini CLI with default Ask every time.
        var modes = await env.Ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{env.ProjectId}/approval-modes");
        var geminiRow = modes.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("provider").GetString() == "geminiCli");
        Assert.Equal("ask", geminiRow.GetProperty("approvalMode").GetString());
        Assert.Equal(["ask", "autoEdits", "fullAccess"],
            geminiRow.GetProperty("supportedModes").EnumerateArray().Select(m => m.GetString()).ToArray());

        // 1. Ask every time: file edit asks host -> Deny leaves file untouched.
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.TicketId}/sessions", new
        {
            provider = "geminiCli",
            mode = "write",
            approvalMode = "ask",
            text = "Edit denied file [write:denied.txt]",
        });
        var sessionId = started.GetProperty("id").GetString()!;
        Assert.Equal("ask", started.GetProperty("approvalMode").GetString());

        var waiting = await WaitSessionAsync(env, sessionId, d => Status(d) == "awaitingApproval", "deny file approval");
        var reqId = Events(waiting, "approvalRequested").Last().GetProperty("data").GetProperty("requestId").GetString()!;
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/approvals/{Uri.EscapeDataString(reqId)}", new
        {
            decision = "deny",
        });

        var afterDeny = await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 1, "turn after deny");
        Assert.False(File.Exists(Path.Combine(env.Repo.Path, "denied.txt")));
        Assert.Contains(Assistant(afterDeny), m => m.Contains("denied denied.txt", StringComparison.Ordinal));

        // 2. Ask every time: file edit asks host -> Allow writes file.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text = "Edit allowed file [write:allowed.txt]",
        });
        var waitingAllow = await WaitSessionAsync(env, sessionId, d => Status(d) == "awaitingApproval", "allow file approval");
        var allowReqId = Events(waitingAllow, "approvalRequested").Last().GetProperty("data").GetProperty("requestId").GetString()!;
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/approvals/{Uri.EscapeDataString(allowReqId)}", new
        {
            decision = "allow",
        });

        await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2, "turn after allow");
        Assert.True(File.Exists(Path.Combine(env.Repo.Path, "allowed.txt")));

        // 3. D15 forbidden git command is blocked by Layer 1 without opening an approval prompt.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text = "Try forbidden git [approval:git merge other]",
        });
        var afterForbidden = await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 3, "forbidden turn");
        Assert.Equal(2, Events(afterForbidden, "approvalRequested").Count());
        Assert.Contains(Assistant(afterForbidden), m => m.Contains("denied git merge other", StringComparison.Ordinal));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/stop");
        await WaitSessionAsync(env, sessionId, d => Status(d) == "cancelled", "stopped");
    }

    [Fact]
    public async Task Gemini_acp_auto_edits_full_access_and_live_mode_switch_enforce_guardrails()
    {
        await using var env = await SetupAsync();

        // Full access requires explicit per-project confirmation first.
        var unconfirmed = await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{env.ProjectId}/approval-modes/geminiCli", new
        {
            approvalMode = "fullAccess",
            confirmFullAccess = false,
        }, HttpStatusCode.Conflict);
        Assert.Equal("full_access_confirmation_required", unconfirmed.GetProperty("code").GetString());

        // Start in Auto-approve edits: edits auto-approve, shell commands still prompt host.
        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.TicketId}/sessions", new
        {
            provider = "geminiCli",
            mode = "write",
            approvalMode = "autoEdits",
            text = "Auto edit [write:auto.txt]",
        });
        var sessionId = started.GetProperty("id").GetString()!;
        Assert.Equal("autoEdits", started.GetProperty("approvalMode").GetString());

        var afterAutoEdit = await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 1, "auto edit turn");
        Assert.True(File.Exists(Path.Combine(env.Repo.Path, "auto.txt")));
        Assert.Empty(Events(afterAutoEdit, "approvalRequested"));

        // Shell command in Auto-approve edits still asks host.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text = "Run deploy [approval:make deploy]",
        });
        var waitingCmd = await WaitSessionAsync(env, sessionId, d => Status(d) == "awaitingApproval", "cmd prompt in autoEdits");
        var cmdReqId = Events(waitingCmd, "approvalRequested").Last().GetProperty("data").GetProperty("requestId").GetString()!;
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/approvals/{Uri.EscapeDataString(cmdReqId)}", new
        {
            decision = "allow",
        });
        await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2, "cmd allowed");

        // Switch live to Full access via session/set_mode (with confirmation): commands run without prompts, but git push stays blocked!
        await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{sessionId}/approval-mode", new
        {
            approvalMode = "fullAccess",
            confirmFullAccess = true,
        });
        var setModes = FakeEvents(env.Gemini).Where(e => e["event"]?.GetValue<string>() == "session/set_mode").ToList();
        Assert.Contains(setModes, e => e["payload"]?["modeId"]?.GetValue<string>() == "yolo");

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text = "Run in full access [approval:make deploy]",
        });
        var afterFullCmd = await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 3, "full access cmd");
        Assert.Single(Events(afterFullCmd, "approvalRequested"));
        Assert.DoesNotContain(Assistant(afterFullCmd), m => m.Contains("[MODE_UPDATE]", StringComparison.Ordinal));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text = "Forbidden in full access [approval:git push origin main]",
        });
        var afterFullForbidden = await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 4, "full access forbidden");
        Assert.Contains(Assistant(afterFullForbidden), m => m.Contains("denied git push origin main", StringComparison.Ordinal));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/stop");
        await WaitSessionAsync(env, sessionId, d => Status(d) == "cancelled", "stopped");
    }

    [Fact]
    public async Task Gemini_acp_runs_full_backlog_to_done_workflow_with_fenced_structured_output()
    {
        await using var env = await SetupAsync();

        // Add a user verification command (created approved) for Testing.
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{env.ProjectId}/verification", new
        {
            name = "Check app file",
            command = TestOs.Command("if not exist app.txt exit /b 1"),
            timeoutSeconds = 30,
            required = true,
        });

        // Configure project default approval mode for Gemini CLI to autoEdits so Implement writes cleanly inside the worktree.
        await env.Ctx.JsonAsync(HttpMethod.Put, $"/api/projects/{env.ProjectId}/approval-modes/geminiCli", new
        {
            approvalMode = "autoEdits",
        });

        env.Gemini.SetScenario(new
        {
            responses = new object[]
            {
                new
                {
                    match = "Current step: Explain.",
                    fenced = true,
                    structured = new
                    {
                        summary = "Need to update app.txt cleanly.",
                        acceptanceCriteria = Array.Empty<string>(),
                        questions = Array.Empty<string>(),
                    },
                },
                new
                {
                    match = "Current step: Plan.",
                    fenced = true,
                    structured = new
                    {
                        markdown = "## Plan\n- Write `app.txt`.",
                        acMapping = new[]
                        {
                            new { criterionId = "AC-1", approach = "Write app.txt in the ticket worktree." },
                        },
                        findingResponses = Array.Empty<object>(),
                    },
                },
                new
                {
                    match = "Current step: PlanReview.",
                    fenced = true,
                    structured = new
                    {
                        verdict = "approved",
                        summary = "Plan satisfies AC-1.",
                        findings = Array.Empty<object>(),
                        acceptanceCriteria = new[]
                        {
                            new { criterionId = "AC-1", status = "met", evidence = "Plan updates app.txt." },
                        },
                        previousFindings = Array.Empty<object>(),
                    },
                },
                new
                {
                    match = "Current step: Implement.",
                    fenced = true,
                    writeFiles = new Dictionary<string, string>
                    {
                        ["app.txt"] = "implemented by gemini acp\n",
                    },
                    structured = new
                    {
                        summary = "Updated app.txt.",
                        filesChanged = new[] { "app.txt" },
                    },
                },
                new
                {
                    match = "Current step: CodeReview.",
                    fenced = true,
                    structured = new
                    {
                        verdict = "approved",
                        summary = "Implementation matches AC-1.",
                        findings = Array.Empty<object>(),
                        acceptanceCriteria = new[]
                        {
                            new { criterionId = "AC-1", status = "met", evidence = "app.txt written and verified." },
                        },
                        previousFindings = Array.Empty<object>(),
                    },
                },
            },
        });

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.TicketId}/workflow/start", new
        {
            workspaceMode = "worktree",
            codeProvider = "geminiCli",
            reviewProvider = "geminiCli",
        });
        Assert.Equal("geminiCli", started.GetProperty("codeProvider").GetString());
        Assert.Equal("geminiCli", started.GetProperty("reviewProvider").GetString());

        await WaitWorkflowAsync(env, w => WorkflowTests.State(w) == "explain/idle", "Explain completed");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.TicketId}/workflow/drag", new
        {
            column = "plan",
        });
        var done = await WaitWorkflowAsync(env, w => w.GetProperty("column").GetString() == "done", "workflow done");
        Assert.Equal("done", done.GetProperty("column").GetString());
        Assert.Equal("idle", done.GetProperty("substate").GetString());
        var worktree = done.GetProperty("workspacePath").GetString()!;
        Assert.Equal("implemented by gemini acp\n", await File.ReadAllTextAsync(Path.Combine(worktree, "app.txt")));
    }

    [Fact]
    public async Task Migration_0029_allows_gemini_workflow_providers_and_preserves_existing_rows()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        var before29 = all.Where(m => m.Version < 29).ToList();

        Assert.Equal(28, (await runner.MigrateAsync(before29)).Count);
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, code_provider, review_provider, updated_at)
            VALUES ('t-existing', 'p1', 'implement', 'idle', 'claudeCode', 'codex', 100)
            """, transaction: tx));

        var upgraded = await runner.MigrateAsync(all);
        Assert.Contains(29, upgraded);
        Assert.Empty(await runner.MigrateAsync(all));

        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, code_provider, review_provider, updated_at)
            VALUES ('t-gemini', 'p1', 'explain', 'running', 'geminiCli', 'geminiCli', 200)
            """, transaction: tx));

        await using var r = await t.Db.OpenReadAsync();
        var existing = await r.QuerySingleAsync<(string? Code, string? Review)>(
            "SELECT code_provider, review_provider FROM ticket_workflow WHERE ticket_id = 't-existing'");
        Assert.Equal(("claudeCode", "codex"), existing);

        var gemini = await r.QuerySingleAsync<(string? Code, string? Review)>(
            "SELECT code_provider, review_provider FROM ticket_workflow WHERE ticket_id = 't-gemini'");
        Assert.Equal(("geminiCli", "geminiCli"), gemini);
    }

    [Fact]
    public async Task Gemini_acp_patch_settings_updates_model_and_reloads_session_cleanly_on_next_turn()
    {
        await using var env = await SetupAsync();

        var started = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.TicketId}/sessions", new
        {
            provider = "geminiCli",
            mode = "ask",
            model = "gemini-2.5-pro",
            text = "First gemini turn",
        });
        var sessionId = started.GetProperty("id").GetString()!;
        var firstDetail = await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 1, "first gemini turn");
        var cliSessionId = firstDetail.GetProperty("session").GetProperty("cliSessionId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(cliSessionId));

        // FakeGemini does not implement session/set_model (-32601), so GeminiCliAgent gracefully falls back to session/load reload on next turn.
        var updated = await env.Ctx.JsonAsync(HttpMethod.Patch, $"/api/sessions/{sessionId}/settings", new
        {
            model = "gemini-2.5-flash",
        });
        Assert.Equal("gemini-2.5-flash", updated.GetProperty("model").GetString());

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/sessions/{sessionId}/messages", new
        {
            text = "Second gemini turn after model switch",
        });
        var afterDetail = await WaitSessionAsync(env, sessionId, d => Status(d) == "idle" && Events(d, "turnCompleted").Count() == 2, "second gemini turn");
        Assert.Equal("gemini-2.5-flash", afterDetail.GetProperty("session").GetProperty("model").GetString());
        Assert.Equal(cliSessionId, afterDetail.GetProperty("session").GetProperty("cliSessionId").GetString());
        Assert.Contains(FakeEvents(env.Gemini), e => e["event"]?.GetValue<string>() == "session/load"
                                                     && e["payload"]?["sessionId"]?.GetValue<string>() == cliSessionId);
    }
}
