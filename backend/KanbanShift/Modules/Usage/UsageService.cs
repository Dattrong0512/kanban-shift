using KanbanShift.Infrastructure;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Usage.Contracts;

namespace KanbanShift.Modules.Usage;

/// <summary>
/// Aggregates token usage, Claude-only reported cost, live agent counts, and cached subscription quotas across
/// structured <c>agent_sessions</c> and terminal session JSONL logs, deduplicating resumed CLI sessions (D5, D21).
/// </summary>
internal sealed class UsageService(
    ISessionUsageQuery sessions,
    IProviderQuotaReader quotas,
    IProjectsFacade projects,
    ITickets tickets,
    ITerminalUsageSource terminals,
    AppPaths paths,
    UsageOptions options,
    TimeProvider time) : IUsageService
{
    public const int DefaultDays = 30;
    public const int MinDays = 1;
    public const int MaxDays = 90;

    private sealed record TicketLookup(string Id, string ProjectId, string IssueKey, string Title);

    private sealed record LogCandidate(
        ProviderKind Provider,
        string FilePath,
        string? CliSessionId,
        string? TicketId,
        string? TicketKey,
        string? ProjectId,
        string? FallbackModel,
        string? WorkspacePath);

    public async Task<UsageResponseDto> GetUsageAsync(int days = DefaultDays, string? projectId = null, CancellationToken ct = default)
    {
        var clampedDays = Math.Clamp(days, MinDays, MaxDays);
        var now = time.GetUtcNow();
        var todayUtc = now.UtcDateTime.Date;
        var dailyStartDate = todayUtc.AddDays(-(clampedDays - 1));
        var last7StartDate = todayUtc.AddDays(-6);
        var prev7StartDate = todayUtc.AddDays(-13);
        var queryStartDate = dailyStartDate < prev7StartDate ? dailyStartDate : prev7StartDate;
        var queryStartMs = new DateTimeOffset(queryStartDate, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var structuredSessions = await sessions.ListUsageSinceAsync(queryStartMs, ct).ConfigureAwait(false);
        var sessionCounts = await sessions.GetActivityCountsAsync(ct).ConfigureAwait(false);
        var providerQuotas = await quotas.ListQuotasAsync(ct).ConfigureAwait(false);
        var projectList = await projects.ListAsync(ct).ConfigureAwait(false);

        var (ticketsById, ticketsByKey) = await BuildTicketIndexAsync(projectList, structuredSessions, ct).ConfigureAwait(false);
        var terminalDescriptors = terminals.ListTerminals();
        var terminalCounts = terminals.GetLiveCounts();

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            structuredSessions = [.. structuredSessions.Where(s => string.Equals(s.ProjectId, projectId, StringComparison.Ordinal))];
            terminalDescriptors = [.. terminalDescriptors.Where(t => string.Equals(t.ProjectId, projectId, StringComparison.Ordinal))];
        }

        // Index structured sessions and their extracted turns.
        var structuredByCliKey = new Dictionary<(ProviderKind, string), List<(SessionUsageRecord Session, IReadOnlyList<UsageTurnSample> Turns)>>();
        var structuredWithoutCli = new List<(SessionUsageRecord Session, IReadOnlyList<UsageTurnSample> Turns)>();
        var structuredById = new Dictionary<string, SessionUsageRecord>(StringComparer.Ordinal);
        var workspaceToTicket = new Dictionary<string, (string ProjectId, string TicketId, string? TicketKey)>(StringComparer.OrdinalIgnoreCase);

        foreach (var session in structuredSessions)
        {
            structuredById[session.SessionId] = session;
            if (!string.IsNullOrWhiteSpace(session.WorkspacePath) && !string.IsNullOrWhiteSpace(session.TicketId))
            {
                var normalizedWs = NormalizePath(session.WorkspacePath);
                if (!workspaceToTicket.ContainsKey(normalizedWs))
                {
                    ticketsById.TryGetValue(session.TicketId, out var ticketInfo);
                    workspaceToTicket[normalizedWs] = (session.ProjectId, session.TicketId, ticketInfo?.IssueKey);
                }
            }

            var extracted = StructuredUsageParser.ExtractTurns(session);
            if (!string.IsNullOrWhiteSpace(session.CliSessionId))
            {
                var key = (session.Provider, session.CliSessionId.Trim());
                if (!structuredByCliKey.TryGetValue(key, out var group))
                {
                    group = [];
                    structuredByCliKey[key] = group;
                }

                group.Add((session, extracted));
            }
            else
            {
                structuredWithoutCli.Add((session, extracted));
            }
        }

        foreach (var terminal in terminalDescriptors)
        {
            if (!string.IsNullOrWhiteSpace(terminal.WorkspacePath) && !string.IsNullOrWhiteSpace(terminal.TicketId))
            {
                workspaceToTicket[NormalizePath(terminal.WorkspacePath)] = (terminal.ProjectId, terminal.TicketId, terminal.TicketKey);
            }
        }

        // Discover and read terminal JSONL logs (deduplicated by normalized file path and by (Provider, CliSessionId)).
        var logCandidates = CollectLogCandidates(
            structuredSessions,
            terminalDescriptors,
            projectList,
            queryStartMs,
            projectId);

        var terminalReportsByCliKey = new Dictionary<(ProviderKind, string), (ParsedLogReport Report, LogCandidate Meta)>();
        var seenFilePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in logCandidates)
        {
            var normalizedPath = NormalizePath(candidate.FilePath);
            if (!seenFilePaths.Add(normalizedPath))
            {
                continue;
            }

            var report = await TerminalLogReader.ReadUsageAsync(candidate.Provider, candidate.FilePath, ct).ConfigureAwait(false);
            if (report is null)
            {
                continue;
            }

            var cliId = !string.IsNullOrWhiteSpace(report.CliSessionId)
                ? report.CliSessionId.Trim()
                : candidate.CliSessionId?.Trim() ?? Path.GetFileNameWithoutExtension(candidate.FilePath);
            var key = (candidate.Provider, cliId);

            // If we scanned a directory log (without explicit terminal/session binding), ensure it belongs to a KanbanShift workspace.
            var resolvedMeta = ResolveCandidateMetadata(candidate, report, structuredById, workspaceToTicket, ticketsByKey, projectList);
            if (resolvedMeta is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(projectId)
                && !string.Equals(resolvedMeta.ProjectId, projectId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!terminalReportsByCliKey.TryGetValue(key, out var existing)
                || report.Turns.Count > existing.Report.Turns.Count)
            {
                terminalReportsByCliKey[key] = (report, resolvedMeta);
            }
        }

        // Merge structured sessions + terminal JSONL reports with resume deduplication by (Provider, CliSessionId).
        var allSamples = new List<UsageTurnSample>();

        foreach (var (_, turns) in structuredWithoutCli)
        {
            allSamples.AddRange(turns);
        }

        var handledCliKeys = new HashSet<(ProviderKind, string)>();
        foreach (var (key, structuredGroup) in structuredByCliKey)
        {
            handledCliKeys.Add(key);
            if (terminalReportsByCliKey.TryGetValue(key, out var terminalEntry))
            {
                MergeStructuredAndTerminal(structuredGroup, terminalEntry.Report, terminalEntry.Meta, allSamples);
            }
            else
            {
                foreach (var (_, turns) in structuredGroup)
                {
                    allSamples.AddRange(turns);
                }
            }
        }

        foreach (var (key, terminalEntry) in terminalReportsByCliKey)
        {
            if (handledCliKeys.Contains(key))
            {
                continue;
            }

            AppendTerminalSamples(terminalEntry.Report, terminalEntry.Meta, extraCostUsd: 0m, allSamples);
        }

        // Populate missing ticket lookups for any ticketIds discovered via terminals.
        await EnsureTicketsResolvedAsync(allSamples, ticketsById, ct).ConfigureAwait(false);

        return BuildResponse(
            clampedDays,
            now,
            todayUtc,
            dailyStartDate,
            last7StartDate,
            prev7StartDate,
            allSamples,
            ticketsById,
            sessionCounts.Running + terminalCounts.Running,
            sessionCounts.Waiting + terminalCounts.Waiting,
            providerQuotas);
    }

    private List<LogCandidate> CollectLogCandidates(
        IReadOnlyList<SessionUsageRecord> structuredSessions,
        IReadOnlyList<UsageTerminalDescriptor> terminalDescriptors,
        IReadOnlyList<ProjectDto> projectList,
        long queryStartMs,
        string? projectFilter)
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
            candidates.Add(new LogCandidate(ProviderKind.Codex, codexFile, null, null, null, null, null, null));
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
            if (!string.IsNullOrWhiteSpace(projectFilter) && !string.Equals(project.Id, projectFilter, StringComparison.Ordinal))
            {
                continue;
            }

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
                candidates.Add(new LogCandidate(ProviderKind.ClaudeCode, claudeFile, null, null, null, null, null, ws));
            }
        }

        return candidates;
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

    private LogCandidate? ResolveCandidateMetadata(
        LogCandidate candidate,
        ParsedLogReport report,
        Dictionary<string, SessionUsageRecord> structuredById,
        Dictionary<string, (string ProjectId, string TicketId, string? TicketKey)> workspaceToTicket,
        Dictionary<string, TicketLookup> ticketsByKey,
        IReadOnlyList<ProjectDto> projectList)
    {
        var ticketId = candidate.TicketId;
        var ticketKey = candidate.TicketKey;
        var projectId = candidate.ProjectId;
        var workspace = !string.IsNullOrWhiteSpace(candidate.WorkspacePath) ? candidate.WorkspacePath : report.WorkspacePath;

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

        // Accept explicit terminal/structured candidates unconditionally, plus any isolated Codex log or workspace-matched log.
        if (candidate.CliSessionId is null
            && projectId is null
            && ticketId is null
            && candidate.Provider == ProviderKind.ClaudeCode
            && string.IsNullOrWhiteSpace(candidate.WorkspacePath))
        {
            return null;
        }

        // Guard unused parameter warning while keeping structuredById available for future resumedFromSessionId lookup.
        _ = structuredById;

        return candidate with
        {
            TicketId = ticketId,
            TicketKey = ticketKey,
            ProjectId = projectId,
            WorkspacePath = workspace,
        };
    }

    private static void MergeStructuredAndTerminal(
        List<(SessionUsageRecord Session, IReadOnlyList<UsageTurnSample> Turns)> structuredGroup,
        ParsedLogReport terminalReport,
        LogCandidate terminalMeta,
        List<UsageTurnSample> output)
    {
        var structuredTurns = structuredGroup.SelectMany(x => x.Turns).ToList();
        var primarySession = structuredGroup[0].Session;
        var enrichedMeta = terminalMeta with
        {
            TicketId = terminalMeta.TicketId ?? primarySession.TicketId,
            ProjectId = terminalMeta.ProjectId ?? primarySession.ProjectId,
            FallbackModel = !string.IsNullOrWhiteSpace(terminalMeta.FallbackModel) ? terminalMeta.FallbackModel : primarySession.Model,
        };

        if (structuredTurns.Count == 0)
        {
            AppendTerminalSamples(terminalReport, enrichedMeta, extraCostUsd: 0m, output);
            return;
        }

        if (terminalReport.Turns.Count == 0)
        {
            output.AddRange(structuredTurns);
            return;
        }

        var structuredTotalTokens = structuredTurns.Sum(t => t.TotalTokens);
        var terminalTotalTokens = terminalReport.Turns.Sum(t => t.TotalTokens);
        var structuredCost = structuredTurns.Where(t => t.CostUsd is not null).Sum(t => t.CostUsd!.Value);

        // One CliSessionId corresponds to one CLI conversation log (Claude --resume / Codex resume append to the same JSONL).
        // Never add SQLite structured turns and JSONL turns together for the same CliSessionId: pick the fuller source and
        // preserve the highest reported Claude cost plus ticket/model metadata.
        if (terminalTotalTokens < structuredTotalTokens && terminalReport.Turns.Count < structuredTurns.Count)
        {
            output.AddRange(structuredTurns);
            return;
        }

        var terminalCost = ComputeTerminalReportedCost(terminalReport);
        var extraCost = primarySession.Provider == ProviderKind.ClaudeCode && structuredCost > terminalCost
            ? structuredCost - terminalCost
            : 0m;

        AppendTerminalSamples(terminalReport, enrichedMeta, extraCost, output);
    }

    private static decimal ComputeTerminalReportedCost(ParsedLogReport report)
    {
        if (report.Provider != ProviderKind.ClaudeCode)
        {
            return 0m;
        }

        var perTurnSum = report.Turns.Where(t => t.CostUsd is not null).Sum(t => t.CostUsd!.Value);
        if (report.ReportedTotalCostUsd is { } reported && reported > perTurnSum)
        {
            return reported;
        }

        return perTurnSum;
    }

    private static void AppendTerminalSamples(
        ParsedLogReport report,
        LogCandidate meta,
        decimal extraCostUsd,
        List<UsageTurnSample> output)
    {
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
        var trailingCost = report.Provider == ProviderKind.ClaudeCode ? sessionRemainderCost + extraCostUsd : 0m;

        for (var i = 0; i < report.Turns.Count; i++)
        {
            var turn = report.Turns[i];
            var model = !string.IsNullOrWhiteSpace(turn.Model)
                ? StructuredUsageParser.NormalizeModel(turn.Model)
                : fallbackModel;

            decimal? cost = report.Provider == ProviderKind.ClaudeCode ? turn.CostUsd : null;
            if (i == report.Turns.Count - 1 && trailingCost > 0m)
            {
                cost = (cost ?? 0m) + trailingCost;
            }

            output.Add(new UsageTurnSample(
                turn.TurnId,
                turn.TimestampMs,
                report.Provider,
                model,
                turn.InputTokens,
                turn.OutputTokens,
                turn.CacheReadTokens,
                turn.CacheCreationTokens,
                cost,
                meta.TicketId,
                meta.TicketKey,
                meta.ProjectId));
        }
    }

    private UsageResponseDto BuildResponse(
        int days,
        DateTimeOffset now,
        DateTime todayUtc,
        DateTime dailyStartDate,
        DateTime last7StartDate,
        DateTime prev7StartDate,
        List<UsageTurnSample> samples,
        Dictionary<string, TicketLookup> ticketsById,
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

        foreach (var sample in samples)
        {
            if (sample.TimestampMs <= 0)
            {
                continue;
            }

            var sampleDate = DateTimeOffset.FromUnixTimeMilliseconds(sample.TimestampMs).UtcDateTime.Date;
            if (sampleDate > todayUtc)
            {
                continue;
            }

            var totalTokens = sample.TotalTokens;

            if (sampleDate == todayUtc)
            {
                tokensToday += totalTokens;
                turnsToday++;
                var ticketIdent = sample.TicketId ?? sample.TicketKey;
                if (!string.IsNullOrWhiteSpace(ticketIdent))
                {
                    ticketsToday.Add(ticketIdent);
                }
            }

            if (sampleDate >= last7StartDate && sampleDate <= todayUtc)
            {
                tokens7Days += totalTokens;
                if (sample.Provider == ProviderKind.ClaudeCode && sample.CostUsd is { } cost)
                {
                    reportedCost7DaysUsd += cost;
                }
            }
            else if (sampleDate >= prev7StartDate && sampleDate < last7StartDate)
            {
                previous7DaysTokens += totalTokens;
            }

            if (sampleDate >= dailyStartDate && sampleDate <= todayUtc)
            {
                var dayStr = sampleDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                var dailyKey = (dayStr, sample.Provider, sample.Model);
                if (!dailyBuckets.TryGetValue(dailyKey, out var bucket))
                {
                    bucket = new MutableBucket();
                    dailyBuckets[dailyKey] = bucket;
                }

                bucket.InputTokens += sample.InputTokens;
                bucket.OutputTokens += sample.OutputTokens;
                bucket.Turns++;
                if (sample.Provider == ProviderKind.ClaudeCode && sample.CostUsd is { } dailyCost)
                {
                    bucket.ReportedCostUsd = (bucket.ReportedCostUsd ?? 0m) + dailyCost;
                }

                if (!string.IsNullOrWhiteSpace(sample.TicketId) || !string.IsNullOrWhiteSpace(sample.TicketKey))
                {
                    TicketLookup? lookup = null;
                    if (!string.IsNullOrWhiteSpace(sample.TicketId))
                    {
                        ticketsById.TryGetValue(sample.TicketId, out lookup);
                    }

                    var resolvedId = lookup?.Id ?? sample.TicketId ?? sample.TicketKey!;
                    var resolvedKey = lookup?.IssueKey ?? sample.TicketKey ?? sample.TicketId!;
                    var resolvedTitle = lookup?.Title ?? string.Empty;
                    var tKey = (resolvedId, sample.Provider, sample.Model);
                    if (!ticketBuckets.TryGetValue(tKey, out var tBucket))
                    {
                        tBucket = new MutableTicketBucket(resolvedId, resolvedKey, resolvedTitle);
                        ticketBuckets[tKey] = tBucket;
                    }

                    tBucket.InputTokens += sample.InputTokens;
                    tBucket.OutputTokens += sample.OutputTokens;
                    tBucket.Turns++;
                    if (sample.Provider == ProviderKind.ClaudeCode && sample.CostUsd is { } ticketCost)
                    {
                        tBucket.ReportedCostUsd = (tBucket.ReportedCostUsd ?? 0m) + ticketCost;
                    }
                }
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

        return new UsageResponseDto(days, now.ToUnixTimeMilliseconds(), summary, daily, byTicket, providerQuotas);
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

            var detail = await tickets.GetAsync(session.TicketId, ct).ConfigureAwait(false);
            if (detail is not null)
            {
                var lookup = new TicketLookup(detail.Id, detail.ProjectId, detail.IssueKey, detail.Title);
                byId[detail.Id] = lookup;
                byKey[detail.IssueKey] = lookup;
            }
        }

        return (byId, byKey);
    }

    private async Task EnsureTicketsResolvedAsync(
        List<UsageTurnSample> samples,
        Dictionary<string, TicketLookup> ticketsById,
        CancellationToken ct)
    {
        foreach (var sample in samples)
        {
            if (string.IsNullOrWhiteSpace(sample.TicketId) || ticketsById.ContainsKey(sample.TicketId))
            {
                continue;
            }

            var detail = await tickets.GetAsync(sample.TicketId, ct).ConfigureAwait(false);
            if (detail is not null)
            {
                ticketsById[detail.Id] = new TicketLookup(detail.Id, detail.ProjectId, detail.IssueKey, detail.Title);
            }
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
}
