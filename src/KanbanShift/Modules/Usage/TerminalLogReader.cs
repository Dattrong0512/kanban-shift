using System.Globalization;
using System.Text;
using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Usage;

internal sealed record ParsedLogTurn(
    string? TurnId,
    long TimestampMs,
    string? Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    decimal? CostUsd)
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
    long? LastTimestampMs);

/// <summary>
/// Discovers and parses Claude Code and Codex terminal session JSONL logs (D5: never reads credential files;
/// opens logs with <c>FileShare.ReadWrite | FileShare.Delete</c> so active CLIs are never locked).
/// Aligned with Phase 2's <c>ISessionLogReader</c> / <c>SessionLogLocator</c> contract for clean post-rebase delegation.
/// </summary>
internal static class TerminalLogReader
{
    public static string ClaudeWorkspaceSlug(string workspacePath)
    {
        var full = Path.GetFullPath(workspacePath);
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('-');
            }
        }

        return sb.ToString();
    }

    public static string? FindClaudeSessionLog(string claudeProjectsDir, string? workspacePath, string cliSessionId)
    {
        if (string.IsNullOrWhiteSpace(claudeProjectsDir) || string.IsNullOrWhiteSpace(cliSessionId) || !Directory.Exists(claudeProjectsDir))
        {
            return null;
        }

        var fileName = cliSessionId.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            ? cliSessionId
            : cliSessionId + ".jsonl";

        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            var direct = Path.Combine(claudeProjectsDir, ClaudeWorkspaceSlug(workspacePath), fileName);
            if (File.Exists(direct))
            {
                return direct;
            }
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(claudeProjectsDir))
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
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

        return null;
    }

    public static IEnumerable<string> EnumerateClaudeWorkspaceLogs(string claudeProjectsDir, string workspacePath, long minLastWriteUnixMs)
    {
        if (string.IsNullOrWhiteSpace(claudeProjectsDir) || string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(claudeProjectsDir))
        {
            yield break;
        }

        var slugDir = Path.Combine(claudeProjectsDir, ClaudeWorkspaceSlug(workspacePath));
        if (!Directory.Exists(slugDir))
        {
            yield break;
        }

        var minUtc = DateTimeOffset.FromUnixTimeMilliseconds(minLastWriteUnixMs).UtcDateTime;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(slugDir, "*.jsonl", SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (IOException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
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

    public static string? FindCodexRolloutLog(string codexSessionsDir, string cliSessionId)
    {
        if (string.IsNullOrWhiteSpace(codexSessionsDir) || string.IsNullOrWhiteSpace(cliSessionId) || !Directory.Exists(codexSessionsDir))
        {
            return null;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(codexSessionsDir, "*.jsonl", SearchOption.AllDirectories))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Contains(cliSessionId, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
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

        return null;
    }

    public static IEnumerable<string> EnumerateCodexRolloutLogs(string codexSessionsDir, long minLastWriteUnixMs)
    {
        if (string.IsNullOrWhiteSpace(codexSessionsDir) || !Directory.Exists(codexSessionsDir))
        {
            yield break;
        }

        var minUtc = DateTimeOffset.FromUnixTimeMilliseconds(minLastWriteUnixMs).UtcDateTime;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(codexSessionsDir, "*.jsonl", SearchOption.AllDirectories).ToArray();
        }
        catch (IOException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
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
        decimal? reportedTotalCostUsd = null;

        var turnOrder = new List<string>();
        var turnsByKey = new Dictionary<string, ParsedLogTurn>(StringComparer.Ordinal);
        ParsedLogTurn? resultFallbackTurn = null;
        var syntheticIndex = 0;

        try
        {
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    cliSessionId ??= StructuredUsageParser.ReadString(root, "sessionId")
                        ?? StructuredUsageParser.ReadString(root, "session_id");
                    workspacePath ??= StructuredUsageParser.ReadString(root, "cwd");

                    var ts = ParseTimestampMs(root) ?? FileTimestampFallback(filePath);
                    var entryType = StructuredUsageParser.ReadString(root, "type");

                    if (string.Equals(entryType, "cost-state", StringComparison.Ordinal))
                    {
                        var totalCost = StructuredUsageParser.ReadDecimal(root, "totalCostUSD")
                            ?? StructuredUsageParser.ReadDecimal(root, "total_cost_usd")
                            ?? StructuredUsageParser.ReadDecimal(root, "costUSD");
                        if (totalCost is not null && (reportedTotalCostUsd is null || totalCost > reportedTotalCostUsd))
                        {
                            reportedTotalCostUsd = totalCost;
                        }

                        var startTime = StructuredUsageParser.ReadInt64(root, "startTime");
                        if (startTime is > 0 && (lastTimestampMs is null || startTime > lastTimestampMs))
                        {
                            lastTimestampMs = startTime;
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

                        if (StructuredUsageParser.TryGetObject(root, "usage", out var resultUsage))
                        {
                            var turn = ExtractClaudeTurn("result", ts, StructuredUsageParser.ReadString(root, "model") ?? lastModel, resultUsage, resultCost);
                            if (turn is not null)
                            {
                                resultFallbackTurn = turn;
                                lastTimestampMs = MaxTimestamp(lastTimestampMs, ts);
                            }
                        }

                        continue;
                    }

                    if (string.Equals(entryType, "assistant", StringComparison.Ordinal)
                        && StructuredUsageParser.TryGetObject(root, "message", out var message)
                        && StructuredUsageParser.TryGetObject(message, "usage", out var msgUsage))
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

                        var turn = ExtractClaudeTurn(msgId, ts, model, msgUsage, entryCost);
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
            turns.Add(turnsByKey[key]);
        }

        if (turns.Count == 0 && resultFallbackTurn is not null)
        {
            turns.Add(resultFallbackTurn);
        }

        if (turns.Count == 0 && reportedTotalCostUsd is null)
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
            lastTimestampMs);
    }

    private static ParsedLogTurn? ExtractClaudeTurn(string? turnId, long ts, string? model, JsonElement usage, decimal? costUsd)
    {
        var rawInput = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "input_tokens") ?? StructuredUsageParser.ReadInt64(usage, "inputTokens") ?? 0);
        var cacheRead = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "cache_read_input_tokens") ?? StructuredUsageParser.ReadInt64(usage, "cacheReadInputTokens") ?? 0);
        var cacheCreate = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "cache_creation_input_tokens") ?? StructuredUsageParser.ReadInt64(usage, "cacheCreationInputTokens") ?? 0);
        var output = Math.Max(0, StructuredUsageParser.ReadInt64(usage, "output_tokens") ?? StructuredUsageParser.ReadInt64(usage, "outputTokens") ?? 0);
        var totalInput = rawInput + cacheRead + cacheCreate;

        if (totalInput == 0 && output == 0 && costUsd is null)
        {
            return null;
        }

        return new ParsedLogTurn(turnId, ts, model, totalInput, output, cacheRead, cacheCreate, costUsd);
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

        return new ParsedLogTurn(
            existing.TurnId ?? next.TurnId,
            Math.Max(existing.TimestampMs, next.TimestampMs),
            string.IsNullOrWhiteSpace(next.Model) ? existing.Model : next.Model,
            input,
            output,
            cacheRead,
            cacheCreate,
            cost);
    }

    private static async Task<ParsedLogReport?> ReadCodexAsync(string filePath, CancellationToken ct)
    {
        string? cliSessionId = null;
        string? workspacePath = null;
        string? currentModel = null;
        long? lastTimestampMs = null;

        long? prevTotalInput = null;
        long? prevTotalOutput = null;
        long? prevTotalCached = null;
        long? prevTotalCacheWrite = null;

        var turns = new List<ParsedLogTurn>();
        var turnIndex = 0;

        try
        {
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var entryType = StructuredUsageParser.ReadString(root, "type");
                    var hasPayload = StructuredUsageParser.TryGetObject(root, "payload", out var payload);

                    if (string.Equals(entryType, "session_meta", StringComparison.Ordinal) && hasPayload)
                    {
                        cliSessionId ??= StructuredUsageParser.ReadString(payload, "id");
                        workspacePath ??= StructuredUsageParser.ReadString(payload, "cwd");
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

                    if (!StructuredUsageParser.TryGetObject(tokenCountNode, "info", out var info))
                    {
                        continue;
                    }

                    var ts = ParseTimestampMs(root) ?? FileTimestampFallback(filePath);
                    var hasTotal = StructuredUsageParser.TryGetObject(info, "total_token_usage", out var totalObj)
                        || StructuredUsageParser.TryGetObject(info, "total", out totalObj);
                    var hasLast = StructuredUsageParser.TryGetObject(info, "last_token_usage", out var lastObj)
                        || StructuredUsageParser.TryGetObject(info, "last", out lastObj);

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
                        CostUsd: null));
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

        if (turns.Count == 0)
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
            lastTimestampMs);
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
