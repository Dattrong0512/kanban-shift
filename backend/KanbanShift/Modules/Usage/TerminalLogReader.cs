using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Usage;

internal sealed record ParsedLogTurn(
    string? TurnId,
    long TimestampMs,
    string? Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    decimal? CostUsd,
    long? EndedAtMs = null,
    long? ModelMs = null,
    long? ToolMs = null,
    string Status = "ok",
    string? ErrorCode = null,
    int ToolCalls = 0,
    long? ContextUsedTokens = null,
    long? ContextWindow = null)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

internal sealed record ParsedLogReport(
    ProviderKind Provider,
    string? CliSessionId,
    string? WorkspacePath,
    string? Model,
    IReadOnlyList<ParsedLogTurn> Turns,
    decimal? ReportedTotalCostUsd,
    string FilePath,
    long? LastTimestampMs,
    ProviderQuotaDto? ObservedQuota = null,
    long? ContextWindow = null);

internal static class TerminalLogReader
{
    public static IEnumerable<string> EnumerateClaudeWorkspaceLogs(string projectsDirectory, string workspacePath, long minLastWriteMs)
    {
        var workspaceDirectory = Path.Combine(projectsDirectory, SessionLogLocator.ClaudeWorkspaceSlug(workspacePath));
        return EnumerateRecentLogs(workspaceDirectory, SearchOption.TopDirectoryOnly, minLastWriteMs);
    }

    public static IEnumerable<string> EnumerateClaudeSubagentLogs(string mainLogFilePath, long minLastWriteMs)
    {
        var dir = Path.GetDirectoryName(mainLogFilePath);
        var stem = Path.GetFileNameWithoutExtension(mainLogFilePath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem))
        {
            return [];
        }

