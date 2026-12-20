using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Usage;

internal sealed record UsageTurnSample(
    string? TurnId,
    long TimestampMs,
    ProviderKind Provider,
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    decimal? CostUsd,
    string? TicketId,
    string? TicketKey,
    string? ProjectId)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>
/// Extracts normalized per-turn token and reported-cost samples from structured <c>agent_sessions.usage_json</c>
/// and <c>session_events(turnCompleted)</c> payloads. Cost is reported strictly for Claude Code.
/// </summary>
internal static class StructuredUsageParser
{
    public static IReadOnlyList<UsageTurnSample> ExtractTurns(SessionUsageRecord session)
    {
        var model = NormalizeModel(session.Model);
        if (session.Turns.Count > 0)
        {
            var extracted = ExtractFromTurnEvents(session, model);
            if (extracted.Count > 0)
            {
                return extracted;
            }
        }

        if (session.Usage is not { } usage)
        {
            return [];
        }

        var fallbackTimestamp = session.EndedAt ?? session.StartedAt ?? session.CreatedAt;
        var parsed = ParseUsagePayload(session.Provider, usage, previousCodexInput: null, previousCodexOutput: null, preferTotal: true);
        if (parsed is null)
        {
            return [];
        }

        var turns = Math.Max(1, ExtractTurnCount(usage));
        var sample = new UsageTurnSample(
            TurnId: $"{session.SessionId}:summary",
            TimestampMs: fallbackTimestamp,
            Provider: session.Provider,
            Model: parsed.Model ?? model,
            InputTokens: parsed.InputTokens,
            OutputTokens: parsed.OutputTokens,
            CacheReadTokens: parsed.CacheReadTokens,
            CacheCreationTokens: parsed.CacheCreationTokens,
            CostUsd: session.Provider == ProviderKind.ClaudeCode ? parsed.CostUsd : null,
            TicketId: session.TicketId,
            TicketKey: null,
            ProjectId: session.ProjectId);

        if (turns == 1)
        {
            return [sample];
        }

        // Preserve accurate turn count when a summary payload explicitly carried num_turns > 1.
        var list = new List<UsageTurnSample>(turns)
        {
            sample,
        };
        for (var i = 1; i < turns; i++)
        {
            list.Add(sample with
            {
                TurnId = $"{session.SessionId}:summary:{i}",
                InputTokens = 0,
                OutputTokens = 0,
                CacheReadTokens = 0,
                CacheCreationTokens = 0,
                CostUsd = null,
            });
        }

        return list;
    }

    private static List<UsageTurnSample> ExtractFromTurnEvents(SessionUsageRecord session, string defaultModel)
    {
        var results = new List<UsageTurnSample>(session.Turns.Count);
        long? prevCodexIn = null;
        long? prevCodexOut = null;

        for (var i = 0; i < session.Turns.Count; i++)
        {
            var turn = session.Turns[i];
            if (turn.Usage is not { } usage)
            {
                continue;
            }

            var parsed = ParseUsagePayload(session.Provider, usage, prevCodexIn, prevCodexOut, preferTotal: false);
            if (parsed is null)
            {
                continue;
            }

            if (session.Provider == ProviderKind.Codex && parsed.CumulativeInput is { } cumIn && parsed.CumulativeOutput is { } cumOut)
            {
                prevCodexIn = cumIn;
                prevCodexOut = cumOut;
            }

            if (parsed.InputTokens == 0 && parsed.OutputTokens == 0 && parsed.CostUsd is null)
            {
                continue;
            }

            results.Add(new UsageTurnSample(
                TurnId: $"{session.SessionId}:turn:{i}",
                TimestampMs: turn.At,
                Provider: session.Provider,
                Model: parsed.Model ?? defaultModel,
                InputTokens: parsed.InputTokens,
                OutputTokens: parsed.OutputTokens,
                CacheReadTokens: parsed.CacheReadTokens,
                CacheCreationTokens: parsed.CacheCreationTokens,
                CostUsd: session.Provider == ProviderKind.ClaudeCode ? parsed.CostUsd : null,
                TicketId: session.TicketId,
                TicketKey: null,
                ProjectId: session.ProjectId));
        }

        return results;
    }

