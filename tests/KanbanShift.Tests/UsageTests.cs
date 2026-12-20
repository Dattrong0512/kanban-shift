using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Usage;
using KanbanShift.Modules.Usage.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Tests;

public sealed class UsageTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubTerminalUsageSource : ITerminalUsageSource
    {
        public List<UsageTerminalDescriptor> Descriptors { get; } = [];

        public int Running { get; set; }

        public int Waiting { get; set; }

        public IReadOnlyList<UsageTerminalDescriptor> ListTerminals() => Descriptors;

        public (int Running, int Waiting) GetLiveCounts() => (Running, Waiting);
    }

    private sealed class UsageEnv : IAsyncDisposable
    {
        public required HostFixture Host { get; init; }

        public required TempDir ClaudeProjectsDir { get; init; }

        public required TempDir CodexSessionsDir { get; init; }

        public required TempDir WorkspaceDir { get; init; }

        public required StubTerminalUsageSource Terminals { get; init; }

        public required string Cookie { get; init; }

        public required string ProjectId { get; init; }

        public SqliteDatabase Db => Host.App.Services.GetRequiredService<SqliteDatabase>();

        public async Task<JsonElement> GetUsageAsync(string query = "")
        {
            using var client = Host.Client();
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/usage" + query);
            req.Headers.Add("Cookie", Cookie);
            using var res = await client.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"GET /api/usage{query} returned {(int)res.StatusCode}: {body}");
            return JsonElement.Parse(body);
        }

        public async Task<string> InsertTicketAsync(string id, string key, string title)
        {
            var now = FixedNow.ToUnixTimeMilliseconds();
            await Db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO tickets(id, project_id, issue_key, title, board_column, current_ticket_version, ac_found, last_activity_at, created_at)
                VALUES (@id, @project, @key, @title, 'implement', 1, 1, @now, @now)
                """,
                new
                {
                    id,
                    project = ProjectId,
                    key,
                    title,
                    now,
                },
                tx)));
            return id;
        }

        public async Task InsertSessionAsync(
            string id,
            string? ticketId,
            string providerKind,
            string? model,
            string status,
            string? cliSessionId,
            string? usageJson,
            DateTimeOffset timestamp,
            string? workspacePath = null,
            (DateTimeOffset At, string UsageJson)[]? turnEvents = null)
        {
            var ts = timestamp.ToUnixTimeMilliseconds();
            var ws = workspacePath ?? WorkspaceDir.Path;
            await Db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, model, mode, workspace_path, cli_session_id,
                                               status, last_seq, usage_json, created_at, queued_at, started_at, ended_at)
                    VALUES (@id, @project, @ticket, @provider, @model, 'write', @ws, @cli,
                            @status, @seq, @usage, @ts, @ts, @ts, @ended)
                    """,
                    new
                    {
                        id,
                        project = ProjectId,
                        ticket = ticketId,
                        provider = providerKind,
                        model,
                        ws,
                        cli = cliSessionId,
                        status,
                        seq = turnEvents?.Length ?? 1,
                        usage = usageJson,
                        ts,
                        ended = status is "completed" or "failed" or "cancelled" or "interrupted" ? (long?)ts : null,
                    },
                    tx));

                if (turnEvents is not null)
                {
                    for (var i = 0; i < turnEvents.Length; i++)
                    {
                        var payload = $"{{\"status\":\"completed\",\"usage\":{turnEvents[i].UsageJson}}}";
                        await c.ExecuteAsync(new CommandDefinition(
                            """
                            INSERT INTO session_events(session_id, seq, type, payload_json, at)
                            VALUES (@id, @seq, 'turnCompleted', @payload, @at)
                            """,
                            new
                            {
                                id,
                                seq = i + 1,
                                payload,
                                at = turnEvents[i].At.ToUnixTimeMilliseconds(),
                            },
                            tx));
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            ClaudeProjectsDir.Dispose();
            CodexSessionsDir.Dispose();
            WorkspaceDir.Dispose();
        }
    }

    private static async Task<UsageEnv> CreateEnvAsync(bool scanWorkspaceLogs = true)
    {
        var claudeDir = new TempDir();
        var codexDir = new TempDir();
        var workspaceDir = new TempDir();
        var terminals = new StubTerminalUsageSource();

        var host = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new ProviderOptions
            {
                PathVariableOverride = string.Empty,
                UserProfileOverride = workspaceDir.Path,
            });
            s.AddSingleton(new UsageOptions
            {
                ClaudeProjectsDirectoryOverride = claudeDir.Path,
                CodexSessionsDirectoryOverride = codexDir.Path,
                ScanWorkspaceLogs = scanWorkspaceLogs,
            });
            s.AddSingleton<ITerminalUsageSource>(terminals);
        });

        // Advance ManualTime to deterministic fixed UTC timestamp.
        var delta = FixedNow - host.Time.GetUtcNow();
        host.Time.Advance(delta);

        var (cookie, _) = await host.LoginAsync();
        const string projectId = "proj-usage-1";
        var db = host.App.Services.GetRequiredService<SqliteDatabase>();
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO projects(id, name, repo_path, created_at, last_opened_at)
            VALUES (@id, 'demo-repo', @path, @now, @now)
            """,
            new
            {
                id = projectId,
                path = workspaceDir.Path,
                now = FixedNow.ToUnixTimeMilliseconds(),
            },
            tx)));

        return new UsageEnv
        {
            Host = host,
            ClaudeProjectsDir = claudeDir,
            CodexSessionsDir = codexDir,
            WorkspaceDir = workspaceDir,
            Terminals = terminals,
            Cookie = cookie,
            ProjectId = projectId,
        };
    }

    [Fact]
    public async Task GetUsage_requires_authentication()
    {
        await using var env = await CreateEnvAsync();
        using var client = env.Host.Client();
        using var res = await client.GetAsync("/api/usage");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task GetUsage_clamps_days_and_handles_empty_state()
    {
        await using var env = await CreateEnvAsync();

        var defaultRes = await env.GetUsageAsync();
        Assert.Equal(30, defaultRes.GetProperty("days").GetInt32());
        Assert.Equal(0, defaultRes.GetProperty("summary").GetProperty("tokensToday").GetInt64());
        Assert.Equal(0, defaultRes.GetProperty("summary").GetProperty("tokens7Days").GetInt64());
        Assert.Equal(JsonValueKind.Null, defaultRes.GetProperty("summary").GetProperty("tokens7DaysDeltaPercent").ValueKind);
        Assert.Equal(0m, defaultRes.GetProperty("summary").GetProperty("reportedCost7DaysUsd").GetDecimal());
        Assert.Equal(0, defaultRes.GetProperty("summary").GetProperty("agentsRunning").GetInt32());
        Assert.Equal(0, defaultRes.GetProperty("summary").GetProperty("agentsWaiting").GetInt32());
        Assert.Empty(defaultRes.GetProperty("daily").EnumerateArray());
        Assert.Empty(defaultRes.GetProperty("byTicket").EnumerateArray());

        var minRes = await env.GetUsageAsync("?days=-5");
        Assert.Equal(1, minRes.GetProperty("days").GetInt32());

        var maxRes = await env.GetUsageAsync("?days=500");
        Assert.Equal(90, maxRes.GetProperty("days").GetInt32());
    }

    [Fact]
    public async Task GetUsage_aggregates_structured_sessions_claude_only_cost_deltas_live_counts_and_quotas()
    {
        await using var env = await CreateEnvAsync();

        var t1 = await env.InsertTicketAsync("t1", "DSDR-2471", "Add usage endpoint");
        var t2 = await env.InsertTicketAsync("t2", "DSDR-2470", "Review terminal lease");

        // Today: Claude Code (2 turns via session_events) + Codex (1 turn via usage_json)
        await env.InsertSessionAsync(
            "s-claude-today",
            t1,
            "claudeCode",
            "claude-sonnet-5-5",
            "completed",
            "cli-claude-today",
            """{"usage":{"input_tokens":100,"cache_read_input_tokens":500,"cache_creation_input_tokens":400,"output_tokens":200},"costUsd":1.25}""",
            FixedNow.AddHours(-2),
            turnEvents:
            [
                (FixedNow.AddHours(-3), """{"usage":{"input_tokens":100,"cache_read_input_tokens":500,"cache_creation_input_tokens":400,"output_tokens":200},"costUsd":1.25}"""),
                (FixedNow.AddHours(-2), """{"usage":{"input_tokens":300,"cache_read_input_tokens":700,"cache_creation_input_tokens":0,"output_tokens":500},"costUsd":0.75}"""),
            ]);

        await env.InsertSessionAsync(
            "s-codex-today",
            t2,
            "codex",
            "gpt-6.2-sol",
            "completed",
            "cli-codex-today",
            """{"total":{"inputTokens":2000,"cachedInputTokens":500,"outputTokens":400,"totalTokens":2400},"last":{"inputTokens":2000,"cachedInputTokens":500,"outputTokens":400,"totalTokens":2400}}""",
            FixedNow.AddHours(-1));

        // 3 days ago (still inside last 7 days): Claude Code
        await env.InsertSessionAsync(
            "s-claude-3d",
            t1,
            "claudeCode",
            "claude-sonnet-5-5",
            "completed",
            "cli-claude-3d",
            """{"usage":{"input_tokens":1000,"output_tokens":500},"costUsd":2.50}""",
            FixedNow.AddDays(-3));

        // 10 days ago (inside previous 7 days): Claude Code (2000 tokens, cost must NOT appear in 7-day reported cost)
        await env.InsertSessionAsync(
            "s-claude-10d",
            t1,
            "claudeCode",
            "claude-opus-5-5",
            "completed",
            "cli-claude-10d",
            """{"usage":{"input_tokens":1500,"output_tokens":500},"costUsd":9.99}""",
            FixedNow.AddDays(-10));

        // Live sessions: 1 running + 1 queued + 1 awaitingApproval; terminals: 2 running + 1 waiting
        await env.InsertSessionAsync("s-live-run", t1, "claudeCode", "claude-sonnet-5-5", "running", null, null, FixedNow);
        await env.InsertSessionAsync("s-live-q", t2, "codex", "gpt-6.2-sol", "queued", null, null, FixedNow);
        await env.InsertSessionAsync("s-live-apr", t2, "codex", "gpt-6.2-sol", "awaitingApproval", null, null, FixedNow);
        env.Terminals.Running = 2;
        env.Terminals.Waiting = 1;

        // Cached subscription quota via IProviderRegistry
        var registry = env.Host.App.Services.GetRequiredService<IProviderRegistry>();
        await registry.ReportQuotaAsync(ProviderKind.ClaudeCode, new ProviderQuotaDto(
            [new QuotaWindowDto("5h", 42, FixedNow.AddHours(2).ToUnixTimeMilliseconds(), false)],
            false,
            null,
            false,
            "pro",
            FixedNow.ToUnixTimeMilliseconds()));

        var res = await env.GetUsageAsync("?days=30");
        var summary = res.GetProperty("summary");

        // Today: Claude turn1 (1000+200=1200) + Claude turn2 (1000+500=1500) + Codex (2000+400=2400) = 5100
        Assert.Equal(5100, summary.GetProperty("tokensToday").GetInt64());
        Assert.Equal(3, summary.GetProperty("turnsToday").GetInt32());
        Assert.Equal(2, summary.GetProperty("ticketsToday").GetInt32());

        // Last 7 days: 5100 (today) + 1500 (3d ago) = 6600; Previous 7 days: 2000 -> +230%
        Assert.Equal(6600, summary.GetProperty("tokens7Days").GetInt64());
        Assert.Equal(2000, summary.GetProperty("previous7DaysTokens").GetInt64());
        Assert.Equal(230.0, summary.GetProperty("tokens7DaysDeltaPercent").GetDouble());

        // Reported cost 7 days (Claude Code ONLY): 1.25 + 0.75 + 2.50 = 4.50 (excludes 9.99 from 10d ago and excludes Codex)
        Assert.Equal(4.50m, summary.GetProperty("reportedCost7DaysUsd").GetDecimal());

        // Live counts: sessions(1 running, 2 waiting) + terminals(2 running, 1 waiting)
        Assert.Equal(3, summary.GetProperty("agentsRunning").GetInt32());
        Assert.Equal(3, summary.GetProperty("agentsWaiting").GetInt32());

        // Daily grouped by day x provider x model
        var daily = res.GetProperty("daily").EnumerateArray().ToList();
        Assert.Equal(4, daily.Count);

        var todayClaude = daily.Single(d => d.GetProperty("day").GetString() == "2026-12-18" && d.GetProperty("provider").GetString() == "claudeCode");
        Assert.Equal("claude-sonnet-5-5", todayClaude.GetProperty("model").GetString());
        Assert.Equal(2000, todayClaude.GetProperty("inputTokens").GetInt64());
        Assert.Equal(700, todayClaude.GetProperty("outputTokens").GetInt64());
        Assert.Equal(2700, todayClaude.GetProperty("totalTokens").GetInt64());
        Assert.Equal(2, todayClaude.GetProperty("turns").GetInt32());
        Assert.Equal(2.00m, todayClaude.GetProperty("reportedCostUsd").GetDecimal());

        var todayCodex = daily.Single(d => d.GetProperty("day").GetString() == "2026-12-18" && d.GetProperty("provider").GetString() == "codex");
        Assert.Equal(2400, todayCodex.GetProperty("totalTokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, todayCodex.GetProperty("reportedCostUsd").ValueKind);

        // Per-ticket aggregation (30d window): t1 Sonnet (4200), t2 Codex (2400), t1 Opus (2000)
        var byTicket = res.GetProperty("byTicket").EnumerateArray().ToList();
        Assert.Equal(3, byTicket.Count);
        Assert.Equal("DSDR-2471", byTicket[0].GetProperty("ticketKey").GetString());
        Assert.Equal("claude-sonnet-5-5", byTicket[0].GetProperty("model").GetString());
        Assert.Equal(3, byTicket[0].GetProperty("turns").GetInt32());
        Assert.Equal(3000, byTicket[0].GetProperty("inputTokens").GetInt64());
        Assert.Equal(1200, byTicket[0].GetProperty("outputTokens").GetInt64());
        Assert.Equal(4.50m, byTicket[0].GetProperty("reportedCostUsd").GetDecimal());

        Assert.Equal("DSDR-2470", byTicket[1].GetProperty("ticketKey").GetString());
        Assert.Equal("codex", byTicket[1].GetProperty("provider").GetString());
        Assert.Equal(JsonValueKind.Null, byTicket[1].GetProperty("reportedCostUsd").ValueKind);

        // Subscription quotas included
        var claudeQuota = res.GetProperty("quotas").EnumerateArray()
            .Single(q => q.GetProperty("provider").GetString() == "claudeCode")
            .GetProperty("quota");
        Assert.Equal(JsonValueKind.Object, claudeQuota.ValueKind);
        Assert.Equal(42, claudeQuota.GetProperty("windows")[0].GetProperty("usedPercent").GetDouble());
    }

    [Fact]
    public async Task GetUsage_parses_claude_and_codex_terminal_jsonl_logs_and_deduplicates_blocks_and_repeated_counts()
    {
        await using var env = await CreateEnvAsync();

        var t1 = await env.InsertTicketAsync("t-term-1", "DSDR-3001", "Terminal Claude run");
        var t2 = await env.InsertTicketAsync("t-term-2", "DSDR-3002", "Terminal Codex run");

        var claudeSessionId = "11111111-1111-1111-1111-111111111111";
        var claudeSlugDir = Path.Combine(env.ClaudeProjectsDir.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.WorkspaceDir.Path));
        Directory.CreateDirectory(claudeSlugDir);
        var claudeLogPath = Path.Combine(claudeSlugDir, claudeSessionId + ".jsonl");

        // Claude writes 3 assistant lines for the SAME message.id (thinking/text/tool_use blocks) -> must count ONCE!
        var claudeLines = new[]
        {
            """{"type":"assistant","timestamp":"2026-12-18T10:00:00Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_dup_1","model":"claude-opus-5-5","usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":2000,"output_tokens":300}}}""",
            """{"type":"assistant","timestamp":"2026-12-18T10:00:01Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_dup_1","model":"claude-opus-5-5","usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":2000,"output_tokens":300}}}""",
            """{"type":"assistant","timestamp":"2026-12-18T10:00:02Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_dup_1","model":"claude-opus-5-5","usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":2000,"output_tokens":300}}}""",
            """{"type":"assistant","timestamp":"2026-12-18T10:05:00Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_2","model":"claude-opus-5-5","usage":{"input_tokens":50,"cache_creation_input_tokens":0,"cache_read_input_tokens":950,"output_tokens":200}}}""",
            """{"type":"cost-state","sessionId":"11111111-1111-1111-1111-111111111111","totalCostUSD":3.45}""",
        };
        await File.WriteAllLinesAsync(claudeLogPath, claudeLines);

        var codexSessionId = "22222222-2222-2222-2222-222222222222";
        var codexSubDir = Path.Combine(env.CodexSessionsDir.Path, "2026", "12", "18");
        Directory.CreateDirectory(codexSubDir);
        var codexLogPath = Path.Combine(codexSubDir, $"rollout-2026-12-18T10-00-00-{codexSessionId}.jsonl");

        // Codex emits two identical cumulative token_count events (must dedupe!) then a second turn.
        var codexLines = new[]
        {
            $$$"""{"timestamp":"2026-12-18T10:00:00Z","type":"session_meta","payload":{"id":"{{{codexSessionId}}}","cwd":"{{{env.WorkspaceDir.Path.Replace("\\", "\\\\")}}}"}}""",
            """{"timestamp":"2026-12-18T10:00:01Z","type":"turn_context","payload":{"model":"gpt-6-luna"}}""",
            """{"timestamp":"2026-12-18T10:01:00Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10000,"cached_input_tokens":4000,"output_tokens":200,"total_tokens":10200},"last_token_usage":{"input_tokens":10000,"cached_input_tokens":4000,"output_tokens":200,"total_tokens":10200}}}}""",
            """{"timestamp":"2026-12-18T10:01:02Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10000,"cached_input_tokens":4000,"output_tokens":200,"total_tokens":10200},"last_token_usage":{"input_tokens":10000,"cached_input_tokens":4000,"output_tokens":200,"total_tokens":10200}}}}""",
            """{"timestamp":"2026-12-18T10:02:00Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":15000,"cached_input_tokens":8000,"output_tokens":500,"total_tokens":15500},"last_token_usage":{"input_tokens":5000,"cached_input_tokens":4000,"output_tokens":300,"total_tokens":5300}}}}""",
        };
        await File.WriteAllLinesAsync(codexLogPath, codexLines);

        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-1", env.ProjectId, t1, "DSDR-3001", ProviderKind.ClaudeCode, "claude-opus-5-5",
            claudeSessionId, null, env.WorkspaceDir.Path, null, "exited",
            FixedNow.AddHours(-2).ToUnixTimeMilliseconds(), FixedNow.AddHours(-2).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds()));
        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-2", env.ProjectId, t2, "DSDR-3002", ProviderKind.Codex, "gpt-6-luna",
            codexSessionId, null, env.WorkspaceDir.Path, Path.GetDirectoryName(env.CodexSessionsDir.Path), "exited",
            FixedNow.AddHours(-2).ToUnixTimeMilliseconds(), FixedNow.AddHours(-2).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds()));

        var res = await env.GetUsageAsync("?days=7");
        var summary = res.GetProperty("summary");

        // Claude: msg_dup_1 (3010 in + 300 out = 3310) + msg_2 (1000 in + 200 out = 1200) = 4510, 2 turns, $3.45
        // Codex: turn1 (10000 in + 200 out = 10200) + turn2 (5000 in + 300 out = 5300) = 15500, 2 turns, null cost
        Assert.Equal(20010, summary.GetProperty("tokensToday").GetInt64());
        Assert.Equal(4, summary.GetProperty("turnsToday").GetInt32());
        Assert.Equal(2, summary.GetProperty("ticketsToday").GetInt32());
        Assert.Equal(3.45m, summary.GetProperty("reportedCost7DaysUsd").GetDecimal());

        var byTicket = res.GetProperty("byTicket").EnumerateArray().ToList();
        var codexRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "DSDR-3002");
        Assert.Equal(2, codexRow.GetProperty("turns").GetInt32());
        Assert.Equal(15000, codexRow.GetProperty("inputTokens").GetInt64());
        Assert.Equal(500, codexRow.GetProperty("outputTokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, codexRow.GetProperty("reportedCostUsd").ValueKind);

        var claudeRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "DSDR-3001");
        Assert.Equal(2, claudeRow.GetProperty("turns").GetInt32());
        Assert.Equal(4010, claudeRow.GetProperty("inputTokens").GetInt64());
        Assert.Equal(500, claudeRow.GetProperty("outputTokens").GetInt64());
        Assert.Equal(3.45m, claudeRow.GetProperty("reportedCostUsd").GetDecimal());
    }

    [Fact]
    public async Task GetUsage_deduplicates_structured_session_resumed_in_terminal_by_cli_session_id()
    {
        await using var env = await CreateEnvAsync();

        var t1 = await env.InsertTicketAsync("t-res-1", "DSDR-4001", "Resumed Claude session");
        var t2 = await env.InsertTicketAsync("t-res-2", "DSDR-4002", "Resumed Codex session");

        var claudeCliId = "33333333-3333-3333-3333-333333333333";
        var codexCliId = "44444444-4444-4444-4444-444444444444";

        // Original structured turns saved in SQLite
        await env.InsertSessionAsync(
            "s-claude-struct",
            t1,
            "claudeCode",
            "claude-sonnet-5-5",
            "completed",
            claudeCliId,
            """{"usage":{"input_tokens":1000,"output_tokens":200},"costUsd":0.50}""",
            FixedNow.AddHours(-3),
            turnEvents:
            [
                (FixedNow.AddHours(-3), """{"usage":{"input_tokens":1000,"output_tokens":200},"costUsd":0.50}"""),
            ]);

        await env.InsertSessionAsync(
            "s-codex-struct",
            t2,
            "codex",
            "gpt-6.2-sol",
            "completed",
            codexCliId,
            """{"total":{"inputTokens":4000,"outputTokens":100,"totalTokens":4100}}""",
            FixedNow.AddHours(-3));

        // User clicked "Open in terminal": CLI appended turn 2 to the SAME JSONL logs that already hold turn 1!
        var claudeSlugDir = Path.Combine(env.ClaudeProjectsDir.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.WorkspaceDir.Path));
        Directory.CreateDirectory(claudeSlugDir);
        await File.WriteAllLinesAsync(Path.Combine(claudeSlugDir, claudeCliId + ".jsonl"),
        [
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T09:00:00Z","sessionId":"{{{{claudeCliId}}}}","message":{"id":"m1","model":"claude-sonnet-5-5","usage":{"input_tokens":1000,"output_tokens":200}}}""",
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T11:00:00Z","sessionId":"{{{{claudeCliId}}}}","message":{"id":"m2","model":"claude-sonnet-5-5","usage":{"input_tokens":2000,"output_tokens":300}}}""",
            $$"""{"type":"cost-state","sessionId":"{{claudeCliId}}","totalCostUSD":1.20}""",
        ]);

        var codexSubDir = Path.Combine(env.CodexSessionsDir.Path, "2026", "12", "18");
        Directory.CreateDirectory(codexSubDir);
        await File.WriteAllLinesAsync(Path.Combine(codexSubDir, $"rollout-2026-12-18T09-00-00-{codexCliId}.jsonl"),
        [
            $$$"""{"timestamp":"2026-12-18T09:00:00Z","type":"session_meta","payload":{"id":"{{{codexCliId}}}","cwd":"{{{env.WorkspaceDir.Path.Replace("\\", "\\\\")}}}"}}""",
            """{"timestamp":"2026-12-18T09:00:01Z","type":"turn_context","payload":{"model":"gpt-6.2-sol"}}""",
            """{"timestamp":"2026-12-18T09:00:05Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":4000,"output_tokens":100,"total_tokens":4100}}}}""",
            """{"timestamp":"2026-12-18T11:00:05Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":7000,"output_tokens":350,"total_tokens":7350}}}}""",
        ]);

        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-res-1", env.ProjectId, t1, "DSDR-4001", ProviderKind.ClaudeCode, "claude-sonnet-5-5",
            claudeCliId, "s-claude-struct", env.WorkspaceDir.Path, null, "exited",
            FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddMinutes(-30).ToUnixTimeMilliseconds()));
        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-res-2", env.ProjectId, t2, "DSDR-4002", ProviderKind.Codex, "gpt-6.2-sol",
            codexCliId, "s-codex-struct", env.WorkspaceDir.Path, null, "exited",
            FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddMinutes(-30).ToUnixTimeMilliseconds()));

        var res = await env.GetUsageAsync("?days=7");
        var byTicket = res.GetProperty("byTicket").EnumerateArray().ToList();

        // Claude: turn1 (1200) + turn2 (2300) = 3500 tokens, 2 turns, $1.20 (NEVER 3 turns / 4700 tokens / $1.70!)
        var claudeRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "DSDR-4001");
        Assert.Equal(2, claudeRow.GetProperty("turns").GetInt32());
        Assert.Equal(3000, claudeRow.GetProperty("inputTokens").GetInt64());
        Assert.Equal(500, claudeRow.GetProperty("outputTokens").GetInt64());
        Assert.Equal(1.20m, claudeRow.GetProperty("reportedCostUsd").GetDecimal());

        // Codex: turn1 (4100) + turn2 (3250) = 7350 tokens, 2 turns (NEVER 3 turns / 11450 tokens!)
        var codexRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "DSDR-4002");
        Assert.Equal(2, codexRow.GetProperty("turns").GetInt32());
        Assert.Equal(7000, codexRow.GetProperty("inputTokens").GetInt64());
        Assert.Equal(350, codexRow.GetProperty("outputTokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, codexRow.GetProperty("reportedCostUsd").ValueKind);

        Assert.Equal(10850, res.GetProperty("summary").GetProperty("tokensToday").GetInt64());
        Assert.Equal(4, res.GetProperty("summary").GetProperty("turnsToday").GetInt32());
        Assert.Equal(1.20m, res.GetProperty("summary").GetProperty("reportedCost7DaysUsd").GetDecimal());
    }

    [Fact]
    public async Task GetUsage_discovers_historical_sibling_worktree_claude_logs_after_restart()
    {
        await using var env = await CreateEnvAsync();
        await env.InsertTicketAsync("t-wt-1", "DSDR-5001", "Worktree terminal history");

        var repoFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(env.WorkspaceDir.Path));
        var siblingWorktreesRoot = Path.Combine(Path.GetDirectoryName(repoFull)!, Path.GetFileName(repoFull) + ".worktrees");
        var ticketWorktree = Path.Combine(siblingWorktreesRoot, "DSDR-5001");
        Directory.CreateDirectory(ticketWorktree);

        try
        {
            var sessionId = "55555555-5555-5555-5555-555555555555";
            var claudeSlugDir = Path.Combine(env.ClaudeProjectsDir.Path, SessionLogLocator.ClaudeWorkspaceSlug(ticketWorktree));
            Directory.CreateDirectory(claudeSlugDir);
            var logPath = Path.Combine(claudeSlugDir, sessionId + ".jsonl");
            await File.WriteAllLinesAsync(logPath,
            [
                $$$$"""{"type":"assistant","timestamp":"2026-12-18T08:00:00Z","sessionId":"{{{{sessionId}}}}","message":{"id":"m_hist_1","model":"claude-sonnet-5-5","usage":{"input_tokens":800,"output_tokens":200}}}""",
                $$"""{"type":"cost-state","sessionId":"{{sessionId}}","totalCostUSD":0.42}""",
            ]);
            File.SetLastWriteTimeUtc(logPath, FixedNow.UtcDateTime);

            // ITerminalUsageSource is empty (simulating post-restart in-memory state); workspace scan must still find it.
            var res = await env.GetUsageAsync("?days=7");
            var row = Assert.Single(res.GetProperty("byTicket").EnumerateArray());
            Assert.Equal("DSDR-5001", row.GetProperty("ticketKey").GetString());
            Assert.Equal(800, row.GetProperty("inputTokens").GetInt64());
            Assert.Equal(200, row.GetProperty("outputTokens").GetInt64());
            Assert.Equal(0.42m, row.GetProperty("reportedCostUsd").GetDecimal());
        }
        finally
        {
            try
            {
                Directory.Delete(siblingWorktreesRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of sibling temp worktree directory.
            }
        }
    }

    [Fact]
    public void ClaudeWorkspaceSlug_encodes_windows_paths_consistently()
    {
        var slug = SessionLogLocator.ClaudeWorkspaceSlug(@"C:\Users\dev\repo.worktrees\DSDR-2471\");
        Assert.Equal("C--Users-dev-repo-worktrees-DSDR-2471", slug);
    }
}
