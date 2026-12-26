using System.Net;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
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

        public required string CodexSessionsPath { get; init; }

        public required TempDir WorkspaceDir { get; init; }

        public required StubTerminalUsageSource Terminals { get; init; }

        public required string Cookie { get; init; }

        public required string Csrf { get; init; }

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

        public async Task<(HttpStatusCode Status, JsonElement Body)> GetJsonAsync(string path)
        {
            using var client = Host.Client();
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add("Cookie", Cookie);
            using var res = await client.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, JsonElement.Parse(body));
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> PostJsonAsync(string path, string csrf)
        {
            using var client = Host.Client();
            using var req = new HttpRequestMessage(HttpMethod.Post, path);
            req.Headers.Add("Cookie", Cookie);
            req.Headers.Add("Origin", Host.Origin);
            req.Headers.Add(KanbanShift.Infrastructure.Security.LocalSecurityMiddleware.CsrfHeader, csrf);
            using var res = await client.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, JsonElement.Parse(body));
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
        var codexHomeDir = new TempDir();
        var codexDirPath = Path.Combine(codexHomeDir.Path, "sessions");
        Directory.CreateDirectory(codexDirPath);
        var workspaceDir = new TempDir();
        var terminals = new StubTerminalUsageSource();

        var host = await HostFixture.StartAsync(s =>
        {
            s.AddSingleton(new ProviderOptions
            {
                CodexHomeOverride = codexHomeDir.Path,
                PathVariableOverride = string.Empty,
                UserProfileOverride = workspaceDir.Path,
            });
            s.AddSingleton(new UsageOptions
            {
                ClaudeProjectsDirectoryOverride = claudeDir.Path,
                CodexSessionsDirectoryOverride = codexDirPath,
                ScanWorkspaceLogs = scanWorkspaceLogs,
            });
            s.AddSingleton<ITerminalUsageSource>(terminals);
        });

        // Advance ManualTime to deterministic fixed UTC timestamp.
        var delta = FixedNow - host.Time.GetUtcNow();
        host.Time.Advance(delta);

        var (cookie, csrf) = await host.LoginAsync();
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
            CodexSessionsDir = codexHomeDir,
            CodexSessionsPath = codexDirPath,
            WorkspaceDir = workspaceDir,
            Terminals = terminals,
            Cookie = cookie,
            Csrf = csrf,
            ProjectId = projectId,
        };
    }

    /// <summary>Two step runs of one session, a chat turn after them, a chat without a step and a session without a ticket.</summary>
    private static async Task SeedStepsAsync(UsageEnv env, string title = "Usage by step")
    {
        var ticket = await env.InsertTicketAsync("t-steps", "SHOP-8001", title);
        var at = FixedNow.AddHours(-2);
        const string usage = """{"usage":{"input_tokens":100,"output_tokens":10},"costUsd":0.10001}""";
        await env.InsertSessionAsync("s-step", ticket, "claudeCode", "claude-sonnet-4-6", "idle", null, null, at, turnEvents:
        [
            (at.AddMinutes(1), usage),
            (at.AddMinutes(11), usage),
            (at.AddMinutes(12), usage),
            (at.AddMinutes(30), usage),
        ]);
        await env.InsertSessionAsync("s-chat", ticket, "claudeCode", "claude-sonnet-4-6", "idle", null, null, at, turnEvents: [(at.AddMinutes(1), usage)]);
        await env.InsertSessionAsync("s-old", null, "codex", "unknown-model", "idle", null, null, at, turnEvents:
            [(at.AddMinutes(1), """{"total":{"inputTokens":500,"outputTokens":7},"last":{"inputTokens":500,"outputTokens":7}}""")]);
        await env.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            UPDATE agent_sessions SET workflow_step = 'implement' WHERE id = 's-step';
            INSERT INTO ticket_workflow(ticket_id, project_id, col, substate, updated_at) VALUES ('t-steps', @project, 'done', 'idle', 1);
            INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, status, session_id, started_at, ended_at) VALUES
                ('r1', 't-steps', 'implement', 1, 1, 1, 'succeeded', 's-step', @start, @start + 300000),
                ('r2', 't-steps', 'implement', 2, 1, 1, 'succeeded', 's-step', @start + 600000, @start + 900000);
            """, new
            {
                project = env.ProjectId,
                start = at.ToUnixTimeMilliseconds(),
            }, tx));
    }

    private static (int Requests, long Tokens) Amount(JsonElement amount) =>
        (amount.GetProperty("requests").GetInt32(), amount.GetProperty("tokens").GetInt64());

    private static decimal Cost(JsonElement amount) =>
        amount.TryGetProperty("costUsd", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDecimal() : 0m;

    [Fact]
    public async Task Detail_pages_match_filtered_totals_and_sort_tied_times_by_id()
    {
        await using var env = await CreateEnvAsync();
        var at = FixedNow.AddMinutes(-1).ToUnixTimeMilliseconds();
        await env.Db.WriteAsync((c, tx) => c.ExecuteAsync("""
            WITH RECURSIVE n(i) AS (VALUES(0) UNION ALL SELECT i+1 FROM n WHERE i<110)
            INSERT INTO usage_turns(id, source_key, source_kind, provider, model, started_at, input_tokens, status)
            SELECT printf('%03d',i), printf('page-%d',i), 'terminal', CASE WHEN i=110 THEN 'claudeCode' ELSE 'codex' END,
                   'test', @at, 2, CASE WHEN i%2=0 THEN 'error' ELSE 'ok' END FROM n
            """, new { at }, tx));
        var summary = await env.GetUsageAsync("?period=7d&provider=codex");
        var overview = summary.GetProperty("overview");
        Assert.Equal(110, overview.GetProperty("requestCount").GetInt32());
        Assert.Equal(220, overview.GetProperty("totalTokens").GetInt64());
        var first = summary.GetProperty("recentRequests");
        Assert.Equal(50, first.GetArrayLength());
        Assert.Equal("060", first[49].GetProperty("id").GetString());
        var query = $"/api/usage/turns?start={at}&end={at}&provider=codex&offset=50";
        var (status, page) = await env.GetJsonAsync(query + "&errors=false");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("059", page[0].GetProperty("id").GetString());
        var (_, errors) = await env.GetJsonAsync(query + "&errors=true");
        Assert.Equal(5, errors.GetArrayLength());
        Assert.Equal("008", errors[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Usage_by_step_and_rework_add_up_to_the_totals_and_unmatched_turns_are_unattributed()
    {
        await using var env = await CreateEnvAsync();
        await SeedStepsAsync(env);

        var usage = await env.GetUsageAsync("?period=7d");
        var overview = usage.GetProperty("overview");
        var breakdown = usage.GetProperty("breakdown");

        var steps = breakdown.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal(["implement", null], steps.Select(s => s.TryGetProperty("step", out var v) ? v.GetString() : null));
        Assert.Equal((4, 440L), Amount(steps[0].GetProperty("amount")));
        Assert.Equal((2, 617L), Amount(steps[1].GetProperty("amount")));

        // The turn after both runs belongs to the step, but to no attempt: it is not guessed.
        var rework = breakdown.GetProperty("rework");
        Assert.Equal((1, 110L), Amount(rework.GetProperty("firstRuns")));
        Assert.Equal((2, 220L), Amount(rework.GetProperty("rework")));
        Assert.Equal((3, 727L), Amount(rework.GetProperty("unattributed")));

        var tickets = breakdown.GetProperty("tickets").EnumerateArray().ToList();
        Assert.Equal("SHOP-8001", tickets[0].GetProperty("ticketKey").GetString());
        Assert.Equal((5, 550L), Amount(tickets[0].GetProperty("total")));
        Assert.Equal((2, 220L), Amount(tickets[0].GetProperty("rework").GetProperty("rework")));
        Assert.Equal((1, 507L), Amount(tickets[1].GetProperty("total")));

        var parts = new[]
        {
            steps.Select(s => s.GetProperty("amount")).ToList(),
            rework.EnumerateObject().Select(p => p.Value).ToList(),
            tickets.Select(t => t.GetProperty("total")).ToList(),
            tickets.SelectMany(t => t.GetProperty("steps").EnumerateArray()).Select(s => s.GetProperty("amount")).ToList(),
            tickets.SelectMany(t => t.GetProperty("rework").EnumerateObject()).Select(p => p.Value).ToList(),
        };
        Assert.All(parts, part =>
        {
            Assert.Equal(overview.GetProperty("requestCount").GetInt32(), part.Sum(a => Amount(a).Requests));
            Assert.Equal(overview.GetProperty("totalTokens").GetInt64(), part.Sum(a => Amount(a).Tokens));
            Assert.Equal(overview.GetProperty("totalCostUsd").GetDecimal(), Math.Round(part.Sum(Cost), 4));
        });
    }

    [Fact]
    public async Task Csv_export_follows_the_filter_and_escapes_formulas()
    {
        await using var env = await CreateEnvAsync();
        await SeedStepsAsync(env, "=HYPERLINK(\"http://evil\",\"x\")");

        using var client = env.Host.Client();
        async Task<string[]> ExportAsync(string query)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/usage/export.csv" + query);
            req.Headers.Add("Cookie", env.Cookie);
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("text/csv", res.Content.Headers.ContentType!.MediaType);
            Assert.Equal("kanbanshift-usage-2026-12-18.csv", res.Content.Headers.ContentDisposition!.FileName);
            return (await res.Content.ReadAsStringAsync()).TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        }

        var all = await ExportAsync("?period=7d");
        Assert.Equal(7, all.Length);
        Assert.StartsWith("\"Time (UTC)\",\"Project\",\"Ticket\"", all[0], StringComparison.Ordinal);
        Assert.Contains("\"Estimated API cost (USD)\"", all[0], StringComparison.Ordinal);
        Assert.Equal(5, all.Count(l => l.Contains("\"'=HYPERLINK(\"\"http://evil\"\",\"\"x\"\")\"", StringComparison.Ordinal)));
        Assert.Single(all, l => l.Contains("\"First run\"", StringComparison.Ordinal));
        Assert.Equal(2, all.Count(l => l.Contains("\"Rework (run 2)\"", StringComparison.Ordinal)));
        Assert.Contains(all, l => l.StartsWith("2026-12-18T10:01:00.000Z,", StringComparison.Ordinal));

        var codex = await ExportAsync("?period=7d&provider=codex");
        Assert.Equal(2, codex.Length);
        Assert.Contains(",\"codex\",\"unknown-model\",\"ok\",500,7,507,", codex[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("=1+1", "\"'=1+1\"")]
    [InlineData("+1", "\"'+1\"")]
    [InlineData("-1", "\"'-1\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData("\t=1", "\"'\t=1\"")]
    [InlineData("  =1", "\"'  =1\"")]
    [InlineData("a, \"b\"", "\"a, \"\"b\"\"\"")]
    [InlineData("Fix = sign", "\"Fix = sign\"")]
    public void Csv_text_cells_are_quoted_and_never_a_formula(string text, string expected)
    {
        var csv = new CsvWriter();
        csv.WriteRow(text, 5, null, 0.5m);
        Assert.Equal(expected + ",5,,0.5\r\n", csv.ToString());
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
        Assert.Equal(365, maxRes.GetProperty("days").GetInt32());
    }

    [Fact]
    public async Task A_quota_that_arrives_before_the_first_look_at_the_cli_is_kept()
    {
        await using var env = await CreateEnvAsync();
        var db = env.Host.App.Services.GetRequiredService<SqliteDatabase>();
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("DELETE FROM providers WHERE kind = 'codex'", transaction: tx)));

        await env.Host.App.Services.GetRequiredService<IProviderRegistry>().ReportQuotaAsync(ProviderKind.Codex, new ProviderQuotaDto(
            [new QuotaWindowDto("5h", 42, FixedNow.AddHours(2).ToUnixTimeMilliseconds(), false)], false, null, false, "pro", FixedNow.ToUnixTimeMilliseconds()));

        var quota = (await env.GetUsageAsync()).GetProperty("quotas").EnumerateArray()
            .Single(q => q.GetProperty("provider").GetString() == "codex").GetProperty("quota");
        Assert.Equal(42, quota.GetProperty("windows")[0].GetProperty("usedPercent").GetDouble());
    }

    [Fact]
    public async Task GetUsage_aggregates_structured_sessions_claude_only_cost_deltas_live_counts_and_quotas()
    {
        await using var env = await CreateEnvAsync();

        var t1 = await env.InsertTicketAsync("t1", "SHOP-1054", "Add usage endpoint");
        var t2 = await env.InsertTicketAsync("t2", "SHOP-1053", "Review terminal lease");

        // Today: Claude Code (2 turns via session_events) + Codex (1 turn via usage_json)
        await env.InsertSessionAsync(
            "s-claude-today",
            t1,
            "claudeCode",
            "claude-sonnet-5-6",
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
            "claude-sonnet-5-6",
            "completed",
            "cli-claude-3d",
            """{"usage":{"input_tokens":1000,"output_tokens":500},"costUsd":2.50}""",
            FixedNow.AddDays(-3));

        // 10 days ago (inside previous 7 days): Claude Code (2000 tokens, cost must NOT appear in 7-day reported cost)
        await env.InsertSessionAsync(
            "s-claude-10d",
            t1,
            "claudeCode",
            "claude-opus-5-6",
            "completed",
            "cli-claude-10d",
            """{"usage":{"input_tokens":1500,"output_tokens":500},"costUsd":9.99}""",
            FixedNow.AddDays(-10));

        // Live sessions: 1 running + 1 queued + 1 awaitingApproval; terminals: 2 running + 1 waiting
        await env.InsertSessionAsync("s-live-run", t1, "claudeCode", "claude-sonnet-5-6", "running", null, null, FixedNow);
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
        Assert.Equal("claude-sonnet-5-6", todayClaude.GetProperty("model").GetString());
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
        Assert.Equal("SHOP-1054", byTicket[0].GetProperty("ticketKey").GetString());
        Assert.Equal("claude-sonnet-5-6", byTicket[0].GetProperty("model").GetString());
        Assert.Equal(3, byTicket[0].GetProperty("turns").GetInt32());
        Assert.Equal(3000, byTicket[0].GetProperty("inputTokens").GetInt64());
        Assert.Equal(1200, byTicket[0].GetProperty("outputTokens").GetInt64());
        Assert.Equal(4.50m, byTicket[0].GetProperty("reportedCostUsd").GetDecimal());

        Assert.Equal("SHOP-1053", byTicket[1].GetProperty("ticketKey").GetString());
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

        var t1 = await env.InsertTicketAsync("t-term-1", "SHOP-3001", "Terminal Claude run");
        var t2 = await env.InsertTicketAsync("t-term-2", "SHOP-3002", "Terminal Codex run");

        var claudeSessionId = "11111111-1111-1111-1111-111111111111";
        var claudeSlugDir = Path.Combine(env.ClaudeProjectsDir.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.WorkspaceDir.Path));
        Directory.CreateDirectory(claudeSlugDir);
        var claudeLogPath = Path.Combine(claudeSlugDir, claudeSessionId + ".jsonl");

        // Claude writes 3 assistant lines for the SAME message.id (thinking/text/tool_use blocks) -> must count ONCE!
        var claudeLines = new[]
        {
            """{"type":"assistant","timestamp":"2026-12-18T10:00:00Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_dup_1","model":"claude-opus-5-6","usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":2000,"output_tokens":300}}}""",
            """{"type":"assistant","timestamp":"2026-12-18T10:00:01Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_dup_1","model":"claude-opus-5-6","usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":2000,"output_tokens":300}}}""",
            """{"type":"assistant","timestamp":"2026-12-18T10:00:02Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_dup_1","model":"claude-opus-5-6","usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":2000,"output_tokens":300}}}""",
            """{"type":"assistant","timestamp":"2026-12-18T10:05:00Z","sessionId":"11111111-1111-1111-1111-111111111111","message":{"id":"msg_2","model":"claude-opus-5-6","usage":{"input_tokens":50,"cache_creation_input_tokens":0,"cache_read_input_tokens":950,"output_tokens":200}}}""",
            """{"type":"cost-state","sessionId":"11111111-1111-1111-1111-111111111111","totalCostUSD":3.45}""",
        };
        await File.WriteAllLinesAsync(claudeLogPath, claudeLines);

        var codexSessionId = "22222222-2222-2222-2222-222222222222";
        var codexSubDir = Path.Combine(env.CodexSessionsPath, "2026", "12", "18");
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
            "term-1", env.ProjectId, t1, "SHOP-3001", ProviderKind.ClaudeCode, "claude-opus-5-6",
            claudeSessionId, null, env.WorkspaceDir.Path, null, "exited",
            FixedNow.AddHours(-2).ToUnixTimeMilliseconds(), FixedNow.AddHours(-2).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds()));
        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-2", env.ProjectId, t2, "SHOP-3002", ProviderKind.Codex, "gpt-6-luna",
            codexSessionId, null, env.WorkspaceDir.Path, env.CodexSessionsDir.Path, "exited",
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
        var codexRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "SHOP-3002");
        Assert.Equal(2, codexRow.GetProperty("turns").GetInt32());
        Assert.Equal(15000, codexRow.GetProperty("inputTokens").GetInt64());
        Assert.Equal(500, codexRow.GetProperty("outputTokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, codexRow.GetProperty("reportedCostUsd").ValueKind);

        var claudeRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "SHOP-3001");
        Assert.Equal(2, claudeRow.GetProperty("turns").GetInt32());
        Assert.Equal(4010, claudeRow.GetProperty("inputTokens").GetInt64());
        Assert.Equal(500, claudeRow.GetProperty("outputTokens").GetInt64());
        Assert.Equal(3.45m, claudeRow.GetProperty("reportedCostUsd").GetDecimal());
    }

    [Fact]
    public async Task GetUsage_deduplicates_structured_session_resumed_in_terminal_by_cli_session_id()
    {
        await using var env = await CreateEnvAsync();

        var t1 = await env.InsertTicketAsync("t-res-1", "SHOP-4001", "Resumed Claude session");
        var t2 = await env.InsertTicketAsync("t-res-2", "SHOP-4002", "Resumed Codex session");

        var claudeCliId = "33333333-3333-3333-3333-333333333333";
        var codexCliId = "44444444-4444-4444-4444-444444444444";

        // Original structured turns saved in SQLite
        await env.InsertSessionAsync(
            "s-claude-struct",
            t1,
            "claudeCode",
            "claude-sonnet-5-6",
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
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T09:00:00Z","sessionId":"{{{{claudeCliId}}}}","message":{"id":"m1","model":"claude-sonnet-5-6","usage":{"input_tokens":1000,"output_tokens":200}}}""",
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T11:00:00Z","sessionId":"{{{{claudeCliId}}}}","message":{"id":"m2","model":"claude-sonnet-5-6","usage":{"input_tokens":2000,"output_tokens":300}}}""",
            $$"""{"type":"cost-state","sessionId":"{{claudeCliId}}","totalCostUSD":1.20}""",
        ]);

        var codexSubDir = Path.Combine(env.CodexSessionsPath, "2026", "12", "18");
        Directory.CreateDirectory(codexSubDir);
        await File.WriteAllLinesAsync(Path.Combine(codexSubDir, $"rollout-2026-12-18T09-00-00-{codexCliId}.jsonl"),
        [
            $$$"""{"timestamp":"2026-12-18T09:00:00Z","type":"session_meta","payload":{"id":"{{{codexCliId}}}","cwd":"{{{env.WorkspaceDir.Path.Replace("\\", "\\\\")}}}"}}""",
            """{"timestamp":"2026-12-18T09:00:01Z","type":"turn_context","payload":{"model":"gpt-6.2-sol"}}""",
            """{"timestamp":"2026-12-18T09:00:05Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":4000,"output_tokens":100,"total_tokens":4100}}}}""",
            """{"timestamp":"2026-12-18T11:00:05Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":7000,"output_tokens":350,"total_tokens":7350}}}}""",
        ]);

        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-res-1", env.ProjectId, t1, "SHOP-4001", ProviderKind.ClaudeCode, "claude-sonnet-5-6",
            claudeCliId, "s-claude-struct", env.WorkspaceDir.Path, null, "exited",
            FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddMinutes(-30).ToUnixTimeMilliseconds()));
        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-res-2", env.ProjectId, t2, "SHOP-4002", ProviderKind.Codex, "gpt-6.2-sol",
            codexCliId, "s-codex-struct", env.WorkspaceDir.Path, null, "exited",
            FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddMinutes(-30).ToUnixTimeMilliseconds()));

        var res = await env.GetUsageAsync("?days=7");
        var byTicket = res.GetProperty("byTicket").EnumerateArray().ToList();

        // Claude: turn1 (1200) + turn2 (2300) = 3500 tokens, 2 turns, $1.20 (NEVER 3 turns / 4700 tokens / $1.70!)
        var claudeRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "SHOP-4001");
        Assert.Equal(2, claudeRow.GetProperty("turns").GetInt32());
        Assert.Equal(3000, claudeRow.GetProperty("inputTokens").GetInt64());
        Assert.Equal(500, claudeRow.GetProperty("outputTokens").GetInt64());
        Assert.Equal(1.20m, claudeRow.GetProperty("reportedCostUsd").GetDecimal());

        // Codex: turn1 (4100) + turn2 (3250) = 7350 tokens, 2 turns (NEVER 3 turns / 11450 tokens!)
        var codexRow = byTicket.Single(r => r.GetProperty("ticketKey").GetString() == "SHOP-4002");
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
        await env.InsertTicketAsync("t-wt-1", "SHOP-5001", "Worktree terminal history");

        var repoFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(env.WorkspaceDir.Path));
        var siblingWorktreesRoot = Path.Combine(Path.GetDirectoryName(repoFull)!, Path.GetFileName(repoFull) + ".worktrees");
        var ticketWorktree = Path.Combine(siblingWorktreesRoot, "SHOP-5001");
        Directory.CreateDirectory(ticketWorktree);

        try
        {
            var sessionId = "55555555-5555-5555-5555-555555555555";
            var claudeSlugDir = Path.Combine(env.ClaudeProjectsDir.Path, SessionLogLocator.ClaudeWorkspaceSlug(ticketWorktree));
            Directory.CreateDirectory(claudeSlugDir);
            var logPath = Path.Combine(claudeSlugDir, sessionId + ".jsonl");
            await File.WriteAllLinesAsync(logPath,
            [
                $$$$"""{"type":"assistant","timestamp":"2026-12-18T08:00:00Z","sessionId":"{{{{sessionId}}}}","message":{"id":"m_hist_1","model":"claude-sonnet-5-6","usage":{"input_tokens":800,"output_tokens":200}}}""",
                $$"""{"type":"cost-state","sessionId":"{{sessionId}}","totalCostUSD":0.42}""",
            ]);
            File.SetLastWriteTimeUtc(logPath, FixedNow.UtcDateTime);

            // ITerminalUsageSource is empty (simulating post-restart in-memory state); workspace scan must still find it.
            var res = await env.GetUsageAsync("?days=7");
            var row = Assert.Single(res.GetProperty("byTicket").EnumerateArray());
            Assert.Equal("SHOP-5001", row.GetProperty("ticketKey").GetString());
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
    public void ClaudeWorkspaceSlug_encodes_paths_consistently()
    {
        var slug = SessionLogLocator.ClaudeWorkspaceSlug(TestOs.Rooted(@"C:\Users\dev\repo.worktrees\SHOP-1054\"));
        Assert.Equal((OperatingSystem.IsWindows() ? "C-" : "") + "-Users-dev-repo-worktrees-SHOP-1054", slug);
    }

    [Fact]
    public void ModelPricing_estimates_known_models_and_returns_null_for_unknown()
    {
        // Claude Sonnet 4.6: 1M uncached input ($3) + 1M cache read ($0.30) + 1M cache create ($3.75) + 1M output ($15) = $22.05
        var claudeCost = ModelPricing.EstimateCostUsd("claude-sonnet-4-6", new(3_000_000, 1_000_000, 1_000_000, 1_000_000), FixedNow, 0);
        Assert.Equal(22.05m, claudeCost);

        // Codex gpt-5.2-codex: 600k uncached ($1.05) + 400k cached ($0.07) + 100k output ($1.40) = $2.52
        var codexCost = ModelPricing.EstimateCostUsd("gpt-5.2-codex", new(1_000_000, 100_000, 400_000, 0), FixedNow, 0);
        Assert.Equal(2.52m, codexCost);

        // Gemini 2.5 Pro: 500k uncached ($0.625) + 500k cached ($0.0625) + 100k output ($1.00) = $1.6875
        var geminiCost = ModelPricing.EstimateCostUsd("gemini-2.5-pro", new(1_000_000, 100_000, 500_000, 0),
            new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero), 0);
        Assert.Equal(0.7875m, ModelPricing.EstimateCostUsd("gemini-2.5-pro", new(1_000_000, 100_000, 500_000, 0),
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 0));
        Assert.Equal(1.6875m, geminiCost);

        Assert.Equal(8m, ModelPricing.EstimateCostUsd("gpt-6.3-astra", new(1_000_000, 0), FixedNow, 272_000));
        Assert.Equal(16m, ModelPricing.EstimateCostUsd("gpt-6.3-astra", new(1_000_000, 0), FixedNow, 272_001));
        Assert.Empty(StructuredUsageParser.NormalizeModel("<synthetic>"));

        // Unknown models must honestly return null.
        Assert.Null(ModelPricing.EstimateCostUsd("unknown-future-model", new(10_000, 1_000), FixedNow, 0));
        Assert.Null(ModelPricing.EstimateCostUsd("", new(10_000, 1_000), FixedNow, 0));
        Assert.Equal("reported", ModelPricing.ResolveCostSource(true, false));
        Assert.Equal("estimated", ModelPricing.ResolveCostSource(false, true));
        Assert.Equal("mixed", ModelPricing.ResolveCostSource(true, true));
        Assert.Equal("none", ModelPricing.ResolveCostSource(false, false));
    }

    [Fact]
    public async Task Usage_turns_table_indexes_idempotently_and_caches_file_checkpoints()
    {
        await using var env = await CreateEnvAsync();
        var t1 = await env.InsertTicketAsync("t-idx-1", "SHOP-6001", "Idempotent indexing");

        var claudeSessionId = "66666666-6666-6666-6666-666666666666";
        var slugDir = Path.Combine(env.ClaudeProjectsDir.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.WorkspaceDir.Path));
        Directory.CreateDirectory(slugDir);
        var logPath = Path.Combine(slugDir, claudeSessionId + ".jsonl");
        await File.WriteAllLinesAsync(logPath,
        [
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T10:00:00Z","sessionId":"{{{{claudeSessionId}}}}","message":{"id":"m_idx_1","model":"claude-sonnet-4-6","usage":{"input_tokens":200,"cache_read_input_tokens":800,"cache_creation_input_tokens":0,"output_tokens":100}}}""",
        ]);

        env.Terminals.Descriptors.Add(new UsageTerminalDescriptor(
            "term-idx-1", env.ProjectId, t1, "SHOP-6001", ProviderKind.ClaudeCode, "claude-sonnet-4-6",
            claudeSessionId, null, env.WorkspaceDir.Path, null, "exited",
            FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddHours(-1).ToUnixTimeMilliseconds(), FixedNow.AddMinutes(-30).ToUnixTimeMilliseconds()));

        var first = await env.GetUsageAsync("?days=7");
        var second = await env.GetUsageAsync("?days=7");
        Assert.Equal(1100, first.GetProperty("summary").GetProperty("tokensToday").GetInt64());
        Assert.Equal(1100, second.GetProperty("summary").GetProperty("tokensToday").GetInt64());

        await using (var c = await env.Db.OpenReadAsync())
        {
            Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM usage_turns"));
            Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM usage_log_checkpoints"));
        }

        // Appending a second turn changes file size -> checkpoint invalidates and only new turn is added.
        await File.AppendAllLinesAsync(logPath,
        [
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T10:05:00Z","sessionId":"{{{{claudeSessionId}}}}","message":{"id":"m_idx_2","model":"claude-sonnet-4-6","usage":{"input_tokens":500,"cache_read_input_tokens":500,"cache_creation_input_tokens":0,"output_tokens":250}}}""",
        ]);

        var third = await env.GetUsageAsync("?days=7");
        Assert.Equal(2350, third.GetProperty("summary").GetProperty("tokensToday").GetInt64());
        await using (var c = await env.Db.OpenReadAsync())
        {
            Assert.Equal(2, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM usage_turns"));
        }
    }

    [Fact]
    public async Task Session_and_ticket_stats_endpoints_compute_speed_ttft_cache_subagents_and_honest_nulls()
    {
        await using var env = await CreateEnvAsync();
        var t1 = await env.InsertTicketAsync("t-stats-1", "SHOP-7001", "Telemetry stats popover");
        var t2 = await env.InsertTicketAsync("t-stats-2", "SHOP-7002", "Missing timestamps");

        var start1 = FixedNow.AddMinutes(-10).ToUnixTimeMilliseconds();
        var firstTok1 = start1 + 1_000;
        var end1 = start1 + 3_000; // 2000ms decode for 400 output tokens = 200 tok/s
        var start2 = FixedNow.AddMinutes(-5).ToUnixTimeMilliseconds();
        var firstTok2 = start2 + 2_000;
        var end2 = start2 + 4_000; // 2000ms decode for 200 output tokens = 100 tok/s

        var claudeCliId = "77777777-7777-7777-7777-777777777777";
        await env.Db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, model, mode, workspace_path, cli_session_id,
                                           status, last_seq, usage_json, created_at, queued_at, started_at, ended_at)
                VALUES ('s-stats-1', @project, @ticket, 'claudeCode', 'claude-sonnet-4-6', 'write', @ws, @cli,
                        'running', 4, NULL, @s1, @s1, @s1, NULL)
                """,
                new
                {
                    project = env.ProjectId,
                    ticket = t1,
                    ws = env.WorkspaceDir.Path,
                    cli = claudeCliId,
                    s1 = start1,
                },
                tx));

            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO session_events(session_id, seq, type, payload_json, at) VALUES
                    ('s-stats-1', 1, 'toolStarted', '{"callId":"c1","name":"Read"}', @tStart),
                    ('s-stats-1', 2, 'toolCompleted', '{"callId":"c1","isError":false}', @tEnd),
                    ('s-stats-1', 3, 'turnCompleted', @p1, @e1),
                    ('s-stats-1', 4, 'turnCompleted', @p2, @e2)
                """,
                new
                {
                    tStart = start1 + 100,
                    tEnd = start1 + 600,
                    p1 = $$$"""{"status":"completed","outcomeStatus":"ok","startedAtMs":{{{start1}}},"firstTokenAtMs":{{{firstTok1}}},"endedAtMs":{{{end1}}},"modelMs":2500,"toolMs":500,"toolCalls":1,"model":"claude-sonnet-4-6","usage":{"usage":{"input_tokens":100,"cache_read_input_tokens":800,"cache_creation_input_tokens":100,"output_tokens":400},"costUsd":0.25}}""",
                    e1 = end1,
                    p2 = $$$"""{"status":"completed","outcomeStatus":"ok","startedAtMs":{{{start2}}},"firstTokenAtMs":{{{firstTok2}}},"endedAtMs":{{{end2}}},"modelMs":2000,"toolCalls":0,"model":"claude-sonnet-4-6","usage":{"usage":{"input_tokens":50,"cache_read_input_tokens":950,"cache_creation_input_tokens":0,"output_tokens":200},"costUsd":0.15}}""",
                    e2 = end2,
                },
                tx));
        });

        // Add a Claude subagent transcript under <cliSessionId>/subagents/agent-1.jsonl.
        var slugDir = Path.Combine(env.ClaudeProjectsDir.Path, SessionLogLocator.ClaudeWorkspaceSlug(env.WorkspaceDir.Path));
        var subDir = Path.Combine(slugDir, claudeCliId, "subagents");
        Directory.CreateDirectory(subDir);
        await File.WriteAllLinesAsync(Path.Combine(slugDir, claudeCliId + ".jsonl"),
        [
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T11:50:00Z","sessionId":"{{{{claudeCliId}}}}","message":{"id":"main_1","model":"claude-sonnet-4-6","usage":{"input_tokens":100,"output_tokens":50}}}""",
        ]);
        await File.WriteAllLinesAsync(Path.Combine(subDir, "agent-1.jsonl"),
        [
            $$$$"""{"type":"assistant","timestamp":"2026-12-18T11:51:00Z","sessionId":"{{{{claudeCliId}}}}","message":{"id":"sub_1","model":"claude-sonnet-4-6","usage":{"input_tokens":100,"cache_read_input_tokens":900,"cache_creation_input_tokens":0,"output_tokens":300},"content":[{"type":"tool_use","id":"tu1","name":"Grep"}]},"costUSD":0.08}""",
        ]);

        var (sessionStatus, sessionStats) = await env.GetJsonAsync("/api/sessions/s-stats-1/stats");
        Assert.Equal(HttpStatusCode.OK, sessionStatus);
        Assert.Equal(2, sessionStats.GetProperty("turns").GetInt32());
        Assert.Equal(3, sessionStats.GetProperty("steps").GetInt32());
        Assert.Equal("claude-sonnet-4-6", sessionStats.GetProperty("actualModel").GetString());
        Assert.Equal("claudeCode", sessionStats.GetProperty("provider").GetString());
        Assert.Equal(2000, sessionStats.GetProperty("inputTokens").GetInt64());
        Assert.Equal(600, sessionStats.GetProperty("outputTokens").GetInt64());
        Assert.Equal(1750, sessionStats.GetProperty("cacheReadTokens").GetInt64());
        Assert.Equal(100, sessionStats.GetProperty("cacheCreationTokens").GetInt64());
        Assert.Equal(2600, sessionStats.GetProperty("totalTokens").GetInt64());
        Assert.Equal(0.40m, sessionStats.GetProperty("apiEquivalentUsd").GetDecimal());
        Assert.Equal("reported", sessionStats.GetProperty("costSource").GetString());
        Assert.Equal(87.5, sessionStats.GetProperty("cacheHitPercent").GetDouble());
        Assert.Equal(4500, sessionStats.GetProperty("modelTimeMs").GetInt64());
        Assert.Equal(500, sessionStats.GetProperty("toolTimeMs").GetInt64());
        Assert.Equal(1500, sessionStats.GetProperty("firstTokenLatencyMs").GetInt64());
        Assert.Equal(2000, sessionStats.GetProperty("latestTtftMs").GetInt64());
        Assert.Equal(200, sessionStats.GetProperty("latestOutputTokens").GetInt64());
        Assert.True(sessionStats.GetProperty("avgSpeedTokPerSec").GetDouble() > 0);
        Assert.True(sessionStats.GetProperty("peakSpeedTokPerSec").GetDouble() >= sessionStats.GetProperty("avgSpeedTokPerSec").GetDouble());
        Assert.Equal("stream", sessionStats.GetProperty("streamMode").GetString());
        Assert.Equal(2, sessionStats.GetProperty("recentTurns").GetArrayLength());

        // Subagent aggregation.
        Assert.Equal(1, sessionStats.GetProperty("subagentCount").GetInt32());
        Assert.Equal(1300, sessionStats.GetProperty("subagentTokens").GetInt64());
        Assert.Equal(3900, sessionStats.GetProperty("combinedTotalTokens").GetInt64());
        Assert.Equal(3, sessionStats.GetProperty("requestCount").GetInt32());
        Assert.Equal(2, sessionStats.GetProperty("toolCallCount").GetInt32());
        Assert.Equal(90.0, sessionStats.GetProperty("subagentCacheHitPercent").GetDouble());
        Assert.Equal(0.08m, sessionStats.GetProperty("subagentEstCostUsd").GetDecimal());
        Assert.Equal(0.48m, sessionStats.GetProperty("combinedEstCostUsd").GetDecimal());

        var (ticketStatus, ticketStats) = await env.GetJsonAsync($"/api/tickets/{t1}/stats");
        Assert.Equal(HttpStatusCode.OK, ticketStatus);
        Assert.Equal(2600, ticketStats.GetProperty("totalTokens").GetInt64());
        Assert.Equal(1300, ticketStats.GetProperty("subagentTokens").GetInt64());
        Assert.Equal(3900, ticketStats.GetProperty("combinedTotalTokens").GetInt64());

        // Session with NO timestamps and unknown model must keep speed, TTFT, modelTime, and cost explicitly null.
        await env.InsertSessionAsync(
            "s-stats-notime",
            t2,
            "codex",
            "unknown-codex-model",
            "completed",
            null,
            """{"total":{"inputTokens":1000,"cachedInputTokens":250,"outputTokens":100,"totalTokens":1100}}""",
            FixedNow.AddMinutes(-2));

        var (noTimeStatus, noTimeStats) = await env.GetJsonAsync("/api/sessions/s-stats-notime/stats");
        Assert.Equal(HttpStatusCode.OK, noTimeStatus);
        Assert.Equal(JsonValueKind.Null, noTimeStats.GetProperty("avgSpeedTokPerSec").ValueKind);
        Assert.Equal(JsonValueKind.Null, noTimeStats.GetProperty("peakSpeedTokPerSec").ValueKind);
        Assert.Equal(JsonValueKind.Null, noTimeStats.GetProperty("latestSpeedTokPerSec").ValueKind);
        Assert.Equal(JsonValueKind.Null, noTimeStats.GetProperty("latestTtftMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, noTimeStats.GetProperty("firstTokenLatencyMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, noTimeStats.GetProperty("modelTimeMs").ValueKind);
        Assert.Equal(JsonValueKind.Null, noTimeStats.GetProperty("apiEquivalentUsd").ValueKind);
        Assert.Equal("none", noTimeStats.GetProperty("costSource").GetString());
        Assert.Equal(25.0, noTimeStats.GetProperty("cacheHitPercent").GetDouble());

        // Missing session/ticket returns 404.
        var (missingSessionStatus, _) = await env.GetJsonAsync("/api/sessions/does-not-exist/stats");
        Assert.Equal(HttpStatusCode.NotFound, missingSessionStatus);
        var (missingTicketStatus, _) = await env.GetJsonAsync("/api/tickets/does-not-exist/stats");
        Assert.Equal(HttpStatusCode.NotFound, missingTicketStatus);
    }

    [Fact]
    public async Task GetUsage_returns_powertools_overview_heatmap_model_health_errors_project_and_filters()
    {
        await using var env = await CreateEnvAsync();
        var t1 = await env.InsertTicketAsync("t-pt-1", "SHOP-8001", "Powertools dashboard");

        await env.Db.WriteAsync(async (c, tx) =>
        {
            var ts1 = FixedNow.AddHours(-3).ToUnixTimeMilliseconds();
            var ts2 = FixedNow.AddHours(-2).ToUnixTimeMilliseconds();
            var ts3 = FixedNow.AddHours(-1).ToUnixTimeMilliseconds();

            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO agent_sessions(id, project_id, ticket_id, provider_kind, model, mode, workspace_path,
                                           status, last_seq, created_at, queued_at, started_at, ended_at)
                VALUES
                    ('s-pt-claude', @project, @ticket, 'claudeCode', 'claude-sonnet-4-6', 'write', @ws, 'completed', 2, @ts1, @ts1, @ts1, @ts2),
                    ('s-pt-codex',  @project, @ticket, 'codex',      'gpt-5.2-codex',     'write', @ws, 'failed',    1, @ts3, @ts3, @ts3, @ts3)
                """,
                new
                {
                    project = env.ProjectId,
                    ticket = t1,
                    ws = env.WorkspaceDir.Path,
                    ts1,
                    ts2,
                    ts3,
                },
                tx));

            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO session_events(session_id, seq, type, payload_json, at) VALUES
                    ('s-pt-claude', 1, 'turnCompleted', @okPayload, @ts1),
                    ('s-pt-claude', 2, 'turnCompleted', @rlPayload, @ts2),
                    ('s-pt-codex',  1, 'turnCompleted', @codexPayload, @ts3)
                """,
                new
                {
                    ts1,
                    ts2,
                    ts3,
                    okPayload = """{"status":"completed","outcomeStatus":"ok","usage":{"usage":{"input_tokens":500,"cache_read_input_tokens":500,"output_tokens":200},"costUsd":0.50}}""",
                    rlPayload = """{"status":"failed","outcomeStatus":"rate_limited","code":"rate_limited","errorCode":"rate_limited"}""",
                    codexPayload = """{"status":"completed","outcomeStatus":"ok","usage":{"total":{"inputTokens":2000,"cachedInputTokens":1000,"outputTokens":500,"totalTokens":2500}}}""",
                },
                tx));
        });

        var allRes = await env.GetUsageAsync("?period=7d&tzOffsetMinutes=0");
        var overview = allRes.GetProperty("overview");
        Assert.Equal(3, overview.GetProperty("requestCount").GetInt32());
        Assert.Equal(2, overview.GetProperty("successCount").GetInt32());
        Assert.Equal(1, overview.GetProperty("errorCount").GetInt32());
        Assert.Equal(3700, overview.GetProperty("totalTokens").GetInt64());
        Assert.Equal(3000, overview.GetProperty("inputTokens").GetInt64());
        Assert.Equal(700, overview.GetProperty("outputTokens").GetInt64());
        Assert.Equal(1500, overview.GetProperty("cacheReadTokens").GetInt64());
        Assert.Equal(50.0, overview.GetProperty("cacheHitPercent").GetDouble());
        Assert.Equal(2, overview.GetProperty("pricedRequests").GetInt32());
        Assert.Equal(0.50m, overview.GetProperty("reportedCostUsd").GetDecimal());
        Assert.True(overview.GetProperty("estimatedCostUsd").GetDecimal() > 0m);
        Assert.True(overview.GetProperty("totalCostUsd").GetDecimal() > 0.50m);
        Assert.Equal(24, overview.GetProperty("requestSparkline").GetArrayLength());

        Assert.NotEmpty(allRes.GetProperty("heatmap").EnumerateArray());
        Assert.Equal(2, allRes.GetProperty("modelHealth").GetArrayLength());
        var claudeHealth = allRes.GetProperty("modelHealth").EnumerateArray()
            .Single(m => m.GetProperty("provider").GetString() == "claudeCode");
        Assert.Equal(50.0, claudeHealth.GetProperty("successRate").GetDouble());

        Assert.Equal(2, allRes.GetProperty("byModel").GetArrayLength());
        var projectRow = Assert.Single(allRes.GetProperty("byProject").EnumerateArray());
        Assert.Equal("demo-repo", projectRow.GetProperty("projectName").GetString());
        Assert.Equal(1, projectRow.GetProperty("ticketCount").GetInt32());

        Assert.Equal(3, allRes.GetProperty("recentRequests").GetArrayLength());
        Assert.All(allRes.GetProperty("recentRequests").EnumerateArray(),
            row => Assert.Equal("SHOP-8001", row.GetProperty("ticketKey").GetString()));
        var errRow = Assert.Single(allRes.GetProperty("recentErrors").EnumerateArray());
        Assert.Equal("rate_limited", errRow.GetProperty("status").GetString());
        Assert.Equal("rate_limited", errRow.GetProperty("errorCode").GetString());

        // Provider filter restricts overview, byModel, and recentRequests cleanly.
        var codexOnly = await env.GetUsageAsync("?period=7d&provider=codex");
        Assert.Equal(1, codexOnly.GetProperty("overview").GetProperty("requestCount").GetInt32());
        Assert.Equal("codex", Assert.Single(codexOnly.GetProperty("byModel").EnumerateArray()).GetProperty("provider").GetString());
    }

    [Fact]
    public async Task A_turn_that_failed_before_a_model_ran_is_a_failure_and_not_a_model()
    {
        await using var env = await CreateEnvAsync();
        var ticketId = await env.InsertTicketAsync("t-fail-1", "SHOP-8020", "Expired sign-in");
        await env.InsertSessionAsync(
            "s-fail-1",
            ticketId,
            "claudeCode",
            null,
            "failed",
            null,
            null,
            FixedNow.AddHours(-1));
        await env.Db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO session_events(session_id, seq, type, payload_json, at) VALUES ('s-fail-1', 1, 'turnCompleted', @payload, @at)",
            new
            {
                payload = """{"status":"failed","outcomeStatus":"error","code":"auth_expired","errorCode":"auth_expired"}""",
                at = FixedNow.AddHours(-1).ToUnixTimeMilliseconds(),
            },
            tx)));

        var usage = await env.GetUsageAsync("?period=7d&tzOffsetMinutes=0");

        Assert.Empty(usage.GetProperty("byModel").EnumerateArray());
        Assert.Empty(usage.GetProperty("modelHealth").EnumerateArray());
        Assert.Equal(1, usage.GetProperty("overview").GetProperty("errorCount").GetInt32());
        var failure = Assert.Single(usage.GetProperty("failures").EnumerateArray());
        Assert.Equal("auth_expired", failure.GetProperty("reason").GetString());
        Assert.Equal(1, failure.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, failure.GetProperty("model").ValueKind);
        Assert.Equal("Not started", Assert.Single(usage.GetProperty("recentErrors").EnumerateArray()).GetProperty("model").GetString());
    }

    [Fact]
    public async Task GetUsage_applies_local_minus_utc_tzOffsetMinutes_for_positive_and_negative_offsets()
    {
        await using var env = await CreateEnvAsync();
        var ticketId = await env.InsertTicketAsync("t-tz-1", "SHOP-8050", "Timezone boundary check");

        // FixedNow is 2026-12-18 12:00:00Z.
        // Turn A (2026-12-17 18:00:00Z): 2026-12-18 01:00 in UTC+7 (+420), 2026-12-17 13:00 in UTC-5 (-300).
        // Turn B (2026-12-18 02:00:00Z): 2026-12-18 09:00 in UTC+7 (+420), 2026-12-17 21:00 in UTC-5 (-300).
        // Turn C (2026-12-18 08:00:00Z): 2026-12-18 15:00 in UTC+7 (+420), 2026-12-18 03:00 in UTC-5 (-300).
        await env.InsertSessionAsync(
            "s-tz-a",
            ticketId,
            "claudeCode",
            "claude-sonnet-4-6",
            "completed",
            null,
            """{"usage":{"input_tokens":800,"output_tokens":200}}""",
            FixedNow.AddHours(-18));
        await env.InsertSessionAsync(
            "s-tz-b",
            ticketId,
            "claudeCode",
            "claude-sonnet-4-6",
            "completed",
            null,
            """{"usage":{"input_tokens":1600,"output_tokens":400}}""",
            FixedNow.AddHours(-10));
        await env.InsertSessionAsync(
            "s-tz-c",
            ticketId,
            "claudeCode",
            "claude-sonnet-4-6",
            "completed",
            null,
            """{"usage":{"input_tokens":3200,"output_tokens":800}}""",
            FixedNow.AddHours(-4));

        // UTC+7 (local - UTC = +420 minutes): all 3 turns belong to local 2026-12-18.
        var plus7 = await env.GetUsageAsync("?period=7d&tzOffsetMinutes=420");
        Assert.Equal(7000, plus7.GetProperty("summary").GetProperty("tokensToday").GetInt64());
        Assert.Equal(3, plus7.GetProperty("summary").GetProperty("turnsToday").GetInt32());

        var plus7Daily = Assert.Single(plus7.GetProperty("daily").EnumerateArray());
        Assert.Equal("2026-12-18", plus7Daily.GetProperty("day").GetString());
        Assert.Equal(7000, plus7Daily.GetProperty("totalTokens").GetInt64());

        var expectedPlus7StartMs = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.FromMinutes(420)).ToUnixTimeMilliseconds();
        Assert.Equal(expectedPlus7StartMs, plus7.GetProperty("overview").GetProperty("periodStartMs").GetInt64());
        var plus7FirstBucket = plus7.GetProperty("heatmap")[0];
        Assert.Equal(expectedPlus7StartMs, plus7FirstBucket.GetProperty("bucketStartMs").GetInt64());
        Assert.Equal("12/12 00:00", plus7FirstBucket.GetProperty("label").GetString());

        // UTC-5 (local - UTC = -300 minutes): Turns A + B belong to local 2026-12-17, only Turn C belongs to 2026-12-18.
        var minus5 = await env.GetUsageAsync("?period=7d&tzOffsetMinutes=-300");
        Assert.Equal(4000, minus5.GetProperty("summary").GetProperty("tokensToday").GetInt64());
        Assert.Equal(1, minus5.GetProperty("summary").GetProperty("turnsToday").GetInt32());

        var minus5Daily = minus5.GetProperty("daily").EnumerateArray().ToList();
        Assert.Equal(2, minus5Daily.Count);
        Assert.Equal("2026-12-17", minus5Daily[0].GetProperty("day").GetString());
        Assert.Equal(3000, minus5Daily[0].GetProperty("totalTokens").GetInt64());
        Assert.Equal("2026-12-18", minus5Daily[1].GetProperty("day").GetString());
        Assert.Equal(4000, minus5Daily[1].GetProperty("totalTokens").GetInt64());

        var expectedMinus5StartMs = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.FromMinutes(-300)).ToUnixTimeMilliseconds();
        Assert.Equal(expectedMinus5StartMs, minus5.GetProperty("overview").GetProperty("periodStartMs").GetInt64());
        var minus5FirstBucket = minus5.GetProperty("heatmap")[0];
        Assert.Equal(expectedMinus5StartMs, minus5FirstBucket.GetProperty("bucketStartMs").GetInt64());
        Assert.Equal("12/12 00:00", minus5FirstBucket.GetProperty("label").GetString());
    }

    [Fact]
    public async Task GetUsage_for_the_last_24_hours_leaves_out_everything_older_and_has_one_cell_per_hour()
    {
        await using var env = await CreateEnvAsync();
        var ticketId = await env.InsertTicketAsync("t-24h", "SHOP-8060", "Last day");
        foreach (var (id, hoursAgo) in new[] { ("s-old", 25), ("s-first", 23), ("s-last", 1) })
        {
            await env.InsertSessionAsync(id, ticketId, "claudeCode", "claude-sonnet-4-6", "completed", null,
                """{"usage":{"input_tokens":800,"output_tokens":200}}""", FixedNow.AddHours(-hoursAgo));
        }

        // UTC+5:30: the period starts at 17:30 local time, so the first cell is 17:00.
        var usage = await env.GetUsageAsync("?period=24h&days=1&tzOffsetMinutes=330");

        Assert.Equal(1, usage.GetProperty("days").GetInt32());
        var overview = usage.GetProperty("overview");
        Assert.Equal(FixedNow.AddHours(-24).ToUnixTimeMilliseconds(), overview.GetProperty("periodStartMs").GetInt64());
        Assert.Equal(FixedNow.ToUnixTimeMilliseconds(), overview.GetProperty("periodEndMs").GetInt64());
        Assert.Equal(2, overview.GetProperty("requestCount").GetInt32());
        Assert.Equal(2000, overview.GetProperty("totalTokens").GetInt64());
        Assert.Equal(2000, Assert.Single(usage.GetProperty("byTicket").EnumerateArray()).GetProperty("totalTokens").GetInt64());

        var cells = usage.GetProperty("heatmap").EnumerateArray().ToList();
        Assert.Equal(25, cells.Count);
        Assert.Equal("12/17 17:00", cells[0].GetProperty("label").GetString());
        Assert.Equal([1, 23], cells.Select((cell, i) => (cell, i)).Where(x => x.cell.GetProperty("requests").GetInt32() > 0).Select(x => x.i));
    }

    [Fact]
    public async Task Codex_rollout_rate_limits_populate_quota_passively_and_via_quota_refresh_endpoint()
    {
        await using var env = await CreateEnvAsync();

        var codexSessionId = "88888888-8888-8888-8888-888888888888";
        var codexSubDir = Path.Combine(env.CodexSessionsPath, "2026", "12", "18");
        Directory.CreateDirectory(codexSubDir);
        var rolloutPath = Path.Combine(codexSubDir, $"rollout-2026-12-18T11-00-00-{codexSessionId}.jsonl");
        var reset5h = FixedNow.AddHours(3).ToUnixTimeSeconds();
        var reset7d = FixedNow.AddDays(5).ToUnixTimeSeconds();

        await File.WriteAllLinesAsync(rolloutPath,
        [
            $$$"""{"timestamp":"2026-12-18T11:00:00Z","type":"session_meta","payload":{"id":"{{{codexSessionId}}}","cwd":"{{{env.WorkspaceDir.Path.Replace("\\", "\\\\")}}}"}}""",
            """{"timestamp":"2026-12-18T11:00:01Z","type":"turn_context","payload":{"model":"gpt-5.2-codex"}}""",
            $$$$"""{"timestamp":"2026-12-18T11:30:00Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":5000,"cached_input_tokens":2000,"output_tokens":300,"total_tokens":5300}},"rate_limits":{"primary":{"used_percent":34.5,"window_minutes":300,"resets_at":{{{{reset5h}}}}},"secondary":{"used_percent":62.0,"window_minutes":10080,"resets_at":{{{{reset7d}}}}},"plan_type":"plus"}}}""",
        ]);

        // Direct quota refresh endpoint reads Codex rollout rate_limits and persists into providers.quota_json.
        var (refreshStatus, refreshBody) = await env.PostJsonAsync("/api/providers/codex/quota/refresh", env.Csrf);
        Assert.Equal(HttpStatusCode.OK, refreshStatus);
        Assert.Equal("codex", refreshBody.GetProperty("provider").GetString());
        var refreshedQuota = refreshBody.GetProperty("quota");
        Assert.Equal("plus", refreshedQuota.GetProperty("plan").GetString());
        Assert.Equal("5h", refreshedQuota.GetProperty("windows")[0].GetProperty("name").GetString());
        Assert.Equal(34.5, refreshedQuota.GetProperty("windows")[0].GetProperty("usedPercent").GetDouble());
        Assert.Equal("7d", refreshedQuota.GetProperty("windows")[1].GetProperty("name").GetString());
        Assert.Equal(62.0, refreshedQuota.GetProperty("windows")[1].GetProperty("usedPercent").GetDouble());

        // GET /api/usage surfaces quotaSnapshots and aligns period=weekly with the 7d reset timestamp.
        var usageRes = await env.GetUsageAsync("?period=weekly");
        var codexSnap = usageRes.GetProperty("quotaSnapshots").EnumerateArray()
            .Single(s => s.GetProperty("provider").GetString() == "codex");
        Assert.Equal("plus", codexSnap.GetProperty("plan").GetString());
        Assert.Equal(2, codexSnap.GetProperty("windows").GetArrayLength());
        Assert.Equal(reset7d * 1000L, usageRes.GetProperty("overview").GetProperty("periodResetsAtMs").GetInt64());

        // Gemini returns 200 with null quota cleanly; unknown provider returns 404.
        var (geminiStatus, geminiBody) = await env.PostJsonAsync("/api/providers/geminiCli/quota/refresh", env.Csrf);
        Assert.Equal(HttpStatusCode.OK, geminiStatus);
        Assert.Equal(JsonValueKind.Null, geminiBody.GetProperty("quota").ValueKind);

        var (unknownStatus, _) = await env.PostJsonAsync("/api/providers/notAProvider/quota/refresh", env.Csrf);
        Assert.Equal(HttpStatusCode.NotFound, unknownStatus);
    }

    [Fact]
    public void TerminalUsageSourceAdapter_excludes_workspace_shell_terminals()
    {
        var agentTerminal = new TerminalDescriptor(
            "term-agent-1",
            "proj-1",
            "t-1",
            "PROJ-1",
            ProviderKind.ClaudeCode,
            null,
            "sonnet",
            null,
            TerminalRole.Code,
            false,
            TerminalPermissionMode.Default,
            "cli-1",
            null,
            @"C:\repo",
            null,
            TerminalStatus.Exited,
            null,
            null,
            false,
            0,
            null,
            120,
            30,
            1000,
            1000,
            2000)
        {
            Kind = TerminalKind.Agent,
        };
        var shellTerminal = agentTerminal with
        {
            TerminalId = "term-shell-1",
            CliSessionId = null,
            Model = "pwsh",
            Kind = TerminalKind.Shell,
        };

        var adapter = new TerminalUsageSourceAdapter(new ListOnlyTerminalsModule([agentTerminal, shellTerminal]));
        var listed = adapter.ListTerminals();
        var only = Assert.Single(listed);
        Assert.Equal("term-agent-1", only.TerminalId);
    }

    private sealed class ListOnlyTerminalsModule(IReadOnlyList<TerminalDescriptor> items) : ITerminalsModule
    {
        public event Action<TerminalDescriptor>? Changed
        {
            add { }
            remove { }
        }

        public IReadOnlyList<TerminalDescriptor> ListAll(bool includeEnded = true) => items;

        public IReadOnlyList<TerminalDescriptor> ListForProject(string projectId, bool includeEnded = true) => items;

        public IReadOnlyList<TerminalDescriptor> ListForTicket(string ticketId, bool includeEnded = true) => items;

        public Task<TerminalDescriptor> StartAsync(string ticketId, StartTerminalRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task SendInputAsync(string terminalId, string data, CancellationToken ct = default) => throw new NotSupportedException();

        public Task ResizeAsync(string terminalId, int cols, int rows, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<TerminalDescriptor> StopAsync(string terminalId, string? reason = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TerminalDescriptor> HandBackAsync(string terminalId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<TerminalDescriptor?> DismissAsync(string terminalId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<TerminalDescriptor?> ShowAsync(string terminalId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<TerminalDescriptor?> HideAsync(string terminalId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ResumableSessionDto>> ListResumableSessionsAsync(string ticketId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ResumableSessionDto>>([]);

        public (int Active, int Queued) GetLiveCounts() => (0, 0);
    }
}