    private sealed record ParsedPayload(
        long InputTokens,
        long OutputTokens,
        long CacheReadTokens,
        long CacheCreationTokens,
        decimal? CostUsd,
        string? Model,
        long? CumulativeInput = null,
        long? CumulativeOutput = null);

    private static ParsedPayload? ParseUsagePayload(
        ProviderKind provider,
        JsonElement root,
        long? previousCodexInput,
        long? previousCodexOutput,
        bool preferTotal)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return provider switch
        {
            ProviderKind.ClaudeCode => ParseClaudePayload(root),
            ProviderKind.Codex => ParseCodexPayload(root, previousCodexInput, previousCodexOutput, preferTotal),
            ProviderKind.GeminiCli => ParseGeminiPayload(root),
            _ => null,
        };
    }

    private static ParsedPayload? ParseClaudePayload(JsonElement root)
    {
        var cost = ReadDecimal(root, "costUsd")
            ?? ReadDecimal(root, "total_cost_usd")
            ?? ReadDecimal(root, "costUSD")
            ?? ReadDecimal(root, "totalCostUSD");

        var usageObj = root.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : root;

        var rawInput = ReadInt64(usageObj, "input_tokens") ?? ReadInt64(usageObj, "inputTokens") ?? 0;
        var cacheRead = ReadInt64(usageObj, "cache_read_input_tokens") ?? ReadInt64(usageObj, "cacheReadInputTokens") ?? 0;
        var cacheCreate = ReadInt64(usageObj, "cache_creation_input_tokens") ?? ReadInt64(usageObj, "cacheCreationInputTokens") ?? 0;
        var output = ReadInt64(usageObj, "output_tokens") ?? ReadInt64(usageObj, "outputTokens") ?? 0;
        var totalInput = Math.Max(0, rawInput) + Math.Max(0, cacheRead) + Math.Max(0, cacheCreate);
        var totalOutput = Math.Max(0, output);

        if (totalInput == 0 && totalOutput == 0 && cost is null)
        {
            return null;
        }

        var model = ReadString(root, "model") ?? ReadString(usageObj, "model");
        return new ParsedPayload(totalInput, totalOutput, Math.Max(0, cacheRead), Math.Max(0, cacheCreate), cost, NormalizeOptionalModel(model));
    }

    private static ParsedPayload? ParseCodexPayload(
        JsonElement root,
        long? previousCumulativeInput,
        long? previousCumulativeOutput,
        bool preferTotal)
    {
        var hasTotal = TryGetObject(root, "total", out var totalObj) || TryGetObject(root, "total_token_usage", out totalObj);
        var hasLast = TryGetObject(root, "last", out var lastObj) || TryGetObject(root, "last_token_usage", out lastObj);

        if (hasTotal && (preferTotal || !hasLast || previousCumulativeInput is not null))
        {
            var cumIn = Math.Max(0, ReadInt64(totalObj, "inputTokens") ?? ReadInt64(totalObj, "input_tokens") ?? 0);
            var cumOut = Math.Max(0, ReadInt64(totalObj, "outputTokens") ?? ReadInt64(totalObj, "output_tokens") ?? 0);
            var cached = Math.Max(0, ReadInt64(totalObj, "cachedInputTokens") ?? ReadInt64(totalObj, "cached_input_tokens") ?? 0);
            var cacheWrite = Math.Max(0, ReadInt64(totalObj, "cacheWriteInputTokens") ?? ReadInt64(totalObj, "cache_write_input_tokens") ?? 0);

            long deltaIn;
            long deltaOut;
            if (previousCumulativeInput is { } prevIn && previousCumulativeOutput is { } prevOut)
            {
                deltaIn = Math.Max(0, cumIn - prevIn);
                deltaOut = Math.Max(0, cumOut - prevOut);
            }
            else if (!preferTotal && hasLast)
            {
                deltaIn = Math.Max(0, ReadInt64(lastObj, "inputTokens") ?? ReadInt64(lastObj, "input_tokens") ?? cumIn);
                deltaOut = Math.Max(0, ReadInt64(lastObj, "outputTokens") ?? ReadInt64(lastObj, "output_tokens") ?? cumOut);
            }
            else
            {
                deltaIn = cumIn;
                deltaOut = cumOut;
            }

            if (deltaIn == 0 && deltaOut == 0)
            {
                return new ParsedPayload(0, 0, 0, 0, null, null, cumIn, cumOut);
            }

            return new ParsedPayload(deltaIn, deltaOut, cached, cacheWrite, null, null, cumIn, cumOut);
        }

        if (hasLast)
        {
            var lastIn = Math.Max(0, ReadInt64(lastObj, "inputTokens") ?? ReadInt64(lastObj, "input_tokens") ?? 0);
            var lastOut = Math.Max(0, ReadInt64(lastObj, "outputTokens") ?? ReadInt64(lastObj, "output_tokens") ?? 0);
            var cached = Math.Max(0, ReadInt64(lastObj, "cachedInputTokens") ?? ReadInt64(lastObj, "cached_input_tokens") ?? 0);
            var cacheWrite = Math.Max(0, ReadInt64(lastObj, "cacheWriteInputTokens") ?? ReadInt64(lastObj, "cache_write_input_tokens") ?? 0);
            if (lastIn == 0 && lastOut == 0)
            {
                return null;
            }

            return new ParsedPayload(lastIn, lastOut, cached, cacheWrite, null, null);
        }

        var flatIn = Math.Max(0, ReadInt64(root, "inputTokens") ?? ReadInt64(root, "input_tokens") ?? 0);
        var flatOut = Math.Max(0, ReadInt64(root, "outputTokens") ?? ReadInt64(root, "output_tokens") ?? 0);
        var flatCached = Math.Max(0, ReadInt64(root, "cachedInputTokens") ?? ReadInt64(root, "cached_input_tokens") ?? 0);
        if (flatIn == 0 && flatOut == 0)
        {
            return null;
        }

        return new ParsedPayload(flatIn, flatOut, flatCached, 0, null, null);
    }

    private static ParsedPayload? ParseGeminiPayload(JsonElement root)
    {
        var usageObj = root.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : root;

        var input = ReadInt64(usageObj, "inputTokens")
            ?? ReadInt64(usageObj, "input_tokens")
            ?? ReadInt64(usageObj, "promptTokens")
            ?? ReadInt64(usageObj, "prompt_tokens")
            ?? ReadInt64(usageObj, "input")
            ?? 0;
        var output = ReadInt64(usageObj, "outputTokens")
            ?? ReadInt64(usageObj, "output_tokens")
            ?? ReadInt64(usageObj, "completionTokens")
            ?? ReadInt64(usageObj, "completion_tokens")
            ?? ReadInt64(usageObj, "output")
            ?? 0;
        var cached = ReadInt64(usageObj, "cachedReadTokens")
            ?? ReadInt64(usageObj, "cached_tokens")
            ?? ReadInt64(usageObj, "cached")
            ?? 0;

        if (input == 0 && output == 0)
        {
            var total = ReadInt64(usageObj, "totalTokens") ?? ReadInt64(usageObj, "total_tokens") ?? 0;
            if (total <= 0)
            {
                return null;
            }

            input = total;
        }

        return new ParsedPayload(Math.Max(0, input), Math.Max(0, output), Math.Max(0, cached), 0, null, null);
    }

    private static int ExtractTurnCount(JsonElement root)
    {
        var turns = ReadInt64(root, "num_turns") ?? ReadInt64(root, "turns");
        if (turns is { } value && value > 0 && value <= 10_000)
        {
            return (int)value;
        }

        return 1;
    }

    internal static string NormalizeModel(string? model) =>
        string.IsNullOrWhiteSpace(model) ? string.Empty : model.Trim();

    private static string? NormalizeOptionalModel(string? model) =>
        string.IsNullOrWhiteSpace(model) ? null : model.Trim();

    internal static bool TryGetObject(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out value)
            && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    internal static long? ReadInt64(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt64(out var l))
            {
                return l;
            }

            if (prop.TryGetDouble(out var d) && double.IsFinite(d))
            {
                return (long)Math.Round(d);
            }
        }

        return null;
    }

    internal static decimal? ReadDecimal(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetDecimal(out var dec) && dec >= 0)
            {
                return dec;
            }

            if (prop.TryGetDouble(out var d) && double.IsFinite(d) && d >= 0)
            {
                return (decimal)d;
            }
        }

        return null;
    }

    internal static string? ReadString(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }
}
