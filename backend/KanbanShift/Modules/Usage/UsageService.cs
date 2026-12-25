using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Usage.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Usage;

/// <summary>
/// Serves <c>GET /api/usage</c>, <c>GET /api/sessions/{sessionId}/stats</c>, and <c>GET /api/tickets/{ticketId}/stats</c>
/// by syncing <see cref="UsageIndexer"/> and querying the indexed <c>usage_turns</c> SQLite table (D5, D21).
/// </summary>
internal sealed partial class UsageService(
    SqliteDatabase db,
    UsageIndexer indexer,
    ISessionUsageQuery sessionUsage,
    ISessions sessions,
    IProviderQuotaReader quotas,
    IProjectsFacade projects,
    ITickets tickets,
    ITerminalUsageSource terminals,
    IStepRunHistory stepRuns,
    TimeProvider time) : IUsageService
{
    public const int DefaultDays = 30;
    public const int MinDays = 1;
    public const int MaxDays = 365;
    private const int SparklineBuckets = 24;
    private const int HealthTimelineBuckets = 28;
    private const int RecentTurnLimit = 50;
    private const string NotStarted = "Not started";
    private const int SessionSparklineTurns = 14;

    private sealed record TicketLookup(string Id, string ProjectId, string IssueKey, string Title);

    private sealed record UsageTurnRow(
        string Id,
        string Source_Kind,
        string? Session_Id,
        string? Terminal_Id,
        string? Project_Id,
        string? Ticket_Id,
        string? Ticket_Key,
        string? Cli_Session_Id,
        string? Workflow_Step,
        long Is_Subagent,
        string? Subagent_Id,
        string Provider,
        string Model,
        long Started_At,
        long? First_Token_At,
        long? Ended_At,
        long? Model_Ms,
        long? Tool_Ms,
        string Status,
        string? Error_Code,
        long Input_Tokens,
        long Output_Tokens,
        long Cache_Read_Tokens,
        long Cache_Creation_Tokens,
        long? Context_Used_Tokens,
        long? Context_Window,
        double? Reported_Cost_Usd,
        double? Estimated_Cost_Usd,
        long Tool_Calls)
    {
        public ProviderKind ProviderKind => ProviderWireNames.TryParse(Provider, out var kind) ? kind : ProviderKind.ClaudeCode;

        public long TotalTokens => Input_Tokens + Output_Tokens;

        public decimal? ReportedCost => Reported_Cost_Usd is { } r ? (decimal)r : null;

        public decimal? EstimatedCost => Estimated_Cost_Usd is { } e ? (decimal)e :
            ModelPricing.EstimateCostUsd(Model, new(Input_Tokens, Output_Tokens, Cache_Read_Tokens, Cache_Creation_Tokens),
                DateTimeOffset.FromUnixTimeMilliseconds(Started_At), Context_Used_Tokens ?? 0);
    }

    /// <summary>The indexed turns of one query with everything needed to name and group them.</summary>
    private sealed record UsageData(
        int Days,
        long NowMs,
        TimeSpan TzOffset,
        DateTime TodayLocalDate,
        DateTime DailyStartDate,
        DateTime Last7StartDate,
        DateTime Prev7StartDate,
        long PeriodStartMs,
        long PeriodEndMs,
        long? PeriodResetsAtMs,
        IEnumerable<UsageTurnRow> Rows,
        ILookup<string, StepRunSpan> Runs,
        string Filter,
        object Parameters,
        Dictionary<string, TicketLookup> TicketsById,
        Dictionary<string, string> ProjectNames,
        IReadOnlyList<ProviderQuotaSummaryDto> ProviderQuotas);

    public async Task<UsageResponseDto> GetUsageAsync(UsageQueryOptions query, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        // Start the snapshot after the indexer has committed its changes.
        using var tx = c.BeginTransaction(deferred: true);
        var data = await LoadAsync(c, tx, query, ct).ConfigureAwait(false);
        var sessionCounts = await sessionUsage.GetActivityCountsAsync(ct).ConfigureAwait(false);
        var terminalCounts = terminals.GetLiveCounts();
        var recentRequests = ReadPage(c, tx, data.Filter, data.Parameters, false, data.TicketsById);
        var recentErrors = ReadPage(c, tx, data.Filter, data.Parameters, true, data.TicketsById);
        var totals = c.QuerySingle<PeriodTotals>("""
            SELECT COUNT(*) AS Requests, COUNT(*) FILTER (WHERE status = 'ok') AS Success,
                   COALESCE(SUM(input_tokens), 0) AS Input, COALESCE(SUM(output_tokens), 0) AS Output,
                   COALESCE(SUM(cache_read_tokens), 0) AS CacheRead, COALESCE(SUM(cache_creation_tokens), 0) AS CacheCreation
            FROM usage_turns
            """ + data.Filter + PeriodFilter, data.Parameters, tx);
        return BuildUsageResponse(
            data.Days,
            data.NowMs,
            data.TzOffset,
            data.TodayLocalDate,
            data.DailyStartDate,
            data.Last7StartDate,
            data.Prev7StartDate,
            data.PeriodStartMs,
            data.PeriodEndMs,
            data.PeriodResetsAtMs,
            query.Provider,
            data.Rows,
            data.Runs,
            totals,
            recentRequests,
            recentErrors,
            data.TicketsById,
            data.ProjectNames,
            sessionCounts.Running + terminalCounts.Running,
            sessionCounts.Waiting + terminalCounts.Waiting,
            data.ProviderQuotas);
    }

    private sealed record PeriodTotals(long Requests, long Success, long Input, long Output, long CacheRead, long CacheCreation);
    private const string PeriodFilter = " AND started_at > 0 AND started_at BETWEEN @periodStartMs AND @periodEndMs ";
    private const string SelectTurns = """
        SELECT id, source_kind, session_id, terminal_id, project_id, ticket_id, ticket_key,
               cli_session_id, workflow_step, is_subagent, subagent_id, provider, model,
               started_at, first_token_at, ended_at, model_ms, tool_ms, status, error_code,
               input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens,
               context_used_tokens, context_window, reported_cost_usd, estimated_cost_usd, tool_calls
        FROM usage_turns
        """;

    private static string Filter(string? projectId, string? provider) => " WHERE is_active = 1"
        + (projectId is null ? "" : " AND project_id = @projectId")
        + (provider is null ? "" : " AND provider = @provider");

    private static List<UsageTurnSummaryDto> ReadPage(SqliteConnection c, SqliteTransaction? tx, string filter, object parameters,
        bool errors, Dictionary<string, TicketLookup> ticketsById) =>
        [.. c.Query<UsageTurnRow>(SelectTurns + filter + PeriodFilter + (errors ? " AND status <> 'ok'" : "")
            + " ORDER BY started_at DESC, id DESC LIMIT @limit OFFSET @offset", parameters, tx)
            .Select(row => ToTurnSummary(NormalizeTurn(row, ticketsById)))];

    internal async Task<IReadOnlyList<UsageTurnSummaryDto>> GetPageAsync(long start, long end, int offset, string? projectId,
        ProviderKind? providerKind, bool errors, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var provider = providerKind is { } kind ? ProviderWireNames.ToWireName(kind) : null;
        var rows = ReadPage(c, null, Filter(projectId, provider), new
        {
            projectId,
            provider,
            periodStartMs = start,
            periodEndMs = end,
            limit = RecentTurnLimit,
            offset
        }, errors, []);
        Dictionary<string, TicketLookup> names = new(StringComparer.Ordinal);
        await ResolveMissingTicketsAsync(rows.Select(r => r.TicketId).OfType<string>().Distinct(), names, ct).ConfigureAwait(false);
        return [.. rows.Select(r => r.TicketId is { } id && names.TryGetValue(id, out var ticket) ? r with { TicketKey = ticket.IssueKey } : r)];
    }

    private static UsageTurnRow NormalizeTurn(UsageTurnRow row, Dictionary<string, TicketLookup> ticketsById)
    {
        var key = row.Ticket_Id is { } id && ticketsById.TryGetValue(id, out var ticket) ? ticket.IssueKey : row.Ticket_Key;
        var model = StructuredUsageParser.NormalizeModel(row.Model);
        return model.Length == 0 || key != row.Ticket_Key
            ? row with { Model = model.Length == 0 ? NameWithoutModel(row) : model, Ticket_Key = key }
            : row;
    }

    private async Task<UsageData> LoadAsync(SqliteConnection c, SqliteTransaction tx, UsageQueryOptions query, CancellationToken ct)
    {
        var tzMinutes = Math.Clamp(query.TzOffsetMinutes, -840, 840);
        var tzOffset = TimeSpan.FromMinutes(tzMinutes);
        var now = time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var nowLocal = now.ToOffset(tzOffset);
        var todayLocalDate = nowLocal.Date;

        var providerQuotas = await quotas.ListQuotasAsync(ct).ConfigureAwait(false);
        var (clampedDays, periodStartMs, periodEndMs, periodResetsAtMs, dailyStartDate) =
            ResolvePeriod(query, nowMs, todayLocalDate, tzOffset, providerQuotas);

        var last7StartDate = todayLocalDate.AddDays(-6);
        var prev7StartDate = todayLocalDate.AddDays(-13);
        var prev7StartMs = new DateTimeOffset(prev7StartDate, tzOffset).ToUnixTimeMilliseconds();
        var queryStartMs = Math.Min(periodStartMs, prev7StartMs);

        await indexer.SyncAsync(queryStartMs, ct).ConfigureAwait(false);

        // Refresh quotas once after indexer in case a Codex rollout log passively updated providers.quota_json.
        providerQuotas = await quotas.ListQuotasAsync(ct).ConfigureAwait(false);
        var projectList = await projects.ListAsync(ct).ConfigureAwait(false);
        var projectNames = projectList.ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        var ticketsById = await LoadTicketsByIdAsync(projectList, ct).ConfigureAwait(false);

        var projectFilter = string.IsNullOrWhiteSpace(query.ProjectId) ? null : query.ProjectId.Trim();
        var providerFilter = query.Provider is { } pFilter ? ProviderWireNames.ToWireName(pFilter) : null;

        var filter = Filter(projectFilter, providerFilter);
        var parameters = new
        {
            projectId = projectFilter,
            provider = providerFilter,
            queryStartMs,
            periodStartMs,
            periodEndMs,
            endExclusive = new DateTimeOffset(todayLocalDate.AddDays(1), tzOffset).ToUnixTimeMilliseconds(),
            limit = RecentTurnLimit,
            offset = 0
        };
        var range = filter + " AND started_at >= @queryStartMs AND started_at < @endExclusive";
        var ids = await c.QueryAsync<string>(new CommandDefinition("SELECT DISTINCT ticket_id FROM usage_turns" + range + " AND ticket_id IS NOT NULL",
            parameters, tx, cancellationToken: ct)).ConfigureAwait(false);
        await ResolveMissingTicketsAsync(ids, ticketsById, ct).ConfigureAwait(false);
        var sessionIds = (await c.QueryAsync<string>(new CommandDefinition("SELECT DISTINCT session_id FROM usage_turns" + filter + PeriodFilter
            + " AND session_id IS NOT NULL", parameters, tx, cancellationToken: ct)).ConfigureAwait(false)).AsList();
        var runs = (await stepRuns.ListBySessionsAsync(sessionIds, ct).ConfigureAwait(false)).ToLookup(r => r.SessionId, StringComparer.Ordinal);
        var rows = c.Query<UsageTurnRow>(new CommandDefinition(SelectTurns + range + " ORDER BY started_at, id", parameters, tx,
            flags: CommandFlags.None, cancellationToken: ct)).Select(row => NormalizeTurn(row, ticketsById));

        return new UsageData(
            clampedDays,
            nowMs,
            tzOffset,
            todayLocalDate,
            dailyStartDate,
            last7StartDate,
            prev7StartDate,
            periodStartMs,
            periodEndMs,
            periodResetsAtMs,
            rows,
            runs,
            filter,
            parameters,
            ticketsById,
            projectNames,
            providerQuotas);
    }

    public async Task<SessionStatsDto?> GetSessionStatsAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var sessionDto = await sessions.GetAsync(sessionId, ct).ConfigureAwait(false);
        var sinceMs = sessionDto is not null
            ? Math.Max(0, sessionDto.CreatedAt - 60_000)
            : 0L;
        await indexer.SyncAsync(sinceMs, ct).ConfigureAwait(false);

        List<UsageTurnRow> sessionRows;
        List<UsageTurnRow> subagentRows = [];
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            sessionRows = [.. await c.QueryAsync<UsageTurnRow>(new CommandDefinition(
                """
                SELECT id, source_kind, session_id, terminal_id, project_id, ticket_id, ticket_key,
                       cli_session_id, workflow_step, is_subagent, subagent_id, provider, model,
                       started_at, first_token_at, ended_at, model_ms, tool_ms, status, error_code,
                       input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens,
                       context_used_tokens, context_window, reported_cost_usd, estimated_cost_usd, tool_calls
                FROM usage_turns
                WHERE session_id = @sessionId AND is_subagent = 0
                ORDER BY started_at ASC, id ASC
                """,
                new
                {
                    sessionId,
                },
                cancellationToken: ct)).ConfigureAwait(false)];

            var cliSessionId = sessionDto?.CliSessionId
                ?? sessionRows.Select(r => r.Cli_Session_Id).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

            if (sessionRows.Count == 0 && !string.IsNullOrWhiteSpace(cliSessionId))
            {
                sessionRows = [.. await c.QueryAsync<UsageTurnRow>(new CommandDefinition(
                    """
                    SELECT id, source_kind, session_id, terminal_id, project_id, ticket_id, ticket_key,
                           cli_session_id, workflow_step, is_subagent, subagent_id, provider, model,
                           started_at, first_token_at, ended_at, model_ms, tool_ms, status, error_code,
                           input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens,
                           context_used_tokens, context_window, reported_cost_usd, estimated_cost_usd, tool_calls
                    FROM usage_turns
                    WHERE cli_session_id = @cliSessionId AND is_subagent = 0 AND is_active = 1
                    ORDER BY started_at ASC, id ASC
                    """,
                    new
                    {
                        cliSessionId,
                    },
                    cancellationToken: ct)).ConfigureAwait(false)];
            }

            if (!string.IsNullOrWhiteSpace(cliSessionId))
            {
                subagentRows = [.. await c.QueryAsync<UsageTurnRow>(new CommandDefinition(
                    """
                    SELECT id, source_kind, session_id, terminal_id, project_id, ticket_id, ticket_key,
                           cli_session_id, workflow_step, is_subagent, subagent_id, provider, model,
                           started_at, first_token_at, ended_at, model_ms, tool_ms, status, error_code,
                           input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens,
                           context_used_tokens, context_window, reported_cost_usd, estimated_cost_usd, tool_calls
                    FROM usage_turns
                    WHERE cli_session_id = @cliSessionId AND is_subagent = 1
                    ORDER BY started_at ASC, id ASC
                    """,
                    new
                    {
                        cliSessionId,
                    },
                    cancellationToken: ct)).ConfigureAwait(false)];
            }
        }

        if (sessionDto is null && sessionRows.Count == 0 && subagentRows.Count == 0)
        {
            return null;
        }

        var streamMode = sessionDto?.Status is SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval
            ? "stream"
            : "idle";

        var stats = ComputeSessionStats(
            sessionRows,
            subagentRows,
            sessionDto?.Provider,
            sessionDto?.Model,
            streamMode);

        // The saved payload of the latest turn also says what the context is made of.
        return sessionDto?.Usage is { } usage && StructuredUsageParser.ReadContext(sessionDto.Provider, usage) is { } context
            && context.Input + context.Cached + context.Output == stats.ContextUsedTokens
            ? stats with
            {
                ContextBreakdown = context,
            }
            : stats;
    }

    public async Task<SessionStatsDto?> GetTicketStatsAsync(string ticketId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return null;
        }

        var ticketExists = await TicketExistsAsync(ticketId, ct).ConfigureAwait(false);
        await indexer.SyncAsync(0L, ct).ConfigureAwait(false);

        List<UsageTurnRow> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = [.. await c.QueryAsync<UsageTurnRow>(new CommandDefinition(
                """
                SELECT id, source_kind, session_id, terminal_id, project_id, ticket_id, ticket_key,
                       cli_session_id, workflow_step, is_subagent, subagent_id, provider, model,
                       started_at, first_token_at, ended_at, model_ms, tool_ms, status, error_code,
                       input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens,
                       context_used_tokens, context_window, reported_cost_usd, estimated_cost_usd, tool_calls
                FROM usage_turns
                WHERE ticket_id = @ticketId AND is_active = 1
                ORDER BY started_at ASC, id ASC
                """,
                new
                {
                    ticketId,
                },
                cancellationToken: ct)).ConfigureAwait(false)];
        }

        var ticketSessions = await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false);
        var ticketTerminals = terminals.ListTerminals()
            .Where(t => string.Equals(t.TicketId, ticketId, StringComparison.Ordinal))
            .ToList();

        if (!ticketExists && rows.Count == 0 && ticketSessions.Count == 0 && ticketTerminals.Count == 0)
        {
            return null;
        }

        var activeStructured = ticketSessions.Any(s =>
            s.Status is SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval);
        var activeTerminal = ticketTerminals.Any(t => t.Status is "starting" or "running");
        var streamMode = activeStructured
            ? "stream"
            : activeTerminal
                ? "terminal"
                : "idle";

        var explicitSubagents = rows.Where(r => r.Is_Subagent == 1).ToList();
        var nonSubagents = rows.Where(r => r.Is_Subagent == 0).ToList();

        List<UsageTurnRow> mainTurns;
        List<UsageTurnRow> subagentTurns;

        if (explicitSubagents.Count > 0)
        {
            mainTurns = nonSubagents;
            subagentTurns = explicitSubagents;
        }
        else
        {
            var interactiveTurns = nonSubagents.Where(r => string.IsNullOrWhiteSpace(r.Workflow_Step)).ToList();
            var workflowStepTurns = nonSubagents.Where(r => !string.IsNullOrWhiteSpace(r.Workflow_Step)).ToList();
            if (interactiveTurns.Count > 0 && workflowStepTurns.Count > 0)
            {
                mainTurns = interactiveTurns;
                subagentTurns = workflowStepTurns;
            }
            else
            {
                mainTurns = nonSubagents;
                subagentTurns = [];
            }
        }

        var fallbackSession = ticketSessions.OrderByDescending(s => s.EndedAt ?? s.StartedAt ?? s.CreatedAt).FirstOrDefault();
        var fallbackTerminal = ticketTerminals.OrderByDescending(t => t.EndedAt ?? t.StartedAt ?? t.CreatedAt).FirstOrDefault();
        var fallbackProvider = fallbackSession?.Provider ?? fallbackTerminal?.Provider;
        var fallbackModel = fallbackSession?.Model ?? fallbackTerminal?.Model;

        return ComputeSessionStats(mainTurns, subagentTurns, fallbackProvider, fallbackModel, streamMode);
    }

    public async Task<IReadOnlyDictionary<string, SessionUsageSummaryDto>> ListTicketSessionUsageAsync(
        string ticketId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
        {
            return new Dictionary<string, SessionUsageSummaryDto>(StringComparer.Ordinal);
        }

        var ticketSessions = await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false);
        if (ticketSessions.Count == 0)
        {
            return new Dictionary<string, SessionUsageSummaryDto>(StringComparer.Ordinal);
        }

        var earliestCreatedAt = ticketSessions.Min(s => s.CreatedAt);
        var sinceMs = Math.Max(0L, earliestCreatedAt - 60_000L);
        await indexer.SyncAsync(sinceMs, ct).ConfigureAwait(false);

        List<UsageTurnRow> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = [.. await c.QueryAsync<UsageTurnRow>(new CommandDefinition(
                """
                SELECT id, source_kind, session_id, terminal_id, project_id, ticket_id, ticket_key,
                       cli_session_id, workflow_step, is_subagent, subagent_id, provider, model,
                       started_at, first_token_at, ended_at, model_ms, tool_ms, status, error_code,
                       input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens,
                       context_used_tokens, context_window, reported_cost_usd, estimated_cost_usd, tool_calls
                FROM usage_turns
                WHERE ticket_id = @ticketId AND is_active = 1 AND is_subagent = 0 AND session_id IS NOT NULL
                ORDER BY started_at ASC, id ASC
                """,
                new
                {
                    ticketId,
                },
                cancellationToken: ct)).ConfigureAwait(false)];
        }

        var sessionById = ticketSessions.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var result = new Dictionary<string, SessionUsageSummaryDto>(StringComparer.Ordinal);

        foreach (var group in rows.GroupBy(r => r.Session_Id!, StringComparer.Ordinal))
        {
            var sessionId = group.Key;
            sessionById.TryGetValue(sessionId, out var sessionDto);

            long inputTokens = 0;
            long outputTokens = 0;
            long cacheReadTokens = 0;
            long cacheCreationTokens = 0;
            long? contextUsed = null;
            long? contextWindow = null;
            string? actualModel = null;
            ProviderKind? provider = sessionDto?.Provider;
            decimal costSum = 0m;
            var hasCost = false;
            var turnCount = 0;

            foreach (var turn in group)
            {
                turnCount++;
                provider = turn.ProviderKind;
                if (StructuredUsageParser.NormalizeModel(turn.Model) is { Length: > 0 } name)
                {
                    actualModel = name;
                }

                inputTokens += turn.Input_Tokens;
                outputTokens += turn.Output_Tokens;
                cacheReadTokens += turn.Cache_Read_Tokens;
                cacheCreationTokens += turn.Cache_Creation_Tokens;

                if (turn.Context_Used_Tokens is > 0)
                {
                    contextUsed = turn.Context_Used_Tokens;
                }
                else if (turn.TotalTokens > 0)
                {
                    contextUsed = null;
                }

                if (turn.Context_Window is > 0)
                {
                    contextWindow = turn.Context_Window;
                }

                if (EffectiveCost(turn) is { } cost)
                {
                    hasCost = true;
                    costSum += cost;
                }
            }

            actualModel ??= StructuredUsageParser.NormalizeModel(sessionDto?.Model) is { Length: > 0 } fallback ? fallback : null;
            if (contextWindow is null && provider is { } resolvedProvider)
            {
                contextWindow = ResolveDefaultContextWindow(resolvedProvider, actualModel);
            }

            int? contextPercent = contextUsed is > 0 && contextWindow is > 0
                ? Math.Clamp((int)Math.Round(contextUsed.Value * 100.0 / contextWindow.Value, MidpointRounding.AwayFromZero), 0, 100)
                : null;

            result[sessionId] = new SessionUsageSummaryDto(
                sessionId,
                actualModel,
                inputTokens,
                outputTokens,
                cacheReadTokens,
                cacheCreationTokens,
                inputTokens + outputTokens,
                contextUsed,
                contextWindow,
                contextPercent,
                hasCost ? Math.Round(costSum, 6, MidpointRounding.AwayFromZero) : null,
                turnCount);
        }

        foreach (var live in sessionUsage.ListLiveUsageForTicket(ticketId))
        {
            if (result.TryGetValue(live.SessionId, out var existing))
            {
                if (existing.ContextPercent is null && live.ContextPercent is not null)
                {
                    result[live.SessionId] = existing with
                    {
                        ContextPercent = live.ContextPercent,
                        ContextWindow = existing.ContextWindow ?? live.TokenUsage?.ContextWindow,
                    };
                }

                continue;
            }

            if (live.TokenUsage is null && live.ContextPercent is null)
            {
                continue;
            }

            var tok = live.TokenUsage;
            var rawInput = tok?.InputTokens ?? 0;
            var output = tok?.OutputTokens ?? 0;
            var cacheRead = tok?.CacheReadInputTokens ?? 0;
            var cacheCreate = tok?.CacheCreationInputTokens ?? 0;
            var billedInput = live.Provider == ProviderKind.ClaudeCode
                ? rawInput + cacheRead + cacheCreate
                : rawInput;
            var total = billedInput + output;
            var window = tok?.ContextWindow ?? ResolveDefaultContextWindow(live.Provider, live.Model);
            long? contextUsed = tok?.TotalTokens is > 0 ? tok.TotalTokens : (total > 0 ? total : null);
            var percent = live.ContextPercent ?? (contextUsed is > 0 && window is > 0
                ? Math.Clamp((int)Math.Round(contextUsed.Value * 100.0 / window.Value, MidpointRounding.AwayFromZero), 0, 100)
                : null);

            decimal? liveCost = live.Provider == ProviderKind.ClaudeCode && tok?.ReportedCostUsd is { } rc
                ? Math.Round(rc, 6, MidpointRounding.AwayFromZero)
                : ModelPricing.EstimateCostUsd(live.Model, new(billedInput, output, cacheRead, cacheCreate), time.GetUtcNow(), contextUsed ?? 0);

            result[live.SessionId] = new SessionUsageSummaryDto(
                live.SessionId,
                StructuredUsageParser.NormalizeModel(live.Model) is { Length: > 0 } liveModel ? liveModel : null,
                billedInput,
                output,
                cacheRead,
                cacheCreate,
                total,
                contextUsed,
                window,
                percent,
                liveCost,
                0);
        }

        return result;
    }

    private static (int ClampedDays, long PeriodStartMs, long PeriodEndMs, long? PeriodResetsAtMs, DateTime DailyStartDate) ResolvePeriod(
        UsageQueryOptions query,
        long nowMs,
        DateTime todayLocalDate,
        TimeSpan tzOffset,
        IReadOnlyList<ProviderQuotaSummaryDto> providerQuotas)
    {
        var period = query.Period?.Trim().ToLowerInvariant();
        if (string.Equals(period, "24h", StringComparison.Ordinal))
        {
            var lastDayStartMs = nowMs - (long)TimeSpan.FromHours(24).TotalMilliseconds;
            return (1, lastDayStartMs, nowMs, null, DateTimeOffset.FromUnixTimeMilliseconds(lastDayStartMs).ToOffset(tzOffset).Date);
        }

        var clampedDays = period switch
        {
            "weekly" or "7d" => 7,
            "14d" => 14,
            "30d" => 30,
            _ => Math.Clamp(query.Days, MinDays, MaxDays),
        };

        long? weeklyResetsAt = FindWeeklyResetMs(providerQuotas, query.Provider, nowMs);

        if (string.Equals(period, "weekly", StringComparison.Ordinal)
            && weeklyResetsAt is { } resetsAt)
        {
            var startMs = resetsAt - (long)TimeSpan.FromDays(7).TotalMilliseconds;
            var startDate = DateTimeOffset.FromUnixTimeMilliseconds(startMs).ToOffset(tzOffset).Date;
            return (7, startMs, nowMs, resetsAt, startDate);
        }

        var dailyStartDate = todayLocalDate.AddDays(-(clampedDays - 1));
        var periodStartMs = new DateTimeOffset(dailyStartDate, tzOffset).ToUnixTimeMilliseconds();
        return (clampedDays, periodStartMs, nowMs, weeklyResetsAt, dailyStartDate);
    }

    private static long? FindWeeklyResetMs(
        IReadOnlyList<ProviderQuotaSummaryDto> providerQuotas,
        ProviderKind? providerFilter,
        long nowMs)
    {
        long? candidate = null;
        var minAcceptable = nowMs - (long)TimeSpan.FromDays(7).TotalMilliseconds;
        foreach (var item in providerQuotas)
        {
            if (providerFilter is { } filter && item.Provider != filter)
            {
                continue;
            }

            var windows = item.Quota?.Windows;
            if (windows is null)
            {
                continue;
            }

            foreach (var w in windows)
            {
                if (!w.Name.Equals("7d", StringComparison.OrdinalIgnoreCase)
                    && !w.Name.Contains("week", StringComparison.OrdinalIgnoreCase)
                    && !w.Name.Contains("seven", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (w.ResetsAt is { } r && r >= minAcceptable && (candidate is null || r > candidate.Value))
                {
                    candidate = r;
                }
            }
        }

        return candidate;
    }

    private static UsageResponseDto BuildUsageResponse(
        int days,
        long nowMs,
        TimeSpan tzOffset,
        DateTime todayLocalDate,
        DateTime dailyStartDate,
        DateTime last7StartDate,
        DateTime prev7StartDate,
        long periodStartMs,
        long periodEndMs,
        long? periodResetsAtMs,
        ProviderKind? providerFilter,
        IEnumerable<UsageTurnRow> rows,
        ILookup<string, StepRunSpan> runs,
        PeriodTotals totals,
        List<UsageTurnSummaryDto> recentRequests,
        List<UsageTurnSummaryDto> recentErrors,
        Dictionary<string, TicketLookup> ticketsById,
        Dictionary<string, string> projectNames,
        int agentsRunning,
        int agentsWaiting,
        IReadOnlyList<ProviderQuotaSummaryDto> providerQuotas)
    {
        long tokensToday = 0;
        var turnsToday = 0;
        var ticketsToday = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        long tokens7Days = 0;
        long previous7DaysTokens = 0;
        decimal reportedCost7DaysUsd = 0m;

        var dailyBuckets = new Dictionary<(string Day, ProviderKind Provider, string Model), MutableBucket>();
        var ticketBuckets = new Dictionary<(string TicketKeyOrId, ProviderKind Provider, string Model), MutableTicketBucket>();

        // Period overview & analytics accumulators.
        var breakdown = new Breakdown();
        var requestCount = checked((int)totals.Requests);
        var successCount = checked((int)totals.Success);
        var errorCount = requestCount - successCount;
        decimal periodReportedCost = 0m;
        decimal periodEstimatedOnlyCost = 0m;
        var pricedRequests = 0;

        var reqSpark = new int[SparklineBuckets];
        var tokSpark = new long[SparklineBuckets];
        var costSpark = new decimal[SparklineBuckets];
        var spanMs = Math.Max(1L, periodEndMs - periodStartMs);

        var (heatmapBuckets, heatmapBucketMs, heatmapAlignedStartMs) = CreateHeatmapBuckets(days, periodStartMs, periodEndMs, tzOffset);
        var modelHealthMap = new Dictionary<(ProviderKind Provider, string Model), ModelHealthAccum>();
        var byModelMap = new Dictionary<(ProviderKind Provider, string Model), ModelUsageAccum>();
        var byProjectMap = new Dictionary<string, ProjectUsageAccum>(StringComparer.Ordinal);
        var failures = new Dictionary<(ProviderKind Provider, string Model, string Reason), (int Count, long LastAt)>();

        foreach (var row in rows)
        {
            if (row.Started_At <= 0)
            {
                continue;
            }

            var sampleLocal = DateTimeOffset.FromUnixTimeMilliseconds(row.Started_At).ToOffset(tzOffset);
            var sampleDate = sampleLocal.Date;
            if (sampleDate > todayLocalDate)
            {
                continue;
            }

            var provider = row.ProviderKind;
            var totalTokens = row.TotalTokens;
            var reportedCost = provider == ProviderKind.ClaudeCode ? row.ReportedCost : null;
            var countsForLegacyTurn = string.Equals(row.Status, "ok", StringComparison.Ordinal) || totalTokens > 0 || reportedCost is not null;

            if (sampleDate == todayLocalDate && countsForLegacyTurn)
            {
                tokensToday += totalTokens;
                turnsToday++;
                var ticketIdent = row.Ticket_Id ?? row.Ticket_Key;
                if (!string.IsNullOrWhiteSpace(ticketIdent))
                {
                    ticketsToday.Add(ticketIdent);
                }
            }

            if (sampleDate >= last7StartDate && sampleDate <= todayLocalDate && countsForLegacyTurn)
            {
                tokens7Days += totalTokens;
                if (reportedCost is { } cost7)
                {
                    reportedCost7DaysUsd += cost7;
                }
            }
            else if (sampleDate >= prev7StartDate && sampleDate < last7StartDate && countsForLegacyTurn)
            {
                previous7DaysTokens += totalTokens;
            }

            if (sampleDate >= dailyStartDate && row.Started_At >= periodStartMs && countsForLegacyTurn)
            {
                var dayStr = sampleDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var dailyKey = (dayStr, provider, row.Model);
                if (!dailyBuckets.TryGetValue(dailyKey, out var bucket))
                {
                    bucket = new MutableBucket();
                    dailyBuckets[dailyKey] = bucket;
                }

                bucket.InputTokens += row.Input_Tokens;
                bucket.OutputTokens += row.Output_Tokens;
                bucket.Turns++;
                if (reportedCost is { } dailyCost)
                {
                    bucket.ReportedCostUsd = (bucket.ReportedCostUsd ?? 0m) + dailyCost;
                }

                if (!string.IsNullOrWhiteSpace(row.Ticket_Id) || !string.IsNullOrWhiteSpace(row.Ticket_Key))
                {
                    TicketLookup? lookup = null;
                    if (!string.IsNullOrWhiteSpace(row.Ticket_Id))
                    {
                        ticketsById.TryGetValue(row.Ticket_Id, out lookup);
                    }

                    var resolvedId = lookup?.Id ?? row.Ticket_Id ?? row.Ticket_Key!;
                    var resolvedKey = lookup?.IssueKey ?? row.Ticket_Key ?? "Unavailable ticket";
                    var resolvedTitle = lookup?.Title ?? string.Empty;
                    var tKey = (resolvedId, provider, row.Model);
                    if (!ticketBuckets.TryGetValue(tKey, out var tBucket))
                    {
                        tBucket = new MutableTicketBucket(resolvedId, resolvedKey, resolvedTitle);
                        ticketBuckets[tKey] = tBucket;
                    }

                    tBucket.InputTokens += row.Input_Tokens;
                    tBucket.OutputTokens += row.Output_Tokens;
                    tBucket.Turns++;
                    if (reportedCost is { } ticketCost)
                    {
                        tBucket.ReportedCostUsd = (tBucket.ReportedCostUsd ?? 0m) + ticketCost;
                    }
                }
            }

            if (row.Started_At < periodStartMs || row.Started_At > periodEndMs)
            {
                continue;
            }

            breakdown.Add(Attribute(row, runs));
            var isOk = string.Equals(row.Status, "ok", StringComparison.Ordinal);
            var isRateLimited = string.Equals(row.Status, "rate_limited", StringComparison.Ordinal);
            decimal effectiveCost = 0m;
            var rowPriced = false;
            if (reportedCost is { } rc)
            {
                periodReportedCost += rc;
                effectiveCost = rc;
                rowPriced = true;
            }
            else if (row.EstimatedCost is { } ec)
            {
                periodEstimatedOnlyCost += ec;
                effectiveCost = ec;
                rowPriced = true;
            }

            if (rowPriced)
            {
                pricedRequests++;
            }

            // Sparklines (24 uniform buckets across period).
            var sparkIdx = (int)Math.Clamp((row.Started_At - periodStartMs) * SparklineBuckets / spanMs, 0, SparklineBuckets - 1);
            reqSpark[sparkIdx]++;
            tokSpark[sparkIdx] += totalTokens;
            if (rowPriced)
            {
                costSpark[sparkIdx] += effectiveCost;
            }

            // Heatmap bucket.
            if (heatmapBuckets.Length > 0 && heatmapBucketMs > 0)
            {
                var hmIdx = (int)Math.Clamp((row.Started_At - heatmapAlignedStartMs) / heatmapBucketMs, 0, heatmapBuckets.Length - 1);
                heatmapBuckets[hmIdx].Tokens += totalTokens;
                heatmapBuckets[hmIdx].Requests++;
                if (rowPriced)
                {
                    heatmapBuckets[hmIdx].CostUsd += effectiveCost;
                }
            }

            // ByProject breakdown.
            var projId = string.IsNullOrWhiteSpace(row.Project_Id) ? "unassigned" : row.Project_Id;
            if (!byProjectMap.TryGetValue(projId, out var pAccum))
            {
                var pName = projectNames.TryGetValue(projId, out var foundName)
                    ? foundName
                    : (projId == "unassigned" ? "Unassigned" : projId);
                pAccum = new ProjectUsageAccum(projId, pName);
                byProjectMap[projId] = pAccum;
            }

            pAccum.Requests++;
            pAccum.Tokens += totalTokens;
            if (rowPriced)
            {
                pAccum.CostUsd = (pAccum.CostUsd ?? 0m) + effectiveCost;
            }

            var ticketRef = row.Ticket_Id ?? row.Ticket_Key;
            if (!string.IsNullOrWhiteSpace(ticketRef))
            {
                pAccum.Tickets.Add(ticketRef);
            }

            if (!isOk)
            {
                var reason = string.IsNullOrWhiteSpace(row.Error_Code) ? row.Status : row.Error_Code;
                var failureKey = (provider, row.Model, reason);
                var seen = failures.GetValueOrDefault(failureKey);
                failures[failureKey] = (seen.Count + 1, Math.Max(seen.LastAt, row.Started_At));
            }

            // A turn that failed before a model ran says nothing about a model.
            if (row.Model == NotStarted)
            {
                continue;
            }

            // Model health timeline.
            var modelKey = (provider, row.Model);
            if (!modelHealthMap.TryGetValue(modelKey, out var healthAccum))
            {
                healthAccum = new ModelHealthAccum(HealthTimelineBuckets);
                modelHealthMap[modelKey] = healthAccum;
            }

            var healthIdx = (int)Math.Clamp((row.Started_At - periodStartMs) * HealthTimelineBuckets / spanMs, 0, HealthTimelineBuckets - 1);
            if (isOk)
            {
                healthAccum.Ok[healthIdx]++;
                healthAccum.TotalOk++;
            }
            else if (isRateLimited)
            {
                healthAccum.RateLimited[healthIdx]++;
            }
            else
            {
                healthAccum.Error[healthIdx]++;
            }

            healthAccum.Total++;

            // ByModel distribution.
            if (!byModelMap.TryGetValue(modelKey, out var mAccum))
            {
                mAccum = new ModelUsageAccum();
                byModelMap[modelKey] = mAccum;
            }

            mAccum.Requests++;
            if (isOk)
            {
                mAccum.SuccessCount++;
            }
            else
            {
                mAccum.ErrorCount++;
            }

            mAccum.InputTokens += row.Input_Tokens;
            mAccum.OutputTokens += row.Output_Tokens;
            mAccum.CacheReadTokens += row.Cache_Read_Tokens;
            if (rowPriced)
            {
                mAccum.CostUsd = (mAccum.CostUsd ?? 0m) + effectiveCost;
            }
        }

        double? deltaPercent = previous7DaysTokens > 0
            ? Math.Round((tokens7Days - previous7DaysTokens) * 100.0 / previous7DaysTokens, 1)
            : null;

        var daily = dailyBuckets
            .OrderBy(kv => kv.Key.Day, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.Provider)
            .ThenBy(kv => kv.Key.Model, StringComparer.Ordinal)
            .Select(kv => new DailyUsageDto(
                kv.Key.Day,
                kv.Key.Provider,
                kv.Key.Model,
                kv.Value.InputTokens,
                kv.Value.OutputTokens,
                kv.Value.InputTokens + kv.Value.OutputTokens,
                kv.Value.Turns,
                kv.Key.Provider == ProviderKind.ClaudeCode && kv.Value.ReportedCostUsd is { } c
                    ? Math.Round(c, 4)
                    : null))
            .ToList();

        var byTicket = ticketBuckets
            .OrderByDescending(kv => kv.Value.InputTokens + kv.Value.OutputTokens)
            .ThenBy(kv => kv.Value.TicketKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(kv => kv.Key.Provider)
            .Select(kv => new TicketUsageDto(
                kv.Value.TicketId,
                kv.Value.TicketKey,
                kv.Value.TicketTitle,
                kv.Key.Provider,
                kv.Key.Model,
                kv.Value.Turns,
                kv.Value.InputTokens,
                kv.Value.OutputTokens,
                kv.Value.InputTokens + kv.Value.OutputTokens,
                kv.Key.Provider == ProviderKind.ClaudeCode && kv.Value.ReportedCostUsd is { } c
                    ? Math.Round(c, 4)
                    : null))
            .ToList();

        var summary = new UsageSummaryDto(
            tokensToday,
            turnsToday,
            ticketsToday.Count,
            tokens7Days,
            previous7DaysTokens,
            deltaPercent,
            Math.Round(reportedCost7DaysUsd, 4),
            agentsRunning,
            agentsWaiting);

        var periodTotalTokens = totals.Input + totals.Output;
        var periodTotalCost = pricedRequests > 0 ? Math.Round(periodReportedCost + periodEstimatedOnlyCost, 4) : (decimal?)null;

        var overview = new UsageOverviewDto(
            requestCount,
            successCount,
            errorCount,
            reqSpark,
            periodTotalTokens,
            totals.Input,
            totals.Output,
            totals.CacheRead,
            totals.CacheCreation,
            ModelPricing.ComputeCacheHitPercent(totals.Input, totals.CacheRead, totals.CacheCreation),
            tokSpark,
            periodTotalCost,
            Math.Round(periodReportedCost, 4),
            Math.Round(periodEstimatedOnlyCost, 4),
            pricedRequests,
            requestCount,
            [.. costSpark.Select(v => Math.Round(v, 4))],
            periodStartMs,
            periodEndMs,
            periodResetsAtMs);

        var heatmap = heatmapBuckets
            .Select(b => new UsageHeatmapBucketDto(b.BucketStartMs, b.Label, b.Tokens, b.Requests, Math.Round(b.CostUsd, 4)))
            .ToList();

        var healthBucketWidth = Math.Max(1L, spanMs / HealthTimelineBuckets);
        var modelHealth = modelHealthMap
            .OrderByDescending(kv => kv.Value.Total)
            .ThenBy(kv => kv.Key.Model, StringComparer.Ordinal)
            .Select(kv =>
            {
                var buckets = new List<ModelHealthBucketDto>(HealthTimelineBuckets);
                for (var i = 0; i < HealthTimelineBuckets; i++)
                {
                    buckets.Add(new ModelHealthBucketDto(
                        periodStartMs + i * healthBucketWidth,
                        kv.Value.Ok[i],
                        kv.Value.Error[i],
                        kv.Value.RateLimited[i]));
                }

                var rate = kv.Value.Total > 0 ? Math.Round(kv.Value.TotalOk * 100.0 / kv.Value.Total, 1) : 100.0;
                return new ModelHealthSeriesDto(kv.Key.Provider, kv.Key.Model, rate, buckets);
            })
            .ToList();

        var byModel = byModelMap
            .OrderByDescending(kv => kv.Value.InputTokens + kv.Value.OutputTokens)
            .ThenByDescending(kv => kv.Value.Requests)
            .Select(kv =>
            {
                var total = kv.Value.InputTokens + kv.Value.OutputTokens;
                var share = periodTotalTokens > 0 ? Math.Round(total * 100.0 / periodTotalTokens, 1) : 0.0;
                var roundedCost = kv.Value.CostUsd is { } mc ? Math.Round(mc, 4) : (decimal?)null;
                double? costShare = periodTotalCost is > 0m && roundedCost is > 0m
                    ? Math.Round((double)(roundedCost.Value * 100m / periodTotalCost.Value), 1)
                    : null;
                return new ModelUsageDto(
                    kv.Key.Provider,
                    kv.Key.Model,
                    kv.Value.Requests,
                    kv.Value.SuccessCount,
                    kv.Value.ErrorCount,
                    kv.Value.InputTokens,
                    kv.Value.OutputTokens,
                    kv.Value.CacheReadTokens,
                    total,
                    share,
                    roundedCost,
                    costShare);
            })
            .ToList();

        var byProject = byProjectMap.Values
            .OrderByDescending(p => p.Tokens)
            .ThenByDescending(p => p.Requests)
            .Select(p => new ProjectUsageDto(
                p.ProjectId,
                p.ProjectName,
                p.Requests,
                p.Tokens,
                p.CostUsd is { } pc ? Math.Round(pc, 4) : null,
                p.Tickets.Count))
            .ToList();

        var quotaSnapshots = providerQuotas
            .Where(q => (providerFilter is null || q.Provider == providerFilter) && q.Quota is { Windows.Count: > 0 })
            .Select(q => new QuotaSnapshotDto(
                q.Provider,
                ProviderWireNames.ToWireName(q.Provider),
                q.DisplayName,
                q.Quota!.Plan,
                q.Quota.UpdatedAt,
                q.Quota.Windows))
            .ToList();

        return new UsageResponseDto(
            days,
            nowMs,
            summary,
            daily,
            byTicket,
            providerQuotas,
            overview,
            heatmap,
            modelHealth,
            byModel,
            byProject,
            recentRequests,
            recentErrors,
            quotaSnapshots,
            breakdown.Result(ticketsById),
            Failures:
            [
                .. failures
                    .OrderByDescending(f => f.Value.Count)
                    .ThenByDescending(f => f.Value.LastAt)
                    .Select(f => new UsageFailureDto(
                        f.Key.Provider,
                        f.Key.Model == NotStarted ? null : f.Key.Model,
                        f.Key.Reason,
                        f.Value.Count,
                        f.Value.LastAt)),
            ]);
    }

    /// <summary>A turn without a model either died before one ran, or its provider did not name it.</summary>
    private static string NameWithoutModel(UsageTurnRow row)
    {
        return row.TotalTokens == 0 && !string.Equals(row.Status, "ok", StringComparison.Ordinal) ? NotStarted : "Unknown model";
    }

    private static UsageTurnSummaryDto ToTurnSummary(UsageTurnRow row)
    {
        var provider = row.ProviderKind;
        var durationMs = DurationMs(row);
        long? ttftMs = ComputeTtftMs(row);
        var cost = EffectiveCost(row);

        return new UsageTurnSummaryDto(
            row.Id,
            row.Started_At,
            provider,
            row.Model,
            row.Project_Id,
            row.Ticket_Id,
            row.Status,
            row.Error_Code,
            row.Input_Tokens,
            row.Output_Tokens,
            ModelPricing.ComputeCacheHitPercent(row.Input_Tokens, row.Cache_Read_Tokens, row.Cache_Creation_Tokens),
            row.TotalTokens,
            cost is { } c ? Math.Round(c, 4) : null,
            durationMs,
            ttftMs,
            row.Ticket_Key);
    }

    private static SessionStatsDto ComputeSessionStats(
        List<UsageTurnRow> mainTurns,
        List<UsageTurnRow> subagentTurns,
        ProviderKind? fallbackProvider,
        string? fallbackModel,
        string streamMode)
    {
        long inputTokens = 0;
        long outputTokens = 0;
        long cacheReadTokens = 0;
        long cacheCreationTokens = 0;
        var mainToolCalls = 0;

        var hasReported = false;
        var hasEstimated = false;
        decimal mainCostSum = 0m;

        long timedOutputSum = 0;
        long timedGenMsSum = 0;
        double? peakSpeed = null;
        double? latestSpeed = null;

        long modelTimeSum = 0;
        var hasModelTime = false;
        long toolTimeSum = 0;
        var hasToolTime = false;
        long ttftSum = 0;
        var ttftCount = 0;
        long? latestTtftMs = null;

        long? contextUsed = null;
        long? contextStart = null;
        ContextBreakdown? breakdown = null;
        long? contextWindow = null;
        string? actualModel = null;
        ProviderKind? provider = null;

        foreach (var t in mainTurns)
        {
            provider = t.ProviderKind;
            if (StructuredUsageParser.NormalizeModel(t.Model) is { Length: > 0 } name)
            {
                actualModel = name;
            }

            inputTokens += t.Input_Tokens;
            outputTokens += t.Output_Tokens;
            cacheReadTokens += t.Cache_Read_Tokens;
            cacheCreationTokens += t.Cache_Creation_Tokens;
            mainToolCalls += (int)Math.Max(0, t.Tool_Calls);

            if (t.Context_Used_Tokens is > 0)
            {
                contextUsed = t.Context_Used_Tokens;
                contextStart ??= contextUsed;
            }
            else if (t.TotalTokens > 0)
            {
                // The CLI worked but did not report a size (for example right after a compaction): the earlier one is no longer true.
                contextUsed = null;
            }

            if (t.Context_Used_Tokens is > 0 || t.TotalTokens > 0)
            {
                // Some CLIs report cumulative input but only the last request's context.
                var cached = Math.Clamp(t.Cache_Read_Tokens, 0, t.Input_Tokens);
                breakdown = contextUsed == t.TotalTokens
                    ? new ContextBreakdown(t.Input_Tokens - cached, cached, t.Output_Tokens)
                    : null;
            }

            if (t.Context_Window is > 0)
            {
                contextWindow = t.Context_Window;
            }

            var reported = t.ProviderKind == ProviderKind.ClaudeCode ? t.ReportedCost : null;
            if (reported is { } rc)
            {
                hasReported = true;
                mainCostSum += rc;
            }
            else if (t.EstimatedCost is { } ec)
            {
                hasEstimated = true;
                mainCostSum += ec;
            }

            if (t.Model_Ms is { } mm && mm >= 0)
            {
                modelTimeSum += mm;
                hasModelTime = true;
            }

            if (t.Tool_Ms is { } tm && tm >= 0)
            {
                toolTimeSum += tm;
                hasToolTime = true;
            }

            var ttft = ComputeTtftMs(t);
            if (ttft is { } ttftVal)
            {
                ttftSum += ttftVal;
                ttftCount++;
                latestTtftMs = ttftVal;
            }

            var (speed, genMs) = ComputeTurnSpeed(t);
            if (speed is { } sp && genMs is { } gm)
            {
                timedOutputSum += t.Output_Tokens;
                timedGenMsSum += gm;
                peakSpeed = peakSpeed is null || sp > peakSpeed.Value ? sp : peakSpeed;
                latestSpeed = sp;
            }
        }

        provider ??= subagentTurns.LastOrDefault()?.ProviderKind ?? fallbackProvider;
        actualModel ??= subagentTurns.Select(t => t.Model).LastOrDefault(m => !string.IsNullOrWhiteSpace(m)) ?? fallbackModel;
        if (contextWindow is null && provider is { } resolvedProvider)
        {
            contextWindow = ResolveDefaultContextWindow(resolvedProvider, actualModel);
        }

        var totalTokens = inputTokens + outputTokens;
        var costSource = ModelPricing.ResolveCostSource(hasReported, hasEstimated);
        decimal? apiEquivalentUsd = hasReported || hasEstimated ? Math.Round(mainCostSum, 4) : null;
        double? avgSpeed = timedGenMsSum > 0 && timedOutputSum > 0
            ? Math.Round(timedOutputSum * 1000.0 / timedGenMsSum, 1)
            : null;
        long? latestOutputTokens = mainTurns.Count > 0 ? mainTurns[^1].Output_Tokens : null;
        var cacheHitPercent = ModelPricing.ComputeCacheHitPercent(inputTokens, cacheReadTokens, cacheCreationTokens);
        long? firstTokenLatencyMs = ttftCount > 0 ? (long)Math.Round(ttftSum / (double)ttftCount) : null;

        var recentTurns = mainTurns
            .Skip(Math.Max(0, mainTurns.Count - SessionSparklineTurns))
            .Select(t =>
            {
                var (sp, _) = ComputeTurnSpeed(t);
                return new RecentTurnStatDto(
                    t.Ended_At ?? t.Started_At,
                    t.Output_Tokens,
                    sp,
                    ModelPricing.ComputeCacheHitPercent(t.Input_Tokens, t.Cache_Read_Tokens, t.Cache_Creation_Tokens),
                    ComputeTtftMs(t));
            })
            .ToList();

        // Subagents / workflow step aggregation.
        var subagentIds = new HashSet<string>(StringComparer.Ordinal);
        long subIn = 0;
        long subOut = 0;
        long subCacheRead = 0;
        long subCacheCreate = 0;
        var subToolCalls = 0;
        decimal subCostSum = 0m;
        var subHasCost = false;

        foreach (var st in subagentTurns)
        {
            var groupKey = !string.IsNullOrWhiteSpace(st.Subagent_Id)
                ? st.Subagent_Id
                : (!string.IsNullOrWhiteSpace(st.Session_Id) ? st.Session_Id : st.Id);
            subagentIds.Add(groupKey);
            subIn += st.Input_Tokens;
            subOut += st.Output_Tokens;
            subCacheRead += st.Cache_Read_Tokens;
            subCacheCreate += st.Cache_Creation_Tokens;
            subToolCalls += (int)Math.Max(0, st.Tool_Calls);

            var c = st.ProviderKind == ProviderKind.ClaudeCode
                ? (st.ReportedCost ?? st.EstimatedCost)
                : st.EstimatedCost;
            if (c is { } sc)
            {
                subHasCost = true;
                subCostSum += sc;
            }
        }

        var subagentTokens = subIn + subOut;
        var combinedTotalTokens = totalTokens + subagentTokens;
        var subagentCacheHit = subagentTurns.Count > 0
            ? ModelPricing.ComputeCacheHitPercent(subIn, subCacheRead, subCacheCreate)
            : null;
        decimal? subagentEstCostUsd = subHasCost ? Math.Round(subCostSum, 4) : null;
        decimal? combinedEstCostUsd = apiEquivalentUsd is not null || subagentEstCostUsd is not null
            ? Math.Round((apiEquivalentUsd ?? 0m) + (subagentEstCostUsd ?? 0m), 4)
            : null;

        return new SessionStatsDto(
            Turns: mainTurns.Count,
            Steps: mainTurns.Count + mainToolCalls,
            ActualModel: actualModel,
            Provider: provider,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            CacheReadTokens: cacheReadTokens,
            CacheCreationTokens: cacheCreationTokens,
            TotalTokens: totalTokens,
            ContextUsedTokens: contextUsed,
            ContextWindow: contextWindow,
            ApiEquivalentUsd: apiEquivalentUsd,
            CostSource: costSource,
            AvgSpeedTokPerSec: avgSpeed,
            PeakSpeedTokPerSec: peakSpeed,
            LatestSpeedTokPerSec: latestSpeed,
            LatestOutputTokens: latestOutputTokens,
            LatestTtftMs: latestTtftMs,
            CacheHitPercent: cacheHitPercent,
            ModelTimeMs: hasModelTime ? modelTimeSum : null,
            ToolTimeMs: hasToolTime ? toolTimeSum : null,
            FirstTokenLatencyMs: firstTokenLatencyMs,
            RecentTurns: recentTurns,
            SubagentCount: subagentIds.Count,
            SubagentTokens: subagentTokens,
            CombinedTotalTokens: combinedTotalTokens,
            RequestCount: mainTurns.Count + subagentTurns.Count,
            ToolCallCount: mainToolCalls + subToolCalls,
            SubagentCacheHitPercent: subagentCacheHit,
            SubagentEstCostUsd: subagentEstCostUsd,
            CombinedEstCostUsd: combinedEstCostUsd,
            StreamMode: streamMode,
            ContextBreakdown: breakdown,
            ContextStartTokens: contextStart);
    }

    private static (double? SpeedTokPerSec, long? GenMs) ComputeTurnSpeed(UsageTurnRow turn)
    {
        if (turn.Output_Tokens <= 0)
        {
            return (null, null);
        }

        long? genMs = null;
        if (turn.First_Token_At is { } ft && turn.Ended_At is { } end && end > ft)
        {
            var span = end - ft;
            var tool = turn.Tool_Ms ?? 0;
            genMs = tool > 0 && span > tool ? span - tool : span;
        }
        else if (turn.Model_Ms is { } mm && mm > 0)
        {
            var ttft = turn.First_Token_At is { } f && f >= turn.Started_At ? f - turn.Started_At : 0;
            genMs = ttft > 0 && mm > ttft ? mm - ttft : mm;
        }

        if (genMs is null or <= 0)
        {
            return (null, null);
        }

        var speed = Math.Round(turn.Output_Tokens * 1000.0 / genMs.Value, 1);
        return (speed, genMs);
    }

    private static long? ComputeTtftMs(UsageTurnRow turn)
    {
        if (turn.First_Token_At is { } ft && ft >= turn.Started_At)
        {
            return ft - turn.Started_At;
        }

        return null;
    }

    private static long? ResolveDefaultContextWindow(ProviderKind provider, string? model)
    {
        var normalized = (model ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Contains("[1m]", StringComparison.Ordinal) || normalized.EndsWith("-1m", StringComparison.Ordinal))
        {
            return 1_000_000;
        }

        return provider switch
        {
            ProviderKind.ClaudeCode => DefaultClaudeContextWindow(normalized),
            ProviderKind.GeminiCli => 1_000_000,
            _ => null,
        };
    }

    /// <summary>
    /// Used until the CLI reports the window itself. Fable, Opus 4.7, Sonnet 5, Haiku 5.5 and later run with 1M by default, and so do the
    /// aliases without a version (https://code.claude.com/docs/en/model-config#extended-context).
    /// </summary>
    internal static long? DefaultClaudeContextWindow(string model)
    {
        var match = ClaudeModelPattern().Match(model);
        if (!match.Success)
        {
            return null;
        }

        if (!match.Groups["major"].Success)
        {
            return 1_000_000;
        }

        var major = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
        var minor = match.Groups["minor"].Success ? int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture) : 0;
        var native = match.Groups["family"].Value switch
        {
            "opus" => (4, 7),
            "sonnet" => (5, 0),
            "haiku" => (5, 5),
            _ => (0, 0),
        };
        return (major, minor).CompareTo(native) >= 0 ? 1_000_000 : 200_000;
    }

    [GeneratedRegex(@"^(?:claude-)?(?<family>opus|sonnet|haiku|fable|mythos)(?:-(?<major>\d{1,2})(?:-(?<minor>\d{1,2})(?!\d))?(?:-\d{8})?)?$")]
    private static partial Regex ClaudeModelPattern();

    private static (HeatmapAccum[] Buckets, long BucketMs, long AlignedStartMs) CreateHeatmapBuckets(
        int days,
        long periodStartMs,
        long periodEndMs,
        TimeSpan tzOffset)
    {
        var bucketHours = days switch
        {
            <= 7 => 1,
            <= 14 => 3,
            <= 30 => 6,
            _ => 24,
        };

        // Start on a full local hour, so that a period that starts at 14:37 has a cell "14:00".
        var bucketMs = bucketHours * 3_600_000L;
        var alignedStartMs = periodStartMs - ((periodStartMs + (long)tzOffset.TotalMilliseconds) % 3_600_000L);
        var spanMs = Math.Max(bucketMs, periodEndMs - alignedStartMs);
        var count = (int)Math.Clamp((spanMs + bucketMs - 1) / bucketMs, 1, 366);
        var buckets = new HeatmapAccum[count];

        for (var i = 0; i < count; i++)
        {
            var startMs = alignedStartMs + i * bucketMs;
            var local = DateTimeOffset.FromUnixTimeMilliseconds(startMs).ToOffset(tzOffset);
            var label = bucketHours >= 24
                ? local.ToString("MM/dd", CultureInfo.InvariantCulture)
                : local.ToString("MM/dd HH:00", CultureInfo.InvariantCulture);
            buckets[i] = new HeatmapAccum(startMs, label);
        }

        return (buckets, bucketMs, alignedStartMs);
    }

    private async Task<Dictionary<string, TicketLookup>> LoadTicketsByIdAsync(IReadOnlyList<ProjectDto> projectList, CancellationToken ct)
    {
        var byId = new Dictionary<string, TicketLookup>(StringComparer.Ordinal);
        foreach (var project in projectList)
        {
            var projectTickets = await tickets.ListAsync(project.Id, ct).ConfigureAwait(false);
            foreach (var ticket in projectTickets)
            {
                byId[ticket.Id] = new TicketLookup(ticket.Id, project.Id, ticket.IssueKey, ticket.Title);
            }
        }

        return byId;
    }

    private async Task<bool> TicketExistsAsync(string ticketId, CancellationToken ct)
    {
        var projectList = await projects.ListAsync(ct).ConfigureAwait(false);
        foreach (var project in projectList)
        {
            var projectTickets = await tickets.ListAsync(project.Id, ct).ConfigureAwait(false);
            if (projectTickets.Any(t => string.Equals(t.Id, ticketId, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        try
        {
            return await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is not null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private async Task ResolveMissingTicketsAsync(
        IEnumerable<string> ids,
        Dictionary<string, TicketLookup> ticketsById,
        CancellationToken ct)
    {
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id) || ticketsById.ContainsKey(id))
            {
                continue;
            }

            try
            {
                var detail = await tickets.GetAsync(id, ct).ConfigureAwait(false);
                if (detail is not null)
                {
                    ticketsById[detail.Id] = new TicketLookup(detail.Id, detail.ProjectId, detail.IssueKey, detail.Title);
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // Ticket exists without ticket_versions rows.
            }
        }
    }

    private sealed class MutableBucket
    {
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public int Turns { get; set; }
        public decimal? ReportedCostUsd { get; set; }
    }

    private sealed class MutableTicketBucket(string ticketId, string ticketKey, string ticketTitle)
    {
        public string TicketId { get; } = ticketId;
        public string TicketKey { get; } = ticketKey;
        public string TicketTitle { get; } = ticketTitle;
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public int Turns { get; set; }
        public decimal? ReportedCostUsd { get; set; }
    }

    private sealed class HeatmapAccum(long bucketStartMs, string label)
    {
        public long BucketStartMs { get; } = bucketStartMs;
        public string Label { get; } = label;
        public long Tokens { get; set; }
        public int Requests { get; set; }
        public decimal CostUsd { get; set; }
    }

    private sealed class ModelHealthAccum(int count)
    {
        public int[] Ok { get; } = new int[count];
        public int[] Error { get; } = new int[count];
        public int[] RateLimited { get; } = new int[count];
        public int TotalOk { get; set; }
        public int Total { get; set; }
    }

    private sealed class ModelUsageAccum
    {
        public int Requests { get; set; }
        public int SuccessCount { get; set; }
        public int ErrorCount { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public decimal? CostUsd { get; set; }
    }

    private sealed class ProjectUsageAccum(string projectId, string projectName)
    {
        public string ProjectId { get; } = projectId;
        public string ProjectName { get; } = projectName;
        public int Requests { get; set; }
        public long Tokens { get; set; }
        public decimal? CostUsd { get; set; }
        public HashSet<string> Tickets { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
