using System.Globalization;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Usage.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Usage;

/// <summary>
/// Incrementally indexes structured session turns and terminal CLI JSONL logs (plus Claude subagent logs) into
/// the Usage-owned <c>usage_turns</c> and <c>usage_log_checkpoints</c> SQLite tables (D5, D21).
/// Caches JSONL file size + mtime checkpoints so unchanged files are never re-parsed.
/// </summary>
internal sealed class UsageIndexer(
    SqliteDatabase db,
    ISessionUsageQuery sessions,
    IProviderQuotaReader quotas,
    IProjectsFacade projects,
    ITickets tickets,
    ITerminalUsageSource terminals,
    AppPaths paths,
    UsageOptions options,
    TimeProvider time,
    IProviderRegistry? providerRegistry = null) : IDisposable
{
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Dictionary<string, FileCheckpointState> _fileCheckpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _turnHashes = new(StringComparer.Ordinal);
    private bool _checkpointsLoaded;

    private sealed record FileCheckpointRow(
        string File_Path,
        string Provider,
        long File_Size,
        long Mtime_Ms,
        string? Cli_Session_Id,
        string? Workspace_Path,
        long Last_Indexed_At);

    private sealed record FileCheckpointState(
        long FileSize,
        long MtimeMs,
        string? CliSessionId,
        string? WorkspacePath,
        string? MetaKey);

    private sealed record TicketLookup(string Id, string ProjectId, string IssueKey, string Title);

    private sealed record LogCandidate(
        ProviderKind Provider,
        string FilePath,
        string? CliSessionId,
        string? TerminalId,
        string? TicketId,
        string? TicketKey,
        string? ProjectId,
        string? FallbackModel,
        string? WorkspacePath,
        bool IsSubagent = false,
        string? SubagentId = null);

    private sealed record ReconcileTurnRow(
        string Id,
        string Source_Kind,
        string? Session_Id,
        string? Project_Id,
        string? Ticket_Id,
        string? Ticket_Key,
        string Model,
        long Input_Tokens,
        long Output_Tokens,
        double? Reported_Cost_Usd,
        long Started_At);

    public async Task SyncAsync(long queryStartMs, CancellationToken ct = default)
    {
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureCheckpointsLoadedAsync(ct).ConfigureAwait(false);

            var structuredSessions = await sessions.ListUsageSinceAsync(queryStartMs, ct).ConfigureAwait(false);
            var projectList = await projects.ListAsync(ct).ConfigureAwait(false);
            var (ticketsById, ticketsByKey) = await BuildTicketIndexAsync(projectList, structuredSessions, ct).ConfigureAwait(false);
            var terminalDescriptors = terminals.ListTerminals();

            var workspaceToTicket = new Dictionary<string, (string ProjectId, string TicketId, string? TicketKey)>(StringComparer.OrdinalIgnoreCase);
            var cliSessionToStructuredMeta = new Dictionary<(ProviderKind, string), (string? SessionId, string? ProjectId, string? TicketId, string? Model)>();

            var turnsToUpsert = new List<UsageTurnSample>();
            var touchedCliKeys = new HashSet<(ProviderKind Provider, string CliSessionId)>();

            // 1. Collect structured session turns (skip unchanged rows via in-memory fingerprint).
            foreach (var session in structuredSessions)
            {
                if (!string.IsNullOrWhiteSpace(session.WorkspacePath) && !string.IsNullOrWhiteSpace(session.TicketId))
                {
                    var normalizedWs = NormalizePath(session.WorkspacePath);
                    if (!workspaceToTicket.ContainsKey(normalizedWs))
                    {
                        ticketsById.TryGetValue(session.TicketId, out var ticketInfo);
                        workspaceToTicket[normalizedWs] = (session.ProjectId, session.TicketId, ticketInfo?.IssueKey);
                    }
                }

                if (!string.IsNullOrWhiteSpace(session.CliSessionId))
                {
                    var cliKey = (session.Provider, session.CliSessionId.Trim());
                    cliSessionToStructuredMeta.TryAdd(cliKey, (session.SessionId, session.ProjectId, session.TicketId, session.Model));
                }

                var extracted = StructuredUsageParser.ExtractTurns(session);
                foreach (var rawSample in extracted)
                {
                    var ticketKey = rawSample.TicketKey;
                    if (ticketKey is null && !string.IsNullOrWhiteSpace(rawSample.TicketId) && ticketsById.TryGetValue(rawSample.TicketId, out var tInfo))
                    {
                        ticketKey = tInfo.IssueKey;
                    }

                    var sample = ticketKey is null ? rawSample : rawSample with { TicketKey = ticketKey };
                    if (ShouldUpsertTurn(sample))
                    {
                        turnsToUpsert.Add(sample);
                        if (!string.IsNullOrWhiteSpace(sample.CliSessionId))
                        {
                            touchedCliKeys.Add((sample.Provider, sample.CliSessionId));
                        }
                    }
                }
            }

            foreach (var terminal in terminalDescriptors)
            {
                if (!string.IsNullOrWhiteSpace(terminal.WorkspacePath) && !string.IsNullOrWhiteSpace(terminal.TicketId))
                {
                    workspaceToTicket[NormalizePath(terminal.WorkspacePath)] = (terminal.ProjectId, terminal.TicketId, terminal.TicketKey);
                }
            }

            // 2. Discover candidate terminal JSONL logs (plus Claude subagent logs) and parse ONLY changed/new files.
            var logCandidates = CollectLogCandidates(structuredSessions, terminalDescriptors, projectList, queryStartMs);
            var checkpointsToUpsert = new List<FileCheckpointRow>();
            var observedQuotas = new Dictionary<ProviderKind, ProviderQuotaDto>();
            var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Deduplicate candidates by normalized path, preserving highest-fidelity metadata first.
            var uniqueCandidates = new List<LogCandidate>();
            foreach (var candidate in logCandidates)
            {
                var normalizedPath = NormalizePath(candidate.FilePath);
                if (seenFilePaths.Add(normalizedPath))
                {
                    uniqueCandidates.Add(candidate with { FilePath = normalizedPath });
                }
            }

            // Discover Claude subagent files beside each discovered main Claude log.
            var subagentCandidates = new List<LogCandidate>();
            foreach (var candidate in uniqueCandidates)
            {
                if (candidate.Provider != ProviderKind.ClaudeCode || candidate.IsSubagent)
                {
                    continue;
                }

                var parentCliId = !string.IsNullOrWhiteSpace(candidate.CliSessionId)
                    ? candidate.CliSessionId.Trim()
                    : Path.GetFileNameWithoutExtension(candidate.FilePath);

                foreach (var subFile in TerminalLogReader.EnumerateClaudeSubagentLogs(candidate.FilePath, queryStartMs))
                {
                    var normSub = NormalizePath(subFile);
                    if (!seenFilePaths.Add(normSub))
                    {
                        continue;
                    }

                    subagentCandidates.Add(candidate with
                    {
                        FilePath = normSub,
                        CliSessionId = parentCliId,
                        IsSubagent = true,
                        SubagentId = Path.GetFileNameWithoutExtension(normSub),
                    });
                }
            }

            uniqueCandidates.AddRange(subagentCandidates);

            var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            foreach (var candidate in uniqueCandidates)
            {
                var stat = TryStatFile(candidate.FilePath);
                if (stat is null)
                {
                    continue;
                }

                var (fileSize, mtimeMs) = stat.Value;
                var metaKey = BuildMetaKey(candidate);
                if (_fileCheckpoints.TryGetValue(candidate.FilePath, out var existingCp)
                    && existingCp.FileSize == fileSize
                    && existingCp.MtimeMs == mtimeMs
                    && (existingCp.MetaKey is null || string.Equals(existingCp.MetaKey, metaKey, StringComparison.Ordinal)))
                {
                    // File size and mtime match checkpoint: skip reading/parsing completely.
                    if (existingCp.MetaKey is null)
                    {
                        _fileCheckpoints[candidate.FilePath] = existingCp with { MetaKey = metaKey };
                    }

                    continue;
                }

                var report = await TerminalLogReader.ReadUsageAsync(candidate.Provider, candidate.FilePath, ct).ConfigureAwait(false);
                if (report is null)
                {
                    _fileCheckpoints[candidate.FilePath] = new FileCheckpointState(fileSize, mtimeMs, candidate.CliSessionId, candidate.WorkspacePath, metaKey);
                    checkpointsToUpsert.Add(new FileCheckpointRow(
                        candidate.FilePath,
                        ProviderWireNames.ToWireName(candidate.Provider),
                        fileSize,
                        mtimeMs,
                        candidate.CliSessionId,
                        candidate.WorkspacePath,
                        nowMs));
                    continue;
                }

                if (report.ObservedQuota is { } obsQuota)
                {
                    if (!observedQuotas.TryGetValue(candidate.Provider, out var currentObs) || obsQuota.UpdatedAt > currentObs.UpdatedAt)
                    {
                        observedQuotas[candidate.Provider] = obsQuota;
                    }
                }

                var cliId = candidate.IsSubagent
                    ? (candidate.CliSessionId?.Trim() ?? report.CliSessionId?.Trim() ?? Path.GetFileNameWithoutExtension(candidate.FilePath))
                    : (!string.IsNullOrWhiteSpace(report.CliSessionId)
                        ? report.CliSessionId.Trim()
                        : candidate.CliSessionId?.Trim() ?? Path.GetFileNameWithoutExtension(candidate.FilePath));

                var resolvedMeta = ResolveCandidateMetadata(
                    candidate with { CliSessionId = cliId },
                    report,
                    cliSessionToStructuredMeta,
                    workspaceToTicket,
                    ticketsByKey,
                    projectList);

                if (resolvedMeta is not null)
                {
                    var terminalSamples = BuildTerminalSamples(report, resolvedMeta, cliId);
                    foreach (var sample in terminalSamples)
                    {
                        if (ShouldUpsertTurn(sample))
                        {
                            turnsToUpsert.Add(sample);
                        }
                    }

                    if (!resolvedMeta.IsSubagent && !string.IsNullOrWhiteSpace(cliId))
                    {
                        touchedCliKeys.Add((candidate.Provider, cliId));
                    }
                }

                _fileCheckpoints[candidate.FilePath] = new FileCheckpointState(fileSize, mtimeMs, cliId, resolvedMeta?.WorkspacePath ?? report.WorkspacePath, metaKey);
                checkpointsToUpsert.Add(new FileCheckpointRow(
                    candidate.FilePath,
                    ProviderWireNames.ToWireName(candidate.Provider),
                    fileSize,
                    mtimeMs,
                    cliId,
                    resolvedMeta?.WorkspacePath ?? report.WorkspacePath,
                    nowMs));
            }

            // 3. Persist only new/changed turns & checkpoints in one transaction, then reconcile resumed sessions.
            if (turnsToUpsert.Count > 0 || checkpointsToUpsert.Count > 0 || touchedCliKeys.Count > 0)
            {
                await db.WriteAsync(async (c, tx) =>
                {
                    foreach (var turn in turnsToUpsert)
                    {
                        await UpsertTurnAsync(c, tx, turn, ct).ConfigureAwait(false);
                    }

                    foreach (var cp in checkpointsToUpsert)
                    {
                        await UpsertCheckpointAsync(c, tx, cp, ct).ConfigureAwait(false);
                    }

                    foreach (var (provider, cliSessionId) in touchedCliKeys)
                    {
                        await ReconcileResumedSessionAsync(c, tx, provider, cliSessionId, ct).ConfigureAwait(false);
                    }
                }, ct).ConfigureAwait(false);

                foreach (var turn in turnsToUpsert)
                {
                    _turnHashes[turn.SourceKey] = ComputeTurnHash(turn);
                }
            }

            // 4. Passively report any newly observed Codex/Claude quotas to Providers when fresher than stored.
            if (observedQuotas.Count > 0 && providerRegistry is not null)
            {
                await ReportObservedQuotasAsync(observedQuotas, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public void Dispose() => _syncGate.Dispose();

    private async Task EnsureCheckpointsLoadedAsync(CancellationToken ct)
    {
        if (_checkpointsLoaded)
        {
            return;
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<FileCheckpointRow>(new CommandDefinition(
            "SELECT file_path, provider, file_size, mtime_ms, cli_session_id, workspace_path, last_indexed_at FROM usage_log_checkpoints",
            cancellationToken: ct)).ConfigureAwait(false);

        foreach (var row in rows)
        {
            _fileCheckpoints[row.File_Path] = new FileCheckpointState(
                row.File_Size,
                row.Mtime_Ms,
                row.Cli_Session_Id,
                row.Workspace_Path,
                MetaKey: null);
        }

        _checkpointsLoaded = true;
    }

    private async Task ReportObservedQuotasAsync(Dictionary<ProviderKind, ProviderQuotaDto> observedQuotas, CancellationToken ct)
    {
        var current = await quotas.ListQuotasAsync(ct).ConfigureAwait(false);
        var currentByProvider = current.ToDictionary(q => q.Provider, q => q.Quota);

        foreach (var (provider, observed) in observedQuotas)
        {
            if (provider == ProviderKind.GeminiCli || observed.Windows.Count == 0)
            {
                continue;
            }

            if (currentByProvider.TryGetValue(provider, out var stored) && stored is not null && observed.UpdatedAt <= stored.UpdatedAt)
            {
                continue;
            }

            try
            {
                await providerRegistry!.ReportQuotaAsync(provider, observed, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Passive quota update must never break GET /api/usage.
            }
        }
    }

    private static async Task UpsertTurnAsync(SqliteConnection c, SqliteTransaction tx, UsageTurnSample turn, CancellationToken ct)
    {
        await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO usage_turns (
                id, source_key, source_kind, session_id, terminal_id, project_id, ticket_id, ticket_key,
                cli_session_id, workflow_step, is_subagent, subagent_id, is_active, provider, model,
                started_at, first_token_at, ended_at, model_ms, tool_ms, status, error_code,
                input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens,
                context_used_tokens, context_window, reported_cost_usd, estimated_cost_usd, tool_calls
            )
            VALUES (
                @id, @sourceKey, @sourceKind, @sessionId, @terminalId, @projectId, @ticketId, @ticketKey,
                @cliSessionId, @workflowStep, @isSubagent, @subagentId, 1, @provider, @model,
                @startedAt, @firstTokenAt, @endedAt, @modelMs, @toolMs, @status, @errorCode,
                @inputTokens, @outputTokens, @cacheReadTokens, @cacheCreationTokens,
                @contextUsedTokens, @contextWindow, @reportedCostUsd, @estimatedCostUsd, @toolCalls
            )
            ON CONFLICT(source_key) DO UPDATE SET
                session_id = COALESCE(excluded.session_id, usage_turns.session_id),
                terminal_id = COALESCE(excluded.terminal_id, usage_turns.terminal_id),
                project_id = COALESCE(excluded.project_id, usage_turns.project_id),
                ticket_id = COALESCE(excluded.ticket_id, usage_turns.ticket_id),
                ticket_key = COALESCE(excluded.ticket_key, usage_turns.ticket_key),
                cli_session_id = COALESCE(excluded.cli_session_id, usage_turns.cli_session_id),
                workflow_step = COALESCE(excluded.workflow_step, usage_turns.workflow_step),
                model = CASE WHEN excluded.model <> '' THEN excluded.model ELSE usage_turns.model END,
                started_at = excluded.started_at,
                first_token_at = COALESCE(excluded.first_token_at, usage_turns.first_token_at),
                ended_at = COALESCE(excluded.ended_at, usage_turns.ended_at),
                model_ms = COALESCE(excluded.model_ms, usage_turns.model_ms),
                tool_ms = COALESCE(excluded.tool_ms, usage_turns.tool_ms),
                status = excluded.status,
                error_code = excluded.error_code,
                input_tokens = excluded.input_tokens,
                output_tokens = excluded.output_tokens,
                cache_read_tokens = excluded.cache_read_tokens,
                cache_creation_tokens = excluded.cache_creation_tokens,
                context_used_tokens = COALESCE(excluded.context_used_tokens, usage_turns.context_used_tokens),
                context_window = COALESCE(excluded.context_window, usage_turns.context_window),
                reported_cost_usd = excluded.reported_cost_usd,
                estimated_cost_usd = excluded.estimated_cost_usd,
                tool_calls = excluded.tool_calls
            """,
            new
            {
                id = Ulid.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, turn.StartedAt))),
                sourceKey = turn.SourceKey,
                sourceKind = turn.SourceKind,
                sessionId = turn.SessionId,
                terminalId = turn.TerminalId,
                projectId = turn.ProjectId,
                ticketId = turn.TicketId,
                ticketKey = turn.TicketKey,
                cliSessionId = turn.CliSessionId,
                workflowStep = turn.WorkflowStep,
                isSubagent = turn.IsSubagent ? 1 : 0,
                subagentId = turn.SubagentId,
                provider = ProviderWireNames.ToWireName(turn.Provider),
                model = turn.Model,
                startedAt = turn.StartedAt,
                firstTokenAt = turn.FirstTokenAt,
                endedAt = turn.EndedAt,
                modelMs = turn.ModelMs,
                toolMs = turn.ToolMs,
                status = turn.Status,
                errorCode = turn.ErrorCode,
                inputTokens = turn.InputTokens,
                outputTokens = turn.OutputTokens,
                cacheReadTokens = turn.CacheReadTokens,
                cacheCreationTokens = turn.CacheCreationTokens,
                contextUsedTokens = turn.ContextUsedTokens,
                contextWindow = turn.ContextWindow,
                reportedCostUsd = turn.ReportedCostUsd is { } rep ? (double?)rep : null,
                estimatedCostUsd = turn.EstimatedCostUsd is { } est ? (double?)est : null,
                toolCalls = turn.ToolCalls,
            },
            tx,
            cancellationToken: ct)).ConfigureAwait(false);
    }

    private static async Task UpsertCheckpointAsync(SqliteConnection c, SqliteTransaction tx, FileCheckpointRow cp, CancellationToken ct)
    {
        await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO usage_log_checkpoints (file_path, provider, file_size, mtime_ms, cli_session_id, workspace_path, last_indexed_at)
            VALUES (@filePath, @provider, @fileSize, @mtimeMs, @cliSessionId, @workspacePath, @lastIndexedAt)
            ON CONFLICT(file_path) DO UPDATE SET
                file_size = excluded.file_size,
                mtime_ms = excluded.mtime_ms,
                cli_session_id = excluded.cli_session_id,
                workspace_path = excluded.workspace_path,
                last_indexed_at = excluded.last_indexed_at
            """,
            new
            {
                filePath = cp.File_Path,
                provider = cp.Provider,
                fileSize = cp.File_Size,
                mtimeMs = cp.Mtime_Ms,
                cliSessionId = cp.Cli_Session_Id,
                workspacePath = cp.Workspace_Path,
                lastIndexedAt = cp.Last_Indexed_At,
            },
            tx,
            cancellationToken: ct)).ConfigureAwait(false);
    }

    private static async Task ReconcileResumedSessionAsync(
        SqliteConnection c,
        SqliteTransaction tx,
        ProviderKind provider,
        string cliSessionId,
        CancellationToken ct)
    {
        var providerWire = ProviderWireNames.ToWireName(provider);
        var rows = (await c.QueryAsync<ReconcileTurnRow>(new CommandDefinition(
            """
            SELECT id, source_kind, session_id, project_id, ticket_id, ticket_key, model,
                   input_tokens, output_tokens, reported_cost_usd, started_at
            FROM usage_turns
            WHERE provider = @provider AND cli_session_id = @cliSessionId AND is_subagent = 0
            ORDER BY started_at ASC, id ASC
            """,
            new
            {
                provider = providerWire,
                cliSessionId,
            },
            tx,
            cancellationToken: ct)).ConfigureAwait(false)).ToList();

        var structured = rows.Where(r => string.Equals(r.Source_Kind, "structured", StringComparison.Ordinal)).ToList();
        var terminal = rows.Where(r => string.Equals(r.Source_Kind, "terminal", StringComparison.Ordinal)).ToList();

        if (structured.Count == 0 || terminal.Count == 0)
        {
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE usage_turns SET is_active = 1 WHERE provider = @provider AND cli_session_id = @cliSessionId AND is_subagent = 0",
                new
                {
                    provider = providerWire,
                    cliSessionId,
                },
                tx,
                cancellationToken: ct)).ConfigureAwait(false);
            return;
        }

        var structuredTokens = structured.Sum(r => r.Input_Tokens + r.Output_Tokens);
        var terminalTokens = terminal.Sum(r => r.Input_Tokens + r.Output_Tokens);

        if (terminalTokens < structuredTokens && terminal.Count < structured.Count)
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE usage_turns
                SET is_active = CASE WHEN source_kind = 'structured' THEN 1 ELSE 0 END
                WHERE provider = @provider AND cli_session_id = @cliSessionId AND is_subagent = 0
                """,
                new
                {
                    provider = providerWire,
                    cliSessionId,
                },
                tx,
                cancellationToken: ct)).ConfigureAwait(false);
            return;
        }

        // Terminal JSONL is the fuller canonical source for this resumed CLI session.
        var fallbackProject = structured.Select(r => r.Project_Id).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var fallbackTicket = structured.Select(r => r.Ticket_Id).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var fallbackTicketKey = structured.Select(r => r.Ticket_Key).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var fallbackModel = structured.Select(r => r.Model).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;

        await c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE usage_turns
            SET is_active = CASE WHEN source_kind = 'terminal' THEN 1 ELSE 0 END,
                project_id = CASE WHEN source_kind = 'terminal' THEN COALESCE(project_id, @projectId) ELSE project_id END,
                ticket_id = CASE WHEN source_kind = 'terminal' THEN COALESCE(ticket_id, @ticketId) ELSE ticket_id END,
                ticket_key = CASE WHEN source_kind = 'terminal' THEN COALESCE(ticket_key, @ticketKey) ELSE ticket_key END,
                model = CASE WHEN source_kind = 'terminal' AND model = '' THEN @model ELSE model END
            WHERE provider = @provider AND cli_session_id = @cliSessionId AND is_subagent = 0
            """,
            new
            {
                provider = providerWire,
                cliSessionId,
                projectId = fallbackProject,
                ticketId = fallbackTicket,
                ticketKey = fallbackTicketKey,
                model = fallbackModel,
            },
            tx,
            cancellationToken: ct)).ConfigureAwait(false);

        if (provider == ProviderKind.ClaudeCode)
        {
            var structuredCost = structured.Where(r => r.Reported_Cost_Usd is not null).Sum(r => (decimal)r.Reported_Cost_Usd!.Value);
            var terminalCost = terminal.Where(r => r.Reported_Cost_Usd is not null).Sum(r => (decimal)r.Reported_Cost_Usd!.Value);
            if (structuredCost > terminalCost)
            {
                var lastTerminal = terminal[^1];
                var updatedCost = (decimal)(lastTerminal.Reported_Cost_Usd ?? 0d) + (structuredCost - terminalCost);
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE usage_turns SET reported_cost_usd = @cost WHERE id = @id",
                    new
                    {
                        cost = (double)updatedCost,
                        id = lastTerminal.Id,
                    },
                    tx,
                    cancellationToken: ct)).ConfigureAwait(false);
            }
        }
    }

    private static List<UsageTurnSample> BuildTerminalSamples(ParsedLogReport report, LogCandidate meta, string cliId)
    {
        var list = new List<UsageTurnSample>(report.Turns.Count);
        var fallbackModel = StructuredUsageParser.NormalizeModel(
            !string.IsNullOrWhiteSpace(report.Model) ? report.Model : meta.FallbackModel);

        var perTurnCostSum = report.Provider == ProviderKind.ClaudeCode
            ? report.Turns.Where(t => t.CostUsd is not null).Sum(t => t.CostUsd!.Value)
            : 0m;
        var sessionRemainderCost = report.Provider == ProviderKind.ClaudeCode
            && report.ReportedTotalCostUsd is { } reported
            && reported > perTurnCostSum
                ? reported - perTurnCostSum
                : 0m;

        var providerWire = ProviderWireNames.ToWireName(report.Provider);
        for (var i = 0; i < report.Turns.Count; i++)
        {
            var turn = report.Turns[i];
            var model = !string.IsNullOrWhiteSpace(turn.Model)
                ? StructuredUsageParser.NormalizeModel(turn.Model)
                : fallbackModel;

            decimal? reportedCost = report.Provider == ProviderKind.ClaudeCode ? turn.CostUsd : null;
            if (i == report.Turns.Count - 1 && sessionRemainderCost > 0m)
            {
                reportedCost = (reportedCost ?? 0m) + sessionRemainderCost;
            }

            var estimatedCost = turn.InputTokens > 0 || turn.OutputTokens > 0
                ? ModelPricing.EstimateCostUsd(
                    report.Provider,
                    model,
                    turn.InputTokens,
                    turn.OutputTokens,
                    turn.CacheReadTokens,
                    turn.CacheCreationTokens)
                : null;

            var turnKey = !string.IsNullOrWhiteSpace(turn.TurnId)
                ? turn.TurnId
                : i.ToString(CultureInfo.InvariantCulture);
            var sourceKey = meta.IsSubagent
                ? $"terminal:{providerWire}:{cliId}:subagent:{meta.SubagentId ?? "agent"}:{turnKey}"
                : $"terminal:{providerWire}:{cliId}:{turnKey}";

            list.Add(new UsageTurnSample(
                SourceKey: sourceKey,
                SourceKind: "terminal",
                SessionId: null,
                TerminalId: meta.TerminalId,
                ProjectId: meta.ProjectId,
                TicketId: meta.TicketId,
                TicketKey: meta.TicketKey,
                CliSessionId: cliId,
                WorkflowStep: null,
                IsSubagent: meta.IsSubagent,
                SubagentId: meta.SubagentId,
                Provider: report.Provider,
                Model: model,
                StartedAt: turn.TimestampMs,
                FirstTokenAt: null,
                EndedAt: turn.EndedAtMs,
                ModelMs: turn.ModelMs,
                ToolMs: turn.ToolMs,
                Status: turn.Status,
                ErrorCode: turn.ErrorCode,
                InputTokens: turn.InputTokens,
                OutputTokens: turn.OutputTokens,
                CacheReadTokens: turn.CacheReadTokens,
                CacheCreationTokens: turn.CacheCreationTokens,
                ContextUsedTokens: turn.ContextUsedTokens,
                ContextWindow: turn.ContextWindow ?? report.ContextWindow,
                ReportedCostUsd: reportedCost,
                EstimatedCostUsd: estimatedCost,
                ToolCalls: turn.ToolCalls));
        }

        return list;
    }

    private List<LogCandidate> CollectLogCandidates(
        IReadOnlyList<SessionUsageRecord> structuredSessions,
        IReadOnlyList<UsageTerminalDescriptor> terminalDescriptors,
        IReadOnlyList<ProjectDto> projectList,
        long queryStartMs)
    {
        var candidates = new List<LogCandidate>();
        var claudeProjectsDir = ResolveClaudeProjectsDir();
        var defaultCodexSessionsDir = ResolveCodexSessionsDir();

        // 1. Explicit terminals from ITerminalsModule (highest metadata fidelity).
        foreach (var term in terminalDescriptors)
        {
            if (string.IsNullOrWhiteSpace(term.CliSessionId))
            {
                continue;
            }

            var path = FindSessionLog(term.Provider, term.CliSessionId, term.WorkspacePath, term.CodexHomePath,
                claudeProjectsDir, defaultCodexSessionsDir);

            if (path is not null)
            {
                candidates.Add(new LogCandidate(
                    term.Provider,
                    path,
                    term.CliSessionId,
                    term.TerminalId,
                    term.TicketId,
                    term.TicketKey,
                    term.ProjectId,
                    term.Model,
                    term.WorkspacePath));
            }
        }

        // 2. Structured sessions that have a CliSessionId (catches terminal resumes from prior runs after restart).
        foreach (var session in structuredSessions)
        {
            if (string.IsNullOrWhiteSpace(session.CliSessionId))
            {
                continue;
            }

            var path = FindSessionLog(session.Provider, session.CliSessionId, session.WorkspacePath, null,
                claudeProjectsDir, defaultCodexSessionsDir);

            if (path is not null)
            {
                candidates.Add(new LogCandidate(
                    session.Provider,
                    path,
                    session.CliSessionId,
                    null,
                    session.TicketId,
                    null,
                    session.ProjectId,
                    session.Model,
                    session.WorkspacePath));
            }
        }

        // 3. Scan KanbanShift-owned workspace logs (isolated Codex sessions dir + Claude slugs matching KanbanShift workspaces).
        if (!options.ScanWorkspaceLogs)
        {
            return candidates;
        }

        foreach (var codexFile in TerminalLogReader.EnumerateCodexRolloutLogs(defaultCodexSessionsDir, queryStartMs))
        {
            candidates.Add(new LogCandidate(ProviderKind.Codex, codexFile, null, null, null, null, null, null, null));
        }

        var knownWorkspaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in structuredSessions)
        {
            if (!string.IsNullOrWhiteSpace(session.WorkspacePath))
            {
                knownWorkspaces.Add(NormalizePath(session.WorkspacePath));
            }
        }

        foreach (var term in terminalDescriptors)
        {
            if (!string.IsNullOrWhiteSpace(term.WorkspacePath))
            {
                knownWorkspaces.Add(NormalizePath(term.WorkspacePath));
            }
        }

        foreach (var project in projectList)
        {
            if (!string.IsNullOrWhiteSpace(project.RepoPath))
            {
                knownWorkspaces.Add(NormalizePath(project.RepoPath));
                EnumerateSiblingWorktrees(project.RepoPath, knownWorkspaces);
            }
        }

        EnumerateLegacyWorktrees(paths.Worktrees, knownWorkspaces);

        foreach (var ws in knownWorkspaces)
        {
            foreach (var claudeFile in TerminalLogReader.EnumerateClaudeWorkspaceLogs(claudeProjectsDir, ws, queryStartMs))
            {
                candidates.Add(new LogCandidate(ProviderKind.ClaudeCode, claudeFile, null, null, null, null, null, null, ws));
            }
        }

        return candidates;
    }

    private static LogCandidate? ResolveCandidateMetadata(
        LogCandidate candidate,
        ParsedLogReport report,
        Dictionary<(ProviderKind, string), (string? SessionId, string? ProjectId, string? TicketId, string? Model)> cliSessionToStructuredMeta,
        Dictionary<string, (string ProjectId, string TicketId, string? TicketKey)> workspaceToTicket,
        Dictionary<string, TicketLookup> ticketsByKey,
        IReadOnlyList<ProjectDto> projectList)
    {
        var ticketId = candidate.TicketId;
        var ticketKey = candidate.TicketKey;
        var projectId = candidate.ProjectId;
        var fallbackModel = candidate.FallbackModel;
        var workspace = !string.IsNullOrWhiteSpace(candidate.WorkspacePath) ? candidate.WorkspacePath : report.WorkspacePath;

        if (!string.IsNullOrWhiteSpace(candidate.CliSessionId)
            && cliSessionToStructuredMeta.TryGetValue((candidate.Provider, candidate.CliSessionId), out var structMeta))
        {
            projectId ??= structMeta.ProjectId;
            ticketId ??= structMeta.TicketId;
            if (string.IsNullOrWhiteSpace(fallbackModel))
            {
                fallbackModel = structMeta.Model;
            }
        }

        if (!string.IsNullOrWhiteSpace(workspace))
        {
            var normalizedWs = NormalizePath(workspace);
            if (workspaceToTicket.TryGetValue(normalizedWs, out var mapped))
            {
                projectId ??= mapped.ProjectId;
                ticketId ??= mapped.TicketId;
                ticketKey ??= mapped.TicketKey;
            }

            if (ticketId is null)
            {
                var leaf = Path.GetFileName(normalizedWs);
                if (!string.IsNullOrWhiteSpace(leaf) && ticketsByKey.TryGetValue(leaf, out var matchedTicket))
                {
                    ticketId = matchedTicket.Id;
                    ticketKey = matchedTicket.IssueKey;
                    projectId ??= matchedTicket.ProjectId;
                }
            }

            if (projectId is null)
            {
                foreach (var proj in projectList)
                {
                    if (string.IsNullOrWhiteSpace(proj.RepoPath))
                    {
                        continue;
                    }

                    var normRepo = NormalizePath(proj.RepoPath);
                    var siblingRoot = normRepo + ".worktrees";
                    if (normalizedWs.Equals(normRepo, StringComparison.OrdinalIgnoreCase)
                        || normalizedWs.StartsWith(siblingRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        projectId = proj.Id;
                        break;
                    }
                }
            }
        }

        if (candidate.CliSessionId is null
            && projectId is null
            && ticketId is null
            && candidate.Provider == ProviderKind.ClaudeCode
            && string.IsNullOrWhiteSpace(candidate.WorkspacePath))
        {
            return null;
        }

        return candidate with
        {
            TicketId = ticketId,
            TicketKey = ticketKey,
            ProjectId = projectId,
            FallbackModel = fallbackModel,
            WorkspacePath = workspace,
        };
    }

    private async Task<(Dictionary<string, TicketLookup> ById, Dictionary<string, TicketLookup> ByKey)> BuildTicketIndexAsync(
        IReadOnlyList<ProjectDto> projectList,
        IReadOnlyList<SessionUsageRecord> structuredSessions,
        CancellationToken ct)
    {
        var byId = new Dictionary<string, TicketLookup>(StringComparer.Ordinal);
        var byKey = new Dictionary<string, TicketLookup>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in projectList)
        {
            var projectTickets = await tickets.ListAsync(project.Id, ct).ConfigureAwait(false);
            foreach (var ticket in projectTickets)
            {
                var lookup = new TicketLookup(ticket.Id, project.Id, ticket.IssueKey, ticket.Title);
                byId[ticket.Id] = lookup;
                byKey[ticket.IssueKey] = lookup;
            }
        }

        foreach (var session in structuredSessions)
        {
            if (string.IsNullOrWhiteSpace(session.TicketId) || byId.ContainsKey(session.TicketId))
            {
                continue;
            }

            try
            {
                var detail = await tickets.GetAsync(session.TicketId, ct).ConfigureAwait(false);
                if (detail is not null)
                {
                    var lookup = new TicketLookup(detail.Id, detail.ProjectId, detail.IssueKey, detail.Title);
                    byId[detail.Id] = lookup;
                    byKey[detail.IssueKey] = lookup;
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // Ticket exists without ticket_versions rows.
            }
        }

        return (byId, byKey);
    }

    private bool ShouldUpsertTurn(UsageTurnSample sample)
    {
        var hash = ComputeTurnHash(sample);
        return !_turnHashes.TryGetValue(sample.SourceKey, out var existing) || existing != hash;
    }

    private static int ComputeTurnHash(UsageTurnSample s)
    {
        var h = new HashCode();
        h.Add(s.SourceKey, StringComparer.Ordinal);
        h.Add(s.SessionId, StringComparer.Ordinal);
        h.Add(s.TerminalId, StringComparer.Ordinal);
        h.Add(s.ProjectId, StringComparer.Ordinal);
        h.Add(s.TicketId, StringComparer.Ordinal);
        h.Add(s.CliSessionId, StringComparer.Ordinal);
        h.Add(s.WorkflowStep, StringComparer.Ordinal);
        h.Add(s.Provider);
        h.Add(s.Model, StringComparer.Ordinal);
        h.Add(s.StartedAt);
        h.Add(s.FirstTokenAt);
        h.Add(s.EndedAt);
        h.Add(s.ModelMs);
        h.Add(s.ToolMs);
        h.Add(s.Status, StringComparer.Ordinal);
        h.Add(s.ErrorCode, StringComparer.Ordinal);
        h.Add(s.InputTokens);
        h.Add(s.OutputTokens);
        h.Add(s.CacheReadTokens);
        h.Add(s.CacheCreationTokens);
        h.Add(s.ReportedCostUsd);
        h.Add(s.EstimatedCostUsd);
        h.Add(s.ToolCalls);
        return h.ToHashCode();
    }

    private static string BuildMetaKey(LogCandidate c) =>
        $"{c.TerminalId}|{c.ProjectId}|{c.TicketId}|{c.TicketKey}|{c.FallbackModel}|{c.IsSubagent}";

    private static (long FileSize, long MtimeMs)? TryStatFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            return (info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? FindSessionLog(
        ProviderKind provider,
        string sessionId,
        string? workspacePath,
        string? codexHome,
        string claudeProjectsDirectory,
        string defaultCodexSessionsDirectory)
    {
        if (provider == ProviderKind.ClaudeCode)
        {
            var id = sessionId.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? sessionId[..^6] : sessionId;
            return SessionLogLocator.FindClaudeSessionLog(workspacePath, id, claudeProjectsDirectory);
        }

        if (provider != ProviderKind.Codex)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(codexHome))
        {
            var sessionsDirectory = Path.Combine(codexHome, "sessions");
            if (!string.Equals(sessionsDirectory, defaultCodexSessionsDirectory, StringComparison.OrdinalIgnoreCase)
                && SessionLogLocator.FindCodexRolloutLogInDirectory(sessionsDirectory, sessionId) is { } found)
            {
                return found;
            }
        }

        return SessionLogLocator.FindCodexRolloutLogInDirectory(defaultCodexSessionsDirectory, sessionId);
    }

    private static void EnumerateSiblingWorktrees(string repoPath, HashSet<string> target)
    {
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
            var parent = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            var worktreesRoot = Path.Combine(parent, name + ".worktrees");
            if (!Directory.Exists(worktreesRoot))
            {
                return;
            }

            foreach (var dir in Directory.EnumerateDirectories(worktreesRoot))
            {
                target.Add(NormalizePath(dir));
            }
        }
        catch (IOException)
        {
            // Ignore inaccessible worktree roots.
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore inaccessible worktree roots.
        }
    }

    private static void EnumerateLegacyWorktrees(string legacyRoot, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(legacyRoot) || !Directory.Exists(legacyRoot))
        {
            return;
        }

        try
        {
            foreach (var projectDir in Directory.EnumerateDirectories(legacyRoot))
            {
                foreach (var ticketDir in Directory.EnumerateDirectories(projectDir))
                {
                    target.Add(NormalizePath(ticketDir));
                }
            }
        }
        catch (IOException)
        {
            // Ignore inaccessible legacy worktrees.
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore inaccessible legacy worktrees.
        }
    }

    private string ResolveClaudeProjectsDir()
    {
        if (!string.IsNullOrWhiteSpace(options.ClaudeProjectsDirectoryOverride))
        {
            return options.ClaudeProjectsDirectoryOverride;
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(profile) ? string.Empty : Path.Combine(profile, ".claude", "projects");
    }

    private string ResolveCodexSessionsDir()
    {
        if (!string.IsNullOrWhiteSpace(options.CodexSessionsDirectoryOverride))
        {
            return options.CodexSessionsDirectoryOverride;
        }

        return Path.Combine(paths.Providers, "codex", "sessions");
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }
}