        var subagentsDir = Path.Combine(dir, stem, "subagents");
        return EnumerateRecentLogs(subagentsDir, SearchOption.TopDirectoryOnly, minLastWriteMs);
    }

    public static IEnumerable<string> EnumerateCodexRolloutLogs(string sessionsDirectory, long minLastWriteMs) =>
        EnumerateRecentLogs(sessionsDirectory, SearchOption.AllDirectories, minLastWriteMs);

    private static IEnumerable<string> EnumerateRecentLogs(string directory, SearchOption scope, long minLastWriteMs)
    {
        if (!Directory.Exists(directory))
        {
            yield break;
        }

        var minUtc = DateTimeOffset.FromUnixTimeMilliseconds(minLastWriteMs).UtcDateTime;
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, "*.jsonl", scope);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var file in files)
        {
            DateTime lastWriteUtc;
            try
            {
                lastWriteUtc = File.GetLastWriteTimeUtc(file);
            }
            catch (IOException)
            {
                continue;
            }

            if (lastWriteUtc >= minUtc)
            {
                yield return file;
            }
        }
    }

    public static async Task<ParsedLogReport?> ReadUsageAsync(ProviderKind provider, string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        return provider switch
        {
            ProviderKind.ClaudeCode => await ReadClaudeAsync(filePath, ct).ConfigureAwait(false),
            ProviderKind.Codex => await ReadCodexAsync(filePath, ct).ConfigureAwait(false),
            _ => null,
        };
    }

    private static async Task<ParsedLogReport?> ReadClaudeAsync(string filePath, CancellationToken ct)
    {
        string? cliSessionId = null;
        string? workspacePath = null;
        string? lastModel = null;
        long? lastTimestampMs = null;
        long? reportedContextWindow = null;
        decimal? reportedTotalCostUsd = null;
        ProviderQuotaDto? observedQuota = null;

        var turnOrder = new List<string>();
        var turnsByKey = new Dictionary<string, ParsedLogTurn>(StringComparer.Ordinal);
        var pendingTools = new Dictionary<string, (string TurnKey, long StartedAtMs)>(StringComparer.Ordinal);
        ParsedLogTurn? resultFallbackTurn = null;
        var syntheticIndex = 0;

        try
        {
            await foreach (var root in ReadJsonObjectsAsync(filePath, ct).ConfigureAwait(false))
            {
                cliSessionId ??= StructuredUsageParser.ReadString(root, "sessionId")
                    ?? StructuredUsageParser.ReadString(root, "session_id");
                workspacePath ??= StructuredUsageParser.ReadString(root, "cwd");

                var ts = ParseTimestampMs(root) ?? FileTimestampFallback(filePath);
                var entryType = StructuredUsageParser.ReadString(root, "type");

                if (string.Equals(entryType, "rate_limit_event", StringComparison.Ordinal))
                {
                    if (StructuredUsageParser.TryGetObject(root, "rate_limit_info", out var rlInfo)
                        || StructuredUsageParser.TryGetObject(root, "rateLimitInfo", out rlInfo))
                    {
                        var parsedQuota = ParseClaudeRateLimitInfo(rlInfo, ts);
                        if (parsedQuota is not null && (observedQuota is null || parsedQuota.UpdatedAt >= observedQuota.UpdatedAt))
                        {
                            observedQuota = parsedQuota;
                        }
                    }

                    continue;
                }

                if (string.Equals(entryType, "cost-state", StringComparison.Ordinal))
                {
                    var totalCost = StructuredUsageParser.ReadDecimal(root, "totalCostUSD")
                        ?? StructuredUsageParser.ReadDecimal(root, "total_cost_usd")
                        ?? StructuredUsageParser.ReadDecimal(root, "costUSD");
                    if (totalCost is not null && (reportedTotalCostUsd is null || totalCost > reportedTotalCostUsd))
                    {
                        reportedTotalCostUsd = totalCost;
                    }

                    ReadClaudeModelContextWindow(root, lastModel, ref reportedContextWindow);

                    var startTime = StructuredUsageParser.ReadInt64(root, "startTime");
                    if (startTime is > 0 && (lastTimestampMs is null || startTime > lastTimestampMs))
                    {
                        lastTimestampMs = startTime;
                    }

                    continue;
                }

                if (string.Equals(entryType, "user", StringComparison.Ordinal))
                {
                    if (StructuredUsageParser.TryGetObject(root, "message", out var userMsg)
                        && userMsg.TryGetProperty("content", out var userContent)
                        && userContent.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in userContent.EnumerateArray())
                        {
                            if (block.ValueKind != JsonValueKind.Object
                                || !string.Equals(StructuredUsageParser.ReadString(block, "type"), "tool_result", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            var toolUseId = StructuredUsageParser.ReadString(block, "tool_use_id");
                            if (!string.IsNullOrWhiteSpace(toolUseId) && pendingTools.Remove(toolUseId, out var pending))
                            {
                                var elapsed = Math.Max(0, ts - pending.StartedAtMs);
                                if (turnsByKey.TryGetValue(pending.TurnKey, out var ownerTurn))
                                {
                                    turnsByKey[pending.TurnKey] = ownerTurn with
                                    {
                                        ToolMs = (ownerTurn.ToolMs ?? 0) + elapsed,
                                    };
                                }
                            }
                        }
                    }

                    continue;
                }

                if (string.Equals(entryType, "result", StringComparison.Ordinal))
                {
                    var resultCost = StructuredUsageParser.ReadDecimal(root, "total_cost_usd")
                        ?? StructuredUsageParser.ReadDecimal(root, "costUSD")
                        ?? StructuredUsageParser.ReadDecimal(root, "costUsd");
                    if (resultCost is not null && (reportedTotalCostUsd is null || resultCost > reportedTotalCostUsd))
                    {
                        reportedTotalCostUsd = resultCost;
                    }

                    ReadClaudeModelContextWindow(root, lastModel, ref reportedContextWindow);

                    var durationApiMs = PositiveOrNull(StructuredUsageParser.ReadInt64(root, "duration_api_ms")
                        ?? StructuredUsageParser.ReadInt64(root, "durationApiMs"));
                    var isError = StructuredUsageParser.ReadBool(root, "is_error") == true;
                    var subtype = StructuredUsageParser.ReadString(root, "subtype");
                    var errCode = StructuredUsageParser.ReadString(root, "error") ?? (isError ? subtype : null);
                    var status = isError ? ClassifyErrorStatus(errCode, StructuredUsageParser.ReadString(root, "result")) : "ok";

                    if (durationApiMs is not null && turnOrder.Count > 0)
                    {
                        var lastKey = turnOrder[^1];
                        if (turnsByKey.TryGetValue(lastKey, out var lastTurn) && lastTurn.ModelMs is null)
                        {
                            turnsByKey[lastKey] = lastTurn with
                            {
                                ModelMs = durationApiMs,
                                Status = isError ? status : lastTurn.Status,
                                ErrorCode = isError ? (errCode ?? lastTurn.ErrorCode) : lastTurn.ErrorCode,
                            };
                        }
                    }

                    if (StructuredUsageParser.TryGetObject(root, "usage", out var resultUsage))
                    {
                        var turn = ExtractClaudeTurn(
                            "result",
                            ts,
                            StructuredUsageParser.ReadString(root, "model") ?? lastModel,
                            resultUsage,
                            resultCost,
                            durationApiMs,
                            status,
                            errCode,
                            toolCalls: 0,
                            reportedContextWindow);
                        if (turn is not null)
                        {
                            resultFallbackTurn = turn;
                            lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);
                        }
                    }
                    else if (isError && turnOrder.Count == 0)
                    {
                        var errKey = $"result_err:{syntheticIndex++}";
                        turnOrder.Add(errKey);
                        turnsByKey[errKey] = new ParsedLogTurn(
                            errKey,
                            ts,
                            StructuredUsageParser.ReadString(root, "model") ?? lastModel,
                            0,
                            0,
                            0,
                            0,
                            resultCost,
                            EndedAtMs: ts,
                            ModelMs: durationApiMs,
                            Status: status,
                            ErrorCode: errCode);
                        lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);
                    }

                    continue;
                }

                if (string.Equals(entryType, "assistant", StringComparison.Ordinal)
                    && StructuredUsageParser.TryGetObject(root, "message", out var message))
                {
                    var model = StructuredUsageParser.ReadString(message, "model")
                        ?? StructuredUsageParser.ReadString(root, "model")
                        ?? lastModel;
                    if (!string.IsNullOrWhiteSpace(model))
                    {
                        lastModel = model;
                    }

                    var msgId = StructuredUsageParser.ReadString(message, "id")
                        ?? StructuredUsageParser.ReadString(root, "requestId");
                    var key = string.IsNullOrWhiteSpace(msgId) ? $"anon:{syntheticIndex++}" : msgId;
                    var entryCost = StructuredUsageParser.ReadDecimal(root, "costUSD")
                        ?? StructuredUsageParser.ReadDecimal(root, "total_cost_usd")
                        ?? StructuredUsageParser.ReadDecimal(root, "costUsd");
                    var assistantErr = StructuredUsageParser.ReadString(root, "error");
                    var status = string.IsNullOrWhiteSpace(assistantErr) ? "ok" : ClassifyErrorStatus(assistantErr, null);

                    var blockToolCalls = 0;
                    if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in content.EnumerateArray())
                        {
                            if (block.ValueKind == JsonValueKind.Object
                                && string.Equals(StructuredUsageParser.ReadString(block, "type"), "tool_use", StringComparison.Ordinal))
                            {
                                blockToolCalls++;
                                var toolId = StructuredUsageParser.ReadString(block, "id");
                                if (!string.IsNullOrWhiteSpace(toolId))
                                {
                                    pendingTools[toolId] = (key, ts);
                                }
                            }
                        }
                    }

                    if (StructuredUsageParser.TryGetObject(message, "usage", out var msgUsage))
                    {
                        var turn = ExtractClaudeTurn(
                            msgId,
                            ts,
                            model,
                            msgUsage,
                            entryCost,
                            modelMs: null,
                            status,
                            assistantErr,
                            blockToolCalls,
                            reportedContextWindow);
                        if (turn is null)
                        {
                            continue;
                        }

                        lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);

                        // Claude Code writes one assistant line per content block with the same message.id and identical usage.
                        if (turnsByKey.TryGetValue(key, out var existing))
                        {
                            turnsByKey[key] = MergeClaudeDuplicateTurn(existing, turn);
                        }
                        else
                        {
                            turnOrder.Add(key);
                            turnsByKey[key] = turn;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(assistantErr))
                    {
                        lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);
                        if (!turnsByKey.ContainsKey(key))
                        {
                            turnOrder.Add(key);
                            turnsByKey[key] = new ParsedLogTurn(
                                msgId ?? key,
                                ts,
                                model,
                                0,
                                0,
                                0,
                                0,
                                entryCost,
                                EndedAtMs: ts,
                                Status: status,
                                ErrorCode: assistantErr,
                                ToolCalls: blockToolCalls);
                        }
                    }
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        cliSessionId ??= Path.GetFileNameWithoutExtension(filePath);
        var turns = new List<ParsedLogTurn>(turnOrder.Count);
        foreach (var key in turnOrder)
        {
            var t = turnsByKey[key];
            if (reportedContextWindow is > 0 && t.ContextWindow is null)
            {
                t = t with
                {
                    ContextWindow = reportedContextWindow,
                };
            }

            turns.Add(t);
        }

        if (turns.Count == 0 && resultFallbackTurn is not null)
        {
            turns.Add(resultFallbackTurn);
        }

        if (turns.Count == 0 && reportedTotalCostUsd is null && observedQuota is null)
        {
            return null;
        }

        return new ParsedLogReport(
            ProviderKind.ClaudeCode,
            cliSessionId,
            workspacePath,
            lastModel,
            turns,
            reportedTotalCostUsd,
            filePath,
            lastTimestampMs,
            observedQuota,
            reportedContextWindow);
    }

    private static void ReadClaudeModelContextWindow(JsonElement root, string? activeModel, ref long? reportedContextWindow)
    {
        if (!StructuredUsageParser.TryGetObject(root, "modelUsage", out var modelUsage))
        {
            return;
        }

        foreach (var entry in modelUsage.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var window = PositiveOrNull(StructuredUsageParser.ReadInt64(entry.Value, "contextWindow"));
            if (window is not null
                && (activeModel is null || string.Equals(entry.Name, activeModel, StringComparison.OrdinalIgnoreCase)))
            {
                reportedContextWindow = window;
            }
        }
    }

    private static ParsedLogTurn? ExtractClaudeTurn(
        string? turnId,
        long ts,
        string? model,
        JsonElement usage,
        decimal? costUsd,
        long? modelMs,
        string status,
        string? errorCode,
        int toolCalls,
        long? contextWindow)
    {
        var rawInput = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "input_tokens") ?? StructuredUsageParser.ReadInt64(usage, "inputTokens") ?? 0);
        var cacheRead = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "cache_read_input_tokens") ?? StructuredUsageParser.ReadInt64(usage, "cacheReadInputTokens") ?? 0);
        var cacheCreate = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "cache_creation_input_tokens") ?? StructuredUsageParser.ReadInt64(usage, "cacheCreationInputTokens") ?? 0);
        var output = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "output_tokens") ?? StructuredUsageParser.ReadInt64(usage, "outputTokens") ?? 0);
        var totalInput = rawInput + cacheRead + cacheCreate;

        if (totalInput == 0 && output == 0 && costUsd is null && string.Equals(status, "ok", StringComparison.Ordinal))
        {
            return null;
        }

        var contextUsed = totalInput + output > 0 ? totalInput + output : (long?)null;
        return new ParsedLogTurn(
            turnId,
            ts,
            model,
            totalInput,
            output,
            cacheRead,
            cacheCreate,
            costUsd,
            EndedAtMs: null,
            ModelMs: modelMs,
            ToolMs: null,
            Status: status,
            ErrorCode: string.Equals(status, "ok", StringComparison.Ordinal) ? null : errorCode,
            ToolCalls: toolCalls,
            ContextUsedTokens: contextUsed,
            ContextWindow: contextWindow);
    }

    private static ParsedLogTurn MergeClaudeDuplicateTurn(ParsedLogTurn existing, ParsedLogTurn next)
    {
        var input = Math.Max(existing.InputTokens, next.InputTokens);
        var output = Math.Max(existing.OutputTokens, next.OutputTokens);
        var cacheRead = Math.Max(existing.CacheReadTokens, next.CacheReadTokens);
        var cacheCreate = Math.Max(existing.CacheCreationTokens, next.CacheCreationTokens);
        var cost = next.CostUsd is not null && existing.CostUsd is not null
            ? Math.Max(existing.CostUsd.Value, next.CostUsd.Value)
            : next.CostUsd ?? existing.CostUsd;
        var status = !string.Equals(next.Status, "ok", StringComparison.Ordinal) ? next.Status : existing.Status;
        var errCode = next.ErrorCode ?? existing.ErrorCode;

        return new ParsedLogTurn(
            existing.TurnId ?? next.TurnId,
            Math.Max(existing.TimestampMs, next.TimestampMs),
            string.IsNullOrWhiteSpace(next.Model) ? existing.Model : next.Model,
            input,
            output,
            cacheRead,
            cacheCreate,
            cost,
            EndedAtMs: next.EndedAtMs ?? existing.EndedAtMs,
            ModelMs: next.ModelMs ?? existing.ModelMs,
            ToolMs: existing.ToolMs,
            Status: status,
            ErrorCode: errCode,
            ToolCalls: existing.ToolCalls + next.ToolCalls,
            ContextUsedTokens: Math.Max(existing.ContextUsedTokens ?? 0, next.ContextUsedTokens ?? 0) is > 0 and var ctx ? ctx : null,
            ContextWindow: next.ContextWindow ?? existing.ContextWindow);
    }

    private static async Task<ParsedLogReport?> ReadCodexAsync(string filePath, CancellationToken ct)
    {
        string? cliSessionId = null;
        string? workspacePath = null;
        string? currentModel = null;
        long? lastTimestampMs = null;
        long? contextWindow = null;
        ProviderQuotaDto? observedQuota = null;

        long? prevTotalInput = null;
        long? prevTotalOutput = null;
        long? prevTotalCached = null;
        long? prevTotalCacheWrite = null;

        var pendingToolStarts = new Queue<long>();
        var pendingToolCalls = 0;
        long pendingToolMs = 0;
        var hasPendingToolMs = false;

        var turns = new List<ParsedLogTurn>();
        var turnIndex = 0;

        try
        {
            await foreach (var root in ReadJsonObjectsAsync(filePath, ct).ConfigureAwait(false))
            {
                var entryType = StructuredUsageParser.ReadString(root, "type");
                var hasPayload = StructuredUsageParser.TryGetObject(root, "payload", out var payload);
                var ts = ParseTimestampMs(root) ?? FileTimestampFallback(filePath);

                if (string.Equals(entryType, "session_meta", StringComparison.Ordinal) && hasPayload)
                {
                    cliSessionId ??= StructuredUsageParser.ReadString(payload, "id");
                    workspacePath ??= StructuredUsageParser.ReadString(payload, "cwd");
                    contextWindow ??= PositiveOrNull(StructuredUsageParser.ReadInt64(payload, "context_window"));
                    continue;
                }

                if (string.Equals(entryType, "turn_context", StringComparison.Ordinal) && hasPayload)
                {
                    var model = StructuredUsageParser.ReadString(payload, "model");
                    if (!string.IsNullOrWhiteSpace(model))
                    {
                        currentModel = model;
                    }

                    continue;
                }

                if (string.Equals(entryType, "event_msg", StringComparison.Ordinal) && hasPayload)
                {
                    var msgType = StructuredUsageParser.ReadString(payload, "type");
                    if (string.Equals(msgType, "task_started", StringComparison.Ordinal))
                    {
                        contextWindow = PositiveOrNull(StructuredUsageParser.ReadInt64(payload, "model_context_window")) ?? contextWindow;
                        continue;
                    }

                    if (msgType is "exec_command_begin" or "patch_apply_begin")
                    {
                        pendingToolCalls++;
                        pendingToolStarts.Enqueue(ts);
                        continue;
                    }

                    if (msgType is "exec_command_end" or "patch_apply_end")
                    {
                        if (pendingToolStarts.Count > 0)
                        {
                            pendingToolMs += Math.Max(0, ts - pendingToolStarts.Dequeue());
                            hasPendingToolMs = true;
                        }

                        continue;
                    }

                    if (string.Equals(msgType, "error", StringComparison.Ordinal))
                    {
                        var msg = StructuredUsageParser.ReadString(payload, "message") ?? StructuredUsageParser.ReadString(payload, "detail");
                        var code = StructuredUsageParser.ReadString(payload, "code");
                        var status = ClassifyErrorStatus(code, msg);
                        lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);
                        turns.Add(new ParsedLogTurn(
                            $"codex:err:{turnIndex++}",
                            ts,
                            currentModel,
                            0,
                            0,
                            0,
                            0,
                            CostUsd: null,
                            EndedAtMs: ts,
                            ToolMs: hasPendingToolMs ? pendingToolMs : null,
                            Status: status,
                            ErrorCode: code ?? (status == "rate_limited" ? "rate_limited" : "agent_error"),
                            ToolCalls: pendingToolCalls,
                            ContextWindow: contextWindow));
                        pendingToolCalls = 0;
                        pendingToolMs = 0;
                        hasPendingToolMs = false;
                        pendingToolStarts.Clear();
                        continue;
                    }

                    if (string.Equals(msgType, "turn_aborted", StringComparison.Ordinal))
                    {
                        var reason = StructuredUsageParser.ReadString(payload, "reason") ?? StructuredUsageParser.ReadString(payload, "message");
                        lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);
                        turns.Add(new ParsedLogTurn(
                            $"codex:aborted:{turnIndex++}",
                            ts,
                            currentModel,
                            0,
                            0,
                            0,
                            0,
                            CostUsd: null,
                            EndedAtMs: ts,
                            ToolMs: hasPendingToolMs ? pendingToolMs : null,
                            Status: "interrupted",
                            ErrorCode: reason ?? "interrupted",
                            ToolCalls: pendingToolCalls,
                            ContextWindow: contextWindow));
                        pendingToolCalls = 0;
                        pendingToolMs = 0;
                        hasPendingToolMs = false;
                        pendingToolStarts.Clear();
                        continue;
                    }
                }

                JsonElement tokenCountNode;
                if (string.Equals(entryType, "event_msg", StringComparison.Ordinal)
                    && hasPayload
                    && string.Equals(StructuredUsageParser.ReadString(payload, "type"), "token_count", StringComparison.Ordinal))
                {
                    tokenCountNode = payload;
                }
                else if (string.Equals(entryType, "token_count", StringComparison.Ordinal))
                {
                    tokenCountNode = hasPayload ? payload : root;
                }
                else
                {
                    continue;
                }

                // Passively extract Codex rollout rate_limits even if token totals did not change.
                if (StructuredUsageParser.TryGetObject(tokenCountNode, "rate_limits", out var rlObj)
                    || StructuredUsageParser.TryGetObject(tokenCountNode, "rateLimits", out rlObj))
                {
                    var quota = ParseCodexRateLimits(rlObj, ts);
                    if (quota is not null && (observedQuota is null || quota.UpdatedAt >= observedQuota.UpdatedAt))
                    {
                        observedQuota = quota;
                    }
                }

                if (!StructuredUsageParser.TryGetObject(tokenCountNode, "info", out var info))
                {
                    continue;
                }

                if (StructuredUsageParser.TryGetObject(info, "rate_limits", out var infoRl)
                    || StructuredUsageParser.TryGetObject(info, "rateLimits", out infoRl))
                {
                    var quota = ParseCodexRateLimits(infoRl, ts);
                    if (quota is not null && (observedQuota is null || quota.UpdatedAt >= observedQuota.UpdatedAt))
                    {
                        observedQuota = quota;
                    }
                }

                contextWindow = PositiveOrNull(
                    StructuredUsageParser.ReadInt64(info, "model_context_window")
                    ?? StructuredUsageParser.ReadInt64(info, "modelContextWindow")) ?? contextWindow;

                var hasTotal = StructuredUsageParser.TryGetObject(info, "total_token_usage", out var totalObj)
                    || StructuredUsageParser.TryGetObject(info, "total", out totalObj);
                var hasLast = StructuredUsageParser.TryGetObject(info, "last_token_usage", out var lastObj)
                    || StructuredUsageParser.TryGetObject(info, "last", out lastObj);

                long? lastContextUsed = null;
                if (hasLast)
                {
                    var li = Math.Max(0, StructuredUsageParser.ReadInt64(lastObj, "input_tokens") ?? StructuredUsageParser.ReadInt64(lastObj, "inputTokens") ?? 0);
                    var lo = Math.Max(0, StructuredUsageParser.ReadInt64(lastObj, "output_tokens") ?? StructuredUsageParser.ReadInt64(lastObj, "outputTokens") ?? 0);
                    var lt = StructuredUsageParser.ReadInt64(lastObj, "total_tokens") ?? StructuredUsageParser.ReadInt64(lastObj, "totalTokens") ?? (li + lo);
                    lastContextUsed = lt > 0 ? lt : null;
                }

                long deltaInput = 0;
                long deltaOutput = 0;
                long deltaCached = 0;
                long deltaCacheWrite = 0;

                if (hasTotal)
                {
                    var cumIn = Math.Max(0, StructuredUsageParser.ReadInt64(totalObj, "input_tokens") ?? StructuredUsageParser.ReadInt64(totalObj, "inputTokens") ?? 0);
                    var cumOut = Math.Max(0, StructuredUsageParser.ReadInt64(totalObj, "output_tokens") ?? StructuredUsageParser.ReadInt64(totalObj, "outputTokens") ?? 0);
                    var cumCached = Math.Max(0, StructuredUsageParser.ReadInt64(totalObj, "cached_input_tokens") ?? StructuredUsageParser.ReadInt64(totalObj, "cachedInputTokens") ?? 0);
                    var cumCacheWrite = Math.Max(0, StructuredUsageParser.ReadInt64(totalObj, "cache_write_input_tokens") ?? StructuredUsageParser.ReadInt64(totalObj, "cacheWriteInputTokens") ?? 0);

                    if (prevTotalInput is { } prevIn && prevTotalOutput is { } prevOut)
                    {
                        // Skip repeated token_count notifications carrying the exact same cumulative total.
                        if (cumIn <= prevIn && cumOut <= prevOut)
                        {
                            continue;
                        }

                        deltaInput = Math.Max(0, cumIn - prevIn);
                        deltaOutput = Math.Max(0, cumOut - prevOut);
                        deltaCached = Math.Max(0, cumCached - (prevTotalCached ?? 0));
                        deltaCacheWrite = Math.Max(0, cumCacheWrite - (prevTotalCacheWrite ?? 0));
                    }
                    else
                    {
                        deltaInput = cumIn;
                        deltaOutput = cumOut;
                        deltaCached = cumCached;
                        deltaCacheWrite = cumCacheWrite;
                    }

                    prevTotalInput = cumIn;
                    prevTotalOutput = cumOut;
                    prevTotalCached = cumCached;
                    prevTotalCacheWrite = cumCacheWrite;
                }
                else if (hasLast)
                {
                    deltaInput = Math.Max(0, StructuredUsageParser.ReadInt64(lastObj, "input_tokens") ?? StructuredUsageParser.ReadInt64(lastObj, "inputTokens") ?? 0);
                    deltaOutput = Math.Max(0, StructuredUsageParser.ReadInt64(lastObj, "output_tokens") ?? StructuredUsageParser.ReadInt64(lastObj, "outputTokens") ?? 0);
                    deltaCached = Math.Max(0, StructuredUsageParser.ReadInt64(lastObj, "cached_input_tokens") ?? StructuredUsageParser.ReadInt64(lastObj, "cachedInputTokens") ?? 0);
                    deltaCacheWrite = Math.Max(0, StructuredUsageParser.ReadInt64(lastObj, "cache_write_input_tokens") ?? StructuredUsageParser.ReadInt64(lastObj, "cacheWriteInputTokens") ?? 0);
                }

                if (deltaInput == 0 && deltaOutput == 0)
                {
                    continue;
                }

                lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);
                turns.Add(new ParsedLogTurn(
                    $"codex:{turnIndex++}",
                    ts,
                    currentModel,
                    deltaInput,
                    deltaOutput,
                    deltaCached,
                    deltaCacheWrite,
                    CostUsd: null,
                    EndedAtMs: null,
                    ModelMs: null,
                    ToolMs: hasPendingToolMs ? pendingToolMs : null,
                    Status: "ok",
                    ErrorCode: null,
                    ToolCalls: pendingToolCalls,
                    ContextUsedTokens: lastContextUsed ?? (deltaInput + deltaOutput),
                    ContextWindow: contextWindow));

                pendingToolCalls = 0;
                pendingToolMs = 0;
                hasPendingToolMs = false;
                pendingToolStarts.Clear();
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        if (turns.Count == 0 && observedQuota is null)
        {
            return null;
        }

        return new ParsedLogReport(
            ProviderKind.Codex,
            cliSessionId ?? ExtractCodexSessionIdFromFilename(filePath),
            workspacePath,
            currentModel,
            turns,
            ReportedTotalCostUsd: null,
            filePath,
            lastTimestampMs,
            observedQuota,
            contextWindow);
    }

    internal static ProviderQuotaDto? ParseCodexRateLimits(JsonElement rateLimits, long observedAtMs)
    {
        if (rateLimits.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var windows = new List<QuotaWindowDto>();
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (!StructuredUsageParser.TryGetObject(rateLimits, key, out var windowObj))
            {
                continue;
            }

            var used = StructuredUsageParser.ReadDouble(windowObj, "used_percent")
                ?? StructuredUsageParser.ReadDouble(windowObj, "usedPercent");
            if (used is null)
            {
                continue;
            }

            var minutes = StructuredUsageParser.ReadDouble(windowObj, "window_minutes")
                ?? StructuredUsageParser.ReadDouble(windowObj, "window_duration_mins")
                ?? StructuredUsageParser.ReadDouble(windowObj, "windowDurationMins");
            var resetsAt = NormalizeEpochMs(
                StructuredUsageParser.ReadDouble(windowObj, "resets_at")
                ?? StructuredUsageParser.ReadDouble(windowObj, "resetsAt"));
            var name = minutes is { } m && m > 0 ? FormatDuration(m) : key;
            var rounded = Math.Round(Math.Clamp(used.Value, 0, 100), 1);
            windows.Add(new QuotaWindowDto(name, rounded, resetsAt, rounded >= 100));
        }

        if (windows.Count == 0)
        {
            return null;
        }

        var reached = (rateLimits.TryGetProperty("rate_limit_reached_type", out var r1) && r1.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            || (rateLimits.TryGetProperty("rateLimitReachedType", out var r2) && r2.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined));
        var spendControl = StructuredUsageParser.ReadBool(rateLimits, "spend_control_reached") == true
            || StructuredUsageParser.ReadBool(rateLimits, "spendControlReached") == true;
        var limited = reached || spendControl || windows.Any(w => w.Limited);
        long? resets = limited
            ? windows.Where(w => w.Limited).Select(w => w.ResetsAt).Max()
              ?? windows.Select(w => w.ResetsAt).Min()
            : null;
        var plan = StructuredUsageParser.ReadString(rateLimits, "plan_type")
            ?? StructuredUsageParser.ReadString(rateLimits, "planType");

        return new ProviderQuotaDto(windows, limited, resets, false, plan, observedAtMs);
    }

    private static ProviderQuotaDto? ParseClaudeRateLimitInfo(JsonElement info, long observedAtMs)
    {
        var windows = new List<QuotaWindowDto>();
        if (StructuredUsageParser.TryGetObject(info, "unifiedWindows", out var unified))
        {
            foreach (var prop in unified.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var util = StructuredUsageParser.ReadDouble(prop.Value, "utilization") ?? 0;
                var resetsAt = NormalizeEpochMs(StructuredUsageParser.ReadDouble(prop.Value, "resetsAt"));
                var rejected = string.Equals(StructuredUsageParser.ReadString(prop.Value, "status"), "rejected", StringComparison.Ordinal);
                var name = prop.Name switch
                {
                    "five_hour" => "5h",
                    "seven_day" => "7d",
                    _ => prop.Name.Replace('_', ' '),
                };
                windows.Add(new QuotaWindowDto(name, Math.Round(util * 100, 1), resetsAt, rejected));
            }
        }
        else
        {
            var topUtil = StructuredUsageParser.ReadDouble(info, "utilization");
            var topRejected = string.Equals(StructuredUsageParser.ReadString(info, "status"), "rejected", StringComparison.Ordinal);
            if (topUtil is not null || topRejected)
            {
                var rlType = StructuredUsageParser.ReadString(info, "rateLimitType") ?? "limit";
                var name = rlType switch
                {
                    "five_hour" => "5h",
                    "seven_day" => "7d",
                    _ => rlType.Replace('_', ' '),
                };
                var resetsAt = NormalizeEpochMs(StructuredUsageParser.ReadDouble(info, "resetsAt"));
                windows.Add(new QuotaWindowDto(name, Math.Round((topUtil ?? (topRejected ? 1.0 : 0.0)) * 100, 1), resetsAt, topRejected));
            }
        }

        if (windows.Count == 0)
        {
            return null;
        }

        var usingOverage = StructuredUsageParser.ReadBool(info, "isUsingOverage") == true;
        var limited = !usingOverage && (string.Equals(StructuredUsageParser.ReadString(info, "status"), "rejected", StringComparison.Ordinal)
            || windows.Any(w => w.Limited));
        var resets = limited
            ? NormalizeEpochMs(StructuredUsageParser.ReadDouble(info, "resetsAt")) ?? windows.FirstOrDefault(w => w.Limited)?.ResetsAt
            : null;
        return new ProviderQuotaDto(windows, limited, resets, usingOverage, null, observedAtMs);
    }

    private static string ClassifyErrorStatus(string? code, string? message)
    {
        if (!string.IsNullOrWhiteSpace(code)
            && (code.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
                || code.Contains("429", StringComparison.OrdinalIgnoreCase)
                || code.Contains("usageLimit", StringComparison.OrdinalIgnoreCase)))
        {
            return "rate_limited";
        }

        if (!string.IsNullOrWhiteSpace(message)
            && (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || message.Contains("usage limit", StringComparison.OrdinalIgnoreCase)
                || message.Contains("429", StringComparison.OrdinalIgnoreCase)))
        {
            return "rate_limited";
        }

        if (!string.IsNullOrWhiteSpace(code)
            && (code.Contains("interrupt", StringComparison.OrdinalIgnoreCase)
                || code.Contains("abort", StringComparison.OrdinalIgnoreCase)))
        {
            return "interrupted";
        }

        return "error";
    }

    private static string FormatDuration(double minutes) => minutes switch
    {
        >= 1440 when minutes % 1440 == 0 => (minutes / 1440).ToString(CultureInfo.InvariantCulture) + "d",
        >= 60 when minutes % 60 == 0 => (minutes / 60).ToString(CultureInfo.InvariantCulture) + "h",
        _ => minutes.ToString(CultureInfo.InvariantCulture) + "m",
    };

    private static long? NormalizeEpochMs(double? raw)
    {
        if (raw is not { } value || !double.IsFinite(value) || value <= 0)
        {
            return null;
        }

        return value > 10_000_000_000d ? (long)value : (long)(value * 1000d);
    }

    private static long? PositiveOrNull(long? value) => value is > 0 ? value : null;

    private static async IAsyncEnumerable<JsonElement> ReadJsonObjectsAsync(
        string filePath,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            using (document)
            {
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    yield return document.RootElement;
                }
            }
        }
    }

    private static string? ExtractCodexSessionIdFromFilename(string filePath)
    {
        var stem = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(stem))
        {
            return null;
        }

        // Rollout filenames end with a 36-char GUID: rollout-YYYY-MM-DDTHH-mm-ss-<uuid>
        if (stem.Length >= 36)
        {
            var tail = stem[^36..];
            if (Guid.TryParse(tail, out _))
            {
                return tail;
            }
        }

        return stem;
    }

    private static long? ParseTimestampMs(JsonElement root)
    {
        if (!root.TryGetProperty("timestamp", out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var numeric))
        {
            return numeric > 10_000_000_000L ? numeric : numeric * 1000L;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var raw = prop.GetString();
            if (!string.IsNullOrWhiteSpace(raw)
                && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            {
                return dto.ToUnixTimeMilliseconds();
            }
        }

        return null;
    }

    private static long FileTimestampFallback(string filePath)
    {
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static long? MaxTimestamp(long? current, long candidate) =>
        current is null || candidate > current.Value ? candidate : current;
}
