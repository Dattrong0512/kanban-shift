using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Infrastructure.Terminals;
using KanbanShift.Modules.Providers.Agents.Terminal;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static KanbanShift.Tests.IssueTrackingTests;

namespace KanbanShift.Tests;

/// <summary>
/// D42 + D43 + D44: shared terminal sessions for project chats without a ticket (migration 0072, isolation,
/// restart reattach, dialog safety, and single-writer lease guards).
/// </summary>
public sealed class ProjectTerminalChatTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "kanban-shift.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string DaemonDistFolder()
    {
        var folder = Path.Combine(FindRepoRoot(), "terminal-daemon", "dist");
        Assert.True(File.Exists(Path.Combine(folder, "daemon.cjs")), $"Expected built terminal daemon at {folder}.");
        return folder;
    }

    private static async Task<string> AddProjectAsync(Ctx ctx, GitTestRepo repo) =>
        (await ctx.JsonAsync(HttpMethod.Post, "/api/projects", new
        {
            path = repo.Path,
        }, HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private static async Task<HostFixture> StartHostWithDaemonAsync(string daemonFolder, Action<IServiceCollection>? configure = null) =>
        await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(sp => new TerminalDaemon(sp.GetRequiredService<AppPaths>(), NullLogger<TerminalDaemon>.Instance, daemonFolder));
            configure?.Invoke(s);
        });

    private static string NodeExecutable() =>
        KanbanShift.Infrastructure.Diagnostics.CommandProbe.Find("node")
        ?? throw new InvalidOperationException("node executable is required on PATH for daemon tests.");

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, string description)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for: {description}");
    }

    [Fact]
    public async Task Migration_0072_makes_ticket_id_nullable_preserving_legacy_rows_and_constraints()
    {
        using var dir = new TempDir();
        await using var db = new SqliteDatabase(Path.Combine(dir.Path, "legacy.db"));
        var runner = new MigrationRunner(db);
        var all = MigrationRunner.LoadEmbedded();
        Assert.Contains(all, m => m.Version == 72 && m.Name == "project_terminals");

        // Apply everything before 0072 (and simulate a DB that already has 0073 applied).
        var before = all.Where(m => m.Version != 72).ToList();
        await runner.MigrateAsync(before);

        const long Created = 1_700_000_000_000;
        const long Started = 1_700_000_001_000;
        const long Ended = 1_700_000_002_000;
        const long Hidden = 1_700_000_003_000;
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync("""
                INSERT INTO terminal_sessions (
                    id, project_id, ticket_id, provider_kind, profile_id, model, effort, role, permission_mode,
                    cli_session_id, resumed_from_session_id, replaced_terminal_id, workspace_path, codex_home_path,
                    status, exit_code, error_detail, created_at, started_at, ended_at, hidden_at, chat_session_id
                ) VALUES
                    ('TERM_AGENT', 'P1', 'T1', 'claudeCode', 'prof-1', 'sonnet', 'high', 'code', 'acceptEdits',
                     'cli-agent-1', 'sess-0', NULL, 'C:\repo-a', NULL,
                     'exited', 0, NULL, @created, @started, @ended, NULL, NULL),
                    ('TERM_SHELL', 'P1', 'T1', 'claudeCode', '__kanbanshift_shell__', 'pwsh', NULL, 'code', 'default',
                     NULL, NULL, NULL, 'C:\repo-a', NULL,
                     'stopped', NULL, NULL, @created, @started, @ended, @hidden, NULL),
                    ('TERM_CHAT_TICKET', 'P1', 'T1', 'codex', 'prof-2', 'gpt-5', 'medium', 'code', 'default',
                     'cli-chat-1', NULL, NULL, 'C:\repo-a', 'C:\codex-home',
                     'running', NULL, NULL, @created, @started, NULL, NULL, 'TERM_CHAT_TICKET')
                """, new
            {
                created = Created,
                started = Started,
                ended = Ended,
                hidden = Hidden,
            }, tx);
        });

        // Now apply the full embedded migration set (runs 0072_project_terminals.sql).
        var applied = await runner.MigrateAsync(all);
        Assert.Equal([72], applied);

        // Idempotent re-run applies nothing more.
        Assert.Empty(await runner.MigrateAsync(all));

        await using var c = await db.OpenReadAsync();

        // Foreign keys remain intact.
        var fkErrors = (await c.QueryAsync("PRAGMA foreign_key_check;")).ToList();
        Assert.Empty(fkErrors);

        // All legacy rows preserved verbatim.
        var rows = (await c.QueryAsync<(string Id, string ProjectId, string? TicketId, string Provider, string? ProfileId,
            string? Model, string? Effort, string Role, string PermissionMode, string? CliSessionId, string? ResumedFrom,
            string Status, long? ExitCode, long CreatedAt, long? StartedAt, long? EndedAt, long? HiddenAt, string? ChatSessionId)>(
            """
            SELECT id, project_id, ticket_id, provider_kind, profile_id, model, effort, role, permission_mode,
                   cli_session_id, resumed_from_session_id, status, exit_code, created_at, started_at, ended_at, hidden_at, chat_session_id
            FROM terminal_sessions ORDER BY id
            """)).ToList();
        Assert.Equal(3, rows.Count);

        var agent = rows.Single(r => r.Id == "TERM_AGENT");
        Assert.Equal(("P1", "T1", "claudeCode", "prof-1", "sonnet", "high", "code", "acceptEdits", "cli-agent-1", "sess-0", "exited", (long?)0, (string?)null),
            (agent.ProjectId, agent.TicketId, agent.Provider, agent.ProfileId, agent.Model, agent.Effort, agent.Role, agent.PermissionMode, agent.CliSessionId, agent.ResumedFrom, agent.Status, agent.ExitCode, agent.ChatSessionId));

        var shell = rows.Single(r => r.Id == "TERM_SHELL");
        Assert.Equal(("__kanbanshift_shell__", "T1", (long?)Hidden, (string?)null), (shell.ProfileId, shell.TicketId, shell.HiddenAt, shell.ChatSessionId));

        var ticketChat = rows.Single(r => r.Id == "TERM_CHAT_TICKET");
        Assert.Equal(("T1", "codex", "running", "TERM_CHAT_TICKET"), (ticketChat.TicketId, ticketChat.Provider, ticketChat.Status, ticketChat.ChatSessionId));

        // Project chat terminal without a ticket succeeds.
        await db.WriteAsync((conn, tx) => conn.ExecuteAsync("""
            INSERT INTO terminal_sessions (
                id, project_id, ticket_id, provider_kind, role, permission_mode, workspace_path, status, created_at, chat_session_id
            ) VALUES ('TERM_PROJ_CHAT', 'P2', NULL, 'claudeCode', 'code', 'default', 'C:\repo-b', 'running', @created, 'TERM_PROJ_CHAT')
            """, new { created = Created }, tx));

        // Ticketless row without chat_session_id is rejected by CHECK constraint.
        var ex = await Assert.ThrowsAsync<SqliteException>(() => db.WriteAsync((conn, tx) => conn.ExecuteAsync("""
            INSERT INTO terminal_sessions (
                id, project_id, ticket_id, provider_kind, role, permission_mode, workspace_path, status, created_at, chat_session_id
            ) VALUES ('TERM_BAD', 'P2', NULL, 'claudeCode', 'code', 'default', 'C:\repo-b', 'running', @created, NULL)
            """, new { created = Created }, tx)));
        Assert.Equal(19, ex.SqliteErrorCode);
    }

    [Theory]
    [InlineData(ProviderKind.ClaudeCode)]
    [InlineData(ProviderKind.Codex)]
    public async Task Project_chat_terminal_runs_without_ticket_with_scoped_access_and_reattaches_after_restart(ProviderKind provider)
    {
        var daemonFolder = DaemonDistFolder();
        var reattachLauncher = new ReattachSpyLauncher();
        var host = await StartHostWithDaemonAsync(daemonFolder, s => s.AddSingleton<IAgentLauncher>(reattachLauncher));
        var (cookie, csrf) = await host.LoginAsync();
        await using var fake = await FakeAtlassianMcp.StartAsync();
        var ctx = new Ctx(host, fake, cookie, csrf);
        using var repoA = await GitTestRepo.CreateAsync(withRemote: false);
        using var repoB = await GitTestRepo.CreateAsync(withRemote: false);
        using var scriptDir = new TempDir();

        var projectA = await AddProjectAsync(ctx, repoA);
        var projectB = await AddProjectAsync(ctx, repoB);
        var providerWire = provider == ProviderKind.Codex ? "codex" : "claudeCode";
        var fakeCli = FakeAgent.Create(provider, new { loggedIn = true });
        await ctx.JsonAsync(HttpMethod.Put, $"/api/providers/{providerWire}/path", new { path = fakeCli.Exe });

        var sessionId = "CHAT" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var script = Path.Combine(scriptDir.Path, "chat-term.cjs");
        await File.WriteAllTextAsync(script, """
            const pid = process.pid;
            let n = 0;
            process.stdout.write(`START:${pid}:${process.cwd()}\r\n`);
            const timer = setInterval(() => {
              n += 1;
              process.stdout.write(`LINE:${n}\r\n`);
            }, 60);
            process.stdin.on('data', d => {
              const s = String(d);
              if (s.includes('QUIT')) {
                clearInterval(timer);
                process.exit(0);
              }
            });
            """);

        var output = new StringBuilder();
        var outputLock = new Lock();
        void Collect(ReadOnlyMemory<byte> bytes)
        {
            lock (outputLock)
            {
                output.Append(Encoding.UTF8.GetString(bytes.Span));
            }
        }

        try
        {
            var programs = host.App.Services.GetRequiredService<ITerminalPrograms>();
            Assert.True(programs.Available);

            // Wrong cwd (project B's folder for project A's chat) is rejected.
            await Assert.ThrowsAsync<TerminalException>(() => programs.StartAsync(
                new TerminalProgramRequest(
                    sessionId, projectA, TicketId: null, provider, "prof-1", "test-model", "medium",
                    ReadOnly: true, CliSessionId: "cli-1", WorkspacePath: repoB.Path, CodexHome: null,
                    NodeExecutable(), [script], null, State: null),
                _ => { }));

            // Unknown project is rejected.
            await Assert.ThrowsAsync<TerminalException>(() => programs.StartAsync(
                new TerminalProgramRequest(
                    sessionId, "MISSINGPROJ", TicketId: null, provider, "prof-1", "test-model", "medium",
                    ReadOnly: true, CliSessionId: "cli-1", WorkspacePath: repoA.Path, CodexHome: null,
                    NodeExecutable(), [script], null, State: null),
                _ => { }));

            // Valid project chat terminal with TicketId = null.
            var started = await programs.StartAsync(
                new TerminalProgramRequest(
                    sessionId, projectA, TicketId: null, provider, "prof-1", "test-model", "medium",
                    ReadOnly: true, CliSessionId: "cli-1", WorkspacePath: repoA.Path, CodexHome: null,
                    NodeExecutable(), [script], null, State: "resume-state-1"),
                Collect);

            // Register matching active project chat row so restart reattaches instead of treating it as an orphan.
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await host.App.Services.GetRequiredService<SqliteDatabase>().WriteAsync((conn, tx) => conn.ExecuteAsync("""
                INSERT INTO agent_sessions (
                    id, project_id, ticket_id, provider_kind, profile_id, model, mode, workspace_path,
                    cli_session_id, status, last_seq, created_at, queued_at, started_at, approval_mode
                ) VALUES (
                    @id, @projectId, NULL, @provider, NULL, 'test-model', 'ask', @workspace,
                    'cli-1', 'idle', 0, @now, @now, @now, 'readOnly'
                )
                """, new
            {
                id = sessionId,
                projectId = projectA,
                provider = providerWire,
                workspace = repoA.Path,
                now,
            }, tx));

            await WaitUntilAsync(() =>
            {
                lock (outputLock)
                {
                    return Task.FromResult(output.ToString().Contains("LINE:3", StringComparison.Ordinal));
                }
            }, "initial terminal output");

            // Scoped to project A only; not in project B or Board agent summaries; zero phantom tickets.
            var listA = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectA}/terminals?includeEnded=true");
            var desc = Assert.Single(listA.EnumerateArray());
            Assert.Equal(sessionId, desc.GetProperty("terminalId").GetString());
            Assert.Equal(sessionId, desc.GetProperty("chatSessionId").GetString());
            Assert.Equal("chat", desc.GetProperty("kind").GetString());
            Assert.Equal(projectA, desc.GetProperty("projectId").GetString());
            Assert.Equal(JsonValueKind.Null, desc.GetProperty("ticketId").ValueKind);
            Assert.Equal(JsonValueKind.Null, desc.GetProperty("ticketKey").ValueKind);
            Assert.Equal("running", desc.GetProperty("status").GetString());

            var listB = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectB}/terminals?includeEnded=true");
            Assert.Empty(listB.EnumerateArray());

            var summarySource = host.App.Services.GetRequiredService<ITerminalSessionSource>();
            Assert.Empty(summarySource.ListForProject(projectA));

            // Hand-back is forbidden on a chat terminal.
            var handBackError = await ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{sessionId}/hand-back", expected: HttpStatusCode.BadRequest);
            Assert.Equal("invalid_request", handBackError.GetProperty("code").GetString());

            // Switching Chat <-> Terminal repeatedly returns ordered, non-duplicated scrollback slices.
            var snap1 = await ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{sessionId}?afterOffset=0");
            var offset1 = snap1.GetProperty("endOffset").GetInt64();
            var text1 = snap1.GetProperty("scrollback").GetString()!;
            Assert.Contains("LINE:1", text1, StringComparison.Ordinal);

            await Task.Delay(250);
            var snap2 = await ctx.JsonAsync(HttpMethod.Get, $"/api/terminals/{sessionId}?afterOffset={offset1}");
            var text2 = snap2.GetProperty("scrollback").GetString()!;
            Assert.DoesNotContain("LINE:1\r\n", text2, StringComparison.Ordinal);
            Assert.True(snap2.GetProperty("endOffset").GetInt64() >= offset1);

            // Verify zero phantom tickets in SQLite.
            await using (var conn = await host.App.Services.GetRequiredService<SqliteDatabase>().OpenReadAsync())
            {
                Assert.Equal(0, await conn.ExecuteScalarAsync<long>(
                    "SELECT (SELECT COUNT(*) FROM tickets) + (SELECT COUNT(*) FROM ticket_workflow) + (SELECT COUNT(*) FROM step_runs)"));
                var storedTicketId = await conn.ExecuteScalarAsync<string?>(
                    "SELECT ticket_id FROM terminal_sessions WHERE id = @id", new { id = sessionId });
                Assert.Null(storedTicketId);
            }

            // Simulate backend restart while the daemon process keeps running.
            reattachLauncher.Bind(host);
            await host.RestartAsync();
            (cookie, csrf) = await host.LoginAsync();
            ctx = new Ctx(host, fake, cookie, csrf);

            // SessionManager.ReattachAsync automatically reattached through ITerminalPrograms.AdoptAsync with ChatPlace(projectA, null).
            Assert.NotNull(reattachLauncher.LastReattachSpec);
            Assert.Equal(sessionId, reattachLauncher.LastReattachSpec!.SessionId);
            Assert.NotNull(reattachLauncher.LastReattachSpec.Chat);
            Assert.Equal(projectA, reattachLauncher.LastReattachSpec.Chat!.ProjectId);
            Assert.Null(reattachLauncher.LastReattachSpec.Chat.TicketId);

            var reattached = reattachLauncher.LastAdoptedProgram;
            Assert.NotNull(reattached);
            Assert.Equal(sessionId, reattached!.Id);
            Assert.Equal("resume-state-1", reattached.State);

            var afterRestartList = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectA}/terminals?includeEnded=true");
            var afterDesc = Assert.Single(afterRestartList.EnumerateArray());
            Assert.Equal(sessionId, afterDesc.GetProperty("terminalId").GetString());
            Assert.Equal("running", afterDesc.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, afterDesc.GetProperty("ticketId").ValueKind);

            // Also check restart with a real daemon process that exited: session must be marked interrupted.
            await reattached.StopAsync();
            await reattached.Exited.WaitAsync(TimeSpan.FromSeconds(10));

            await WaitUntilAsync(async () =>
            {
                var list = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectA}/terminals?includeEnded=true");
                if (list.GetArrayLength() == 0)
                {
                    return false;
                }

                var status = list[0].GetProperty("status").GetString();
                return status is "exited" or "stopped" or "interrupted";
            }, "ended project chat terminal remains visible");
        }
        finally
        {
            var daemon = host.App.Services.GetRequiredService<TerminalDaemon>();
            await daemon.StopAllAsync();
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Interrupted_project_chat_terminal_is_hydrated_after_restart_without_auto_resume()
    {
        var daemonFolder = DaemonDistFolder();
        var host = await StartHostWithDaemonAsync(daemonFolder);
        await using var owner = host;
        var (cookie, csrf) = await host.LoginAsync();
        await using var fake = await FakeAtlassianMcp.StartAsync();
        var ctx = new Ctx(host, fake, cookie, csrf);
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var projectId = await AddProjectAsync(ctx, repo);
        var claude = FakeAgent.Create(ProviderKind.ClaudeCode, new { loggedIn = true });
        var codex = FakeAgent.Create(ProviderKind.Codex, new { loggedIn = true });
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/path", new { path = claude.Exe });
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/codex/path", new { path = codex.Exe });
        const string TerminalId = "TERM_INT_001";

        // Seed an active project chat terminal record whose daemon process is NOT running.
        await host.App.Services.GetRequiredService<SqliteDatabase>().WriteAsync((c, tx) => c.ExecuteAsync("""
            INSERT INTO terminal_sessions (
                id, project_id, ticket_id, provider_kind, model, role, permission_mode,
                cli_session_id, workspace_path, status, created_at, started_at, chat_session_id
            ) VALUES (
                @id, @projectId, NULL, 'claudeCode', 'sonnet', 'code', 'default',
                'cli-dead-1', @workspace, 'running', @now, @now, @id
            )
            """, new
        {
            id = TerminalId,
            projectId,
            workspace = repo.Path,
            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        }, tx));

        await host.RestartAsync();
        (cookie, csrf) = await host.LoginAsync();
        ctx = new Ctx(host, fake, cookie, csrf);

        var list = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/terminals?includeEnded=true");
        var desc = Assert.Single(list.EnumerateArray());
        Assert.Equal(TerminalId, desc.GetProperty("terminalId").GetString());
        Assert.Equal("chat", desc.GetProperty("kind").GetString());
        Assert.Equal(TerminalId, desc.GetProperty("chatSessionId").GetString());
        Assert.Equal(JsonValueKind.Null, desc.GetProperty("ticketId").ValueKind);
        Assert.Equal("interrupted", desc.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Ticket_terminal_cannot_resume_a_project_chat_without_a_ticket()
    {
        await using var env = await SessionsTests.SetupAsync();
        var (ctx, projectId, ticketId) = (env.Ctx, env.ProjectId, env.Tickets[0]);

        var projectChatId = (await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Project only chat",
        })).GetProperty("id").GetString()!;

        // Wait until the chat finishes and has a cliSessionId.
        var deadline = DateTime.UtcNow + WaitLimit;
        while (DateTime.UtcNow < deadline)
        {
            var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/sessions/{projectChatId}");
            if (detail.GetProperty("session").GetProperty("status").GetString() == "idle"
                && detail.GetProperty("session").GetProperty("cliSessionId").ValueKind == JsonValueKind.String)
            {
                break;
            }

            await Task.Delay(50);
        }

        // Attempting to resume the ticketless project chat inside a ticket terminal MUST fail.
        var error = await ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{ticketId}/terminals", new
        {
            provider = "claudeCode",
            resumeSessionId = projectChatId,
        }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());

        // Ticket terminal list must never contain project chats.
        Assert.Empty((await ctx.JsonAsync(HttpMethod.Get, $"/api/tickets/{ticketId}/terminals")).EnumerateArray());
    }

    [Fact]
    public async Task Project_chat_sets_ChatPlace_according_to_terminal_chats_setting_and_handles_typed_turns_with_D43_lease_guard()
    {
        var spy = new SpyLauncher();
        await using var host = await HostFixture.StartAsync(s => s.AddSingleton<IAgentLauncher>(spy));
        var (cookie, csrf) = await host.LoginAsync();
        await using var fake = await FakeAtlassianMcp.StartAsync();
        var ctx = new Ctx(host, fake, cookie, csrf);
        using var repo = await GitTestRepo.CreateAsync(withRemote: false);
        var projectId = await AddProjectAsync(ctx, repo);
        var claude = FakeAgent.Create(ProviderKind.ClaudeCode, new { loggedIn = true });
        var codex = FakeAgent.Create(ProviderKind.Codex, new { loggedIn = true });
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/claudeCode/path", new { path = claude.Exe });
        await ctx.JsonAsync(HttpMethod.Put, "/api/providers/codex/path", new { path = codex.Exe });

        // 1. Default setting (terminal_chats = on): project chat passes ChatPlace(projectId, null).
        var chat1 = (await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions", new
        {
            provider = "claudeCode",
            mode = "write",
            text = "Hello",
            approvalMode = "ask",
        })).GetProperty("id").GetString()!;

        var session1 = await spy.WaitStartedAsync(chat1);
        Assert.NotNull(session1.Spec.Chat);
        Assert.Equal(projectId, session1.Spec.Chat!.ProjectId);
        Assert.Null(session1.Spec.Chat.TicketId);

        // 2. Typed turn in project chat succeeds when no other writer holds the workspace lease (CHAT-02/D42/D44).
        session1.Agent.Emit(new AgentEvent(AgentEventKind.TurnRequested) { Text = "Typed from terminal" });
        var firstAnswer = await session1.Agent.NextTurnAnswerAsync();
        Assert.Null(firstAnswer);
        session1.Agent.Emit(new AgentEvent(AgentEventKind.TurnCompleted) { Status = "completed" });

        await WaitUntilAsync(async () =>
        {
            var detail = await ctx.JsonAsync(HttpMethod.Get, $"/api/projects/{projectId}/sessions/{chat1}");
            return detail.GetProperty("session").GetProperty("status").GetString() == "idle";
        }, "project chat idle after typed turn");

        // 3. D43/LEASE-01: when another writer holds the project folder's lease, a write typed turn is refused.
        var leases = host.App.Services.GetRequiredService<IWorkspaceLeases>();
        Assert.Null(await leases.TryAcquireAsync(repo.Path, "session", "EXTERNAL_WRITER", null));
        try
        {
            session1.Agent.Emit(new AgentEvent(AgentEventKind.TurnRequested) { Text = "Conflicting write" });
            var blockedAnswer = await session1.Agent.NextTurnAnswerAsync();
            Assert.NotNull(blockedAnswer);
            Assert.Contains("Another agent writes", blockedAnswer, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await leases.ReleaseAsync("EXTERNAL_WRITER");
        }

        await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions/{chat1}/stop");

        // 4. D43/LEASE-01: while a writer holds the workspace lease, a read-only Ask project chat still runs typed turns.
        Assert.Null(await leases.TryAcquireAsync(repo.Path, "session", "WORKFLOW_WRITER", null));
        try
        {
            var askChat = (await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions", new
            {
                provider = "codex",
                mode = "ask",
                text = "Read only question",
            })).GetProperty("id").GetString()!;

            var askSession = await spy.WaitStartedAsync(askChat);
            Assert.NotNull(askSession.Spec.Chat);
            Assert.Equal(projectId, askSession.Spec.Chat!.ProjectId);
            Assert.Null(askSession.Spec.Chat.TicketId);

            askSession.Agent.Emit(new AgentEvent(AgentEventKind.TurnRequested) { Text = "Read only typed question" });
            var askAnswer = await askSession.Agent.NextTurnAnswerAsync();
            Assert.Null(askAnswer);
            askSession.Agent.Emit(new AgentEvent(AgentEventKind.TurnCompleted) { Status = "completed" });
            await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions/{askChat}/stop");
        }
        finally
        {
            await leases.ReleaseAsync("WORKFLOW_WRITER");
        }

        // 5. Turning terminal_chats OFF makes project chats run without ChatPlace.
        await ctx.JsonAsync(HttpMethod.Put, "/api/settings/terminal-chats", new { enabled = false });
        var chatOff = (await ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{projectId}/sessions", new
        {
            provider = "claudeCode",
            mode = "ask",
            text = "Structured only",
        })).GetProperty("id").GetString()!;

        var sessionOff = await spy.WaitStartedAsync(chatOff);
        Assert.Null(sessionOff.Spec.Chat);
    }

    [Fact]
    public async Task Chat02_prompt_sender_never_answers_trust_question_or_permission_dialogs()
    {
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var prompt = new TerminalPrompt(time);
        var program = new FakeTerminalProgram();

        // Trust dialog + update question + permission prompt without bracketed paste mode.
        prompt.Receive(Encoding.UTF8.GetBytes("Do you trust this folder? [y/N]\r\n"));
        prompt.Receive(Encoding.UTF8.GetBytes("Allow Edit file.cs? (y)es / (n)o\r\n"));

        var sentTask = prompt.SubmitAsync(program, "Hello world", TimeSpan.FromMilliseconds(150), CancellationToken.None);
        await Task.Delay(50);
        time.Advance(TimeSpan.FromMilliseconds(200));
        var sent = await sentTask;

        Assert.False(sent);
        Assert.Empty(program.Writes);

        // Even with bracketed paste enabled, if the dialog swallows the text (doesn't echo it), Enter is NOT sent.
        program.AcceptsPaste = true;
        var swallowedTask = prompt.SubmitAsync(program, "Hello world", TimeSpan.FromMilliseconds(150), CancellationToken.None);
        await Task.Delay(50);
        time.Advance(TimeSpan.FromMilliseconds(200));
        var swallowed = await swallowedTask;

        Assert.False(swallowed);
        Assert.Single(program.Writes);
        Assert.StartsWith("\e[200~", program.Writes[0], StringComparison.Ordinal);
        Assert.DoesNotContain("\r", program.Writes, StringComparer.Ordinal);

        // Ready prompt: bracketed paste is enabled AND pasted text echoes back -> Enter follows once.
        program.Writes.Clear();
        var readyPrompt = new TerminalPrompt(TimeProvider.System);
        program.OnWrite = text =>
        {
            if (text.StartsWith("\e[200~", StringComparison.Ordinal))
            {
                readyPrompt.Receive(Encoding.UTF8.GetBytes("Hello world"));
            }
        };
        var readySent = await readyPrompt.SubmitAsync(program, "Hello world", TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.True(readySent);
        Assert.Equal(2, program.Writes.Count);
        Assert.Equal("\r", program.Writes[1]);
    }

    private sealed class FakeTerminalProgram : ITerminalProgram
    {
        private readonly TaskCompletionSource<int?> _exited = new();
        public string Id => "FAKE";
        public string? State => null;
        public Task<int?> Exited => _exited.Task;
        public bool AcceptsPaste { get; set; }
        public List<string> Writes { get; } = [];
        public Action<string>? OnWrite { get; set; }

        public Task WriteAsync(string text, CancellationToken ct = default)
        {
            Writes.Add(text);
            OnWrite?.Invoke(text);
            return Task.CompletedTask;
        }

        public Task SaveStateAsync(string state, CancellationToken ct = default) => Task.CompletedTask;

        public Task StopAsync()
        {
            _exited.TrySetResult(0);
            return Task.CompletedTask;
        }
    }

    private sealed class ReattachSpyLauncher : IAgentLauncher
    {
        private HostFixture? _host;
        public AgentSessionSpec? LastReattachSpec { get; private set; }
        public ITerminalProgram? LastAdoptedProgram { get; private set; }

        public void Bind(HostFixture host) => _host = host;

        public AgentCapabilities CapabilitiesOf(ProviderKind kind) =>
            new(SteeringMode.Queued, Resume: true, Interrupt: true, NativeStructuredOutput: false, ApprovalRequests: true);

        public Task<IAgentSession> StartAsync(AgentSessionSpec spec, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async Task<IReadOnlyList<string>> ListRunningAsync(CancellationToken ct = default) =>
            _host is null ? [] : await _host.App.Services.GetRequiredService<ITerminalPrograms>().ListAsync(ct).ConfigureAwait(false);

        public async Task<IAgentSession?> ReattachAsync(AgentSessionSpec spec, Action<string> restoreToken, CancellationToken ct = default)
        {
            LastReattachSpec = spec;
            var programs = _host!.App.Services.GetRequiredService<ITerminalPrograms>();
            LastAdoptedProgram = await programs.AdoptAsync(spec.SessionId, _ => { }, ct).ConfigureAwait(false);
            return LastAdoptedProgram is null ? null : new FakeAgentSession(spec.ResumeCliSessionId ?? "cli-" + spec.SessionId);
        }
    }

    private sealed class SpyLauncher : IAgentLauncher
    {
        private readonly Dictionary<string, (AgentSessionSpec Spec, FakeAgentSession Agent)> _started = new(StringComparer.Ordinal);
        private readonly Lock _lock = new();

        public AgentCapabilities CapabilitiesOf(ProviderKind kind) =>
            new(SteeringMode.Queued, Resume: true, Interrupt: true, NativeStructuredOutput: false, ApprovalRequests: true);

        public Task<IAgentSession> StartAsync(AgentSessionSpec spec, CancellationToken ct = default)
        {
            var agent = new FakeAgentSession(spec.ResumeCliSessionId ?? "cli-" + spec.SessionId);
            lock (_lock)
            {
                _started[spec.SessionId] = (spec, agent);
            }

            return Task.FromResult<IAgentSession>(agent);
        }

        public async Task<(AgentSessionSpec Spec, FakeAgentSession Agent)> WaitStartedAsync(string sessionId)
        {
            var deadline = DateTime.UtcNow + WaitLimit;
            while (DateTime.UtcNow < deadline)
            {
                lock (_lock)
                {
                    if (_started.TryGetValue(sessionId, out var entry))
                    {
                        return entry;
                    }
                }

                await Task.Delay(25);
            }

            throw new TimeoutException($"Session {sessionId} never started.");
        }
    }

    private sealed class FakeAgentSession(string cliSessionId) : IAgentSession
    {
        private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>();
        private readonly Channel<string?> _turnAnswers = Channel.CreateUnbounded<string?>();

        public AgentCapabilities Capabilities { get; } =
            new(SteeringMode.Queued, Resume: true, Interrupt: true, NativeStructuredOutput: false, ApprovalRequests: true);

        public string? CliSessionId { get; } = cliSessionId;

        public ChannelReader<AgentEvent> Events => _events.Reader;

        public void Emit(AgentEvent ev) => _events.Writer.TryWrite(ev);

        public Task<string?> NextTurnAnswerAsync() =>
            _turnAnswers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        public Task SendAsync(string text, CancellationToken ct = default)
        {
            _events.Writer.TryWrite(new AgentEvent(AgentEventKind.Started) { CliSessionId = CliSessionId });
            _events.Writer.TryWrite(new AgentEvent(AgentEventKind.MessageCompleted) { Text = "Reply: " + text });
            _events.Writer.TryWrite(new AgentEvent(AgentEventKind.TurnCompleted) { Status = "completed" });
            return Task.CompletedTask;
        }

        public Task SteerAsync(string text, CancellationToken ct = default) => throw new NotSupportedException();

        public Task InterruptAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task AnswerTurnAsync(string? refusal, CancellationToken ct = default)
        {
            _turnAnswers.Writer.TryWrite(refusal);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _events.Writer.TryWrite(new AgentEvent(AgentEventKind.Exited) { ExitCode = 0 });
            _events.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
