using System.Text.Json;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Usage.Contracts;

namespace KanbanShift.Modules.Usage;

internal sealed record UsageTurnSample(
    string SourceKey,
    string SourceKind,
    string? SessionId,
    string? TerminalId,
    string? ProjectId,
    string? TicketId,
    string? TicketKey,
    string? CliSessionId,
    string? WorkflowStep,
    bool IsSubagent,
    string? SubagentId,
    ProviderKind Provider,
    string Model,
    long StartedAt,
    long? FirstTokenAt,
    long? EndedAt,
    long? ModelMs,
    long? ToolMs,
    string Status,
    string? ErrorCode,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    long? ContextUsedTokens,
    long? ContextWindow,
    decimal? ReportedCostUsd,
    decimal? EstimatedCostUsd,
    int ToolCalls)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>
/// Extracts normalized per-turn token, timing, outcome, and reported-cost samples from structured
/// <c>agent_sessions.usage_json</c> and <c>session_events</c> payloads. Reported cost is recorded strictly for Claude Code.
/// </summary>
internal static class StructuredUsageParser
{
    public static IReadOnlyList<UsageTurnSample> ExtractTurns(SessionUsageRecord session)
    {
        var model = NormalizeModel(session.Model);
        string? sessionWorkflowStep = null;
        string? sessionOutcomeStatus = null;
        string? sessionErrorCode = null;

        if (session.Usage is { } sessionUsage && TryGetObject(sessionUsage, "__ksSessionMeta", out var sessionMeta))
        {
            sessionWorkflowStep = ReadString(sessionMeta, "workflowStep");
            sessionOutcomeStatus = ReadString(sessionMeta, "status");
            sessionErrorCode = ReadString(sessionMeta, "errorCode");
        }

        if (session.Turns.Count > 0)
        {
            var extracted = ExtractFromTurnEvents(session, model, sessionWorkflowStep);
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
            if (sessionOutcomeStatus is "error" or "rate_limited" or "interrupted")
            {
                return
                [
                    new UsageTurnSample(
                        SourceKey: $"structured:{session.SessionId}:status",
                        SourceKind: "structured",
                        SessionId: session.SessionId,
                        TerminalId: null,
                        ProjectId: session.ProjectId,
                        TicketId: session.TicketId,
                        TicketKey: null,
                        CliSessionId: NormalizeOptionalId(session.CliSessionId),
                        WorkflowStep: sessionWorkflowStep,
                        IsSubagent: false,
                        SubagentId: null,
                        Provider: session.Provider,
                        Model: model,
                        StartedAt: session.StartedAt ?? fallbackTimestamp,
                        FirstTokenAt: null,
                        EndedAt: session.EndedAt ?? fallbackTimestamp,
                        ModelMs: null,
                        ToolMs: null,
                        Status: sessionOutcomeStatus,
                        ErrorCode: sessionErrorCode,
                        InputTokens: 0,
                        OutputTokens: 0,
                        CacheReadTokens: 0,
                        CacheCreationTokens: 0,
                        ContextUsedTokens: null,
                        ContextWindow: null,
                        ReportedCostUsd: null,
                        EstimatedCostUsd: null,
                        ToolCalls: 0),
                ];
            }

            return [];
        }

        var resolvedModel = parsed.Model ?? model;
        var turns = Math.Max(1, ExtractTurnCount(usage));
        var reportedCost = session.Provider == ProviderKind.ClaudeCode ? parsed.CostUsd : null;
        var estimatedCost = ModelPricing.EstimateCostUsd(
            resolvedModel, new(parsed.InputTokens, parsed.OutputTokens, parsed.CacheReadTokens, parsed.CacheCreationTokens),
            DateTimeOffset.FromUnixTimeMilliseconds(session.StartedAt ?? fallbackTimestamp), parsed.ContextUsedTokens ?? 0);

        var status = sessionOutcomeStatus is "error" or "rate_limited" or "interrupted" ? sessionOutcomeStatus : "ok";
        var sample = new UsageTurnSample(
            SourceKey: $"structured:{session.SessionId}:summary",
            SourceKind: "structured",
            SessionId: session.SessionId,
            TerminalId: null,
            ProjectId: session.ProjectId,
            TicketId: session.TicketId,
            TicketKey: null,
            CliSessionId: NormalizeOptionalId(session.CliSessionId),
            WorkflowStep: sessionWorkflowStep,
            IsSubagent: false,
            SubagentId: null,
            Provider: session.Provider,
            Model: resolvedModel,
            StartedAt: fallbackTimestamp,
            FirstTokenAt: null,
            EndedAt: session.EndedAt,
            ModelMs: parsed.DurationApiMs,
            ToolMs: null,
            Status: status,
            ErrorCode: status == "ok" ? null : sessionErrorCode,
            InputTokens: parsed.InputTokens,
            OutputTokens: parsed.OutputTokens,
            CacheReadTokens: parsed.CacheReadTokens,
            CacheCreationTokens: parsed.CacheCreationTokens,
            ContextUsedTokens: parsed.ContextUsedTokens,
            ContextWindow: parsed.ContextWindow,
            ReportedCostUsd: reportedCost,
            EstimatedCostUsd: estimatedCost,
            ToolCalls: 0);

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
                SourceKey = $"structured:{session.SessionId}:summary:{i}",
                InputTokens = 0,
                OutputTokens = 0,
                CacheReadTokens = 0,
                CacheCreationTokens = 0,
                ReportedCostUsd = null,
                EstimatedCostUsd = null,
            });
        }

        return list;
    }

    private static List<UsageTurnSample> ExtractFromTurnEvents(
        SessionUsageRecord session,
        string defaultModel,
        string? defaultWorkflowStep)
    {
        var results = new List<UsageTurnSample>(session.Turns.Count);
        long? prevCodexIn = null;
        long? prevCodexOut = null;

        for (var i = 0; i < session.Turns.Count; i++)
        {
            var turn = session.Turns[i];
            if (turn.Usage is not { } envelope)
            {
                continue;
            }

            JsonElement? usagePayload = envelope;
            long? seq = null;
            string? eventType = null;
            long? startedAtMs = null;
            long? firstTokenAtMs = null;
            long? endedAtMs = null;
            long? durationApiMs = null;
            long? modelMs = null;
            long? toolMs = null;
            var status = "ok";
            string? errorCode = null;
            string? metaModel = null;
            var toolCalls = 0;
            var workflowStep = defaultWorkflowStep;

            if (TryGetObject(envelope, "__ksTurnMeta", out var meta))
            {
                seq = ReadInt64(meta, "seq");
                eventType = ReadString(meta, "eventType");
                startedAtMs = ReadInt64(meta, "startedAtMs");
                firstTokenAtMs = ReadInt64(meta, "firstTokenAtMs");
                endedAtMs = ReadInt64(meta, "endedAtMs");
                durationApiMs = ReadInt64(meta, "durationApiMs");
                modelMs = ReadInt64(meta, "modelMs");
                toolMs = ReadInt64(meta, "toolMs");
                status = NormalizeStatus(ReadString(meta, "status"));
                errorCode = ReadString(meta, "errorCode");
                metaModel = NormalizeOptionalModel(ReadString(meta, "model"));
                toolCalls = (int)Math.Max(0, ReadInt64(meta, "toolCalls") ?? 0);
                workflowStep = ReadString(meta, "workflowStep") ?? defaultWorkflowStep;

                usagePayload = TryGetObject(envelope, "usage", out var innerUsage) ? innerUsage : null;
            }

            ParsedPayload? parsed = null;
            if (usagePayload is { } u)
            {
                parsed = ParseUsagePayload(session.Provider, u, prevCodexIn, prevCodexOut, preferTotal: false);
                if (parsed is not null
                    && session.Provider == ProviderKind.Codex
                    && parsed.CumulativeInput is { } cumIn
                    && parsed.CumulativeOutput is { } cumOut)
                {
                    prevCodexIn = cumIn;
                    prevCodexOut = cumOut;
                }
            }

            var isFailure = !string.Equals(status, "ok", StringComparison.Ordinal);
            if (!isFailure && (parsed is null || (parsed.InputTokens == 0 && parsed.OutputTokens == 0 && parsed.CostUsd is null)))
            {
                continue;
            }

            var resolvedModel = parsed?.Model ?? metaModel ?? defaultModel;
            var effectiveStartedAt = startedAtMs ?? turn.At;
            var effectiveEndedAt = endedAtMs ?? (startedAtMs is not null ? turn.At : null);
            var effectiveDurationApiMs = durationApiMs ?? parsed?.DurationApiMs;
            var effectiveModelMs = modelMs ?? effectiveDurationApiMs;
            if (effectiveModelMs is null && startedAtMs is { } sMs && effectiveEndedAt is { } eMs && eMs > sMs)
            {
                var net = (eMs - sMs) - (toolMs ?? 0);
                effectiveModelMs = net > 0 ? net : eMs - sMs;
            }

            var inputTokens = parsed?.InputTokens ?? 0;
            var outputTokens = parsed?.OutputTokens ?? 0;
            var cacheRead = parsed?.CacheReadTokens ?? 0;
            var cacheCreate = parsed?.CacheCreationTokens ?? 0;
            var reportedCost = session.Provider == ProviderKind.ClaudeCode ? parsed?.CostUsd : null;
            var estimatedCost = inputTokens > 0 || outputTokens > 0
                ? ModelPricing.EstimateCostUsd(resolvedModel, new(inputTokens, outputTokens, cacheRead, cacheCreate),
                    DateTimeOffset.FromUnixTimeMilliseconds(effectiveStartedAt), parsed?.ContextUsedTokens ?? 0)
                : null;

            var sourceKey = seq is { } eventSeq
                ? $"structured:{session.SessionId}:seq:{eventSeq}"
                : $"structured:{session.SessionId}:{(eventType ?? "turn")}:{i}";

            results.Add(new UsageTurnSample(
                SourceKey: sourceKey,
                SourceKind: "structured",
                SessionId: session.SessionId,
                TerminalId: null,
                ProjectId: session.ProjectId,
                TicketId: session.TicketId,
                TicketKey: null,
                CliSessionId: NormalizeOptionalId(session.CliSessionId),
                WorkflowStep: workflowStep,
                IsSubagent: false,
                SubagentId: null,
                Provider: session.Provider,
                Model: resolvedModel,
                StartedAt: effectiveStartedAt,
                FirstTokenAt: firstTokenAtMs,
                EndedAt: effectiveEndedAt,
                ModelMs: effectiveModelMs,
                ToolMs: toolMs,
                Status: status,
                ErrorCode: isFailure ? errorCode : null,
                InputTokens: inputTokens,
                OutputTokens: outputTokens,
                CacheReadTokens: cacheRead,
                CacheCreationTokens: cacheCreate,
                ContextUsedTokens: parsed?.ContextUsedTokens,
                ContextWindow: parsed?.ContextWindow,
                ReportedCostUsd: reportedCost,
                EstimatedCostUsd: estimatedCost,
                ToolCalls: toolCalls));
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
        long? CumulativeOutput = null,
        long? ContextUsedTokens = null,
        long? ContextWindow = null,
        long? DurationApiMs = null);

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
        var contextWindow = PositiveOrNull(ReadInt64(root, "contextWindow") ?? ReadInt64(root, "context_window") ?? ReadInt64(usageObj, "contextWindow"));
        var durationApiMs = PositiveOrNull(ReadInt64(root, "durationApiMs") ?? ReadInt64(root, "duration_api_ms"));

        // The turn's usage adds up all its requests, so only the latest request tells the context size (D5).
        var contextUsed = ReadContext(ProviderKind.ClaudeCode, root) is { } context ? context.Input + context.Cached + context.Output : (long?)null;

        return new ParsedPayload(
            totalInput,
            totalOutput,
            Math.Max(0, cacheRead),
            Math.Max(0, cacheCreate),
            cost,
            NormalizeOptionalModel(model),
            ContextUsedTokens: contextUsed,
            ContextWindow: contextWindow,
            DurationApiMs: durationApiMs);
    }

    /// <summary>What the latest request of a turn put in the context window, as the CLI counted it; null when it did not say.</summary>
    internal static ContextBreakdown? ReadContext(ProviderKind provider, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (provider == ProviderKind.ClaudeCode && TryGetObject(root, "contextUsage", out var claude))
        {
            var cached = Math.Max(0, ReadInt64(claude, "cache_read_input_tokens") ?? 0);
            var input = Math.Max(0, ReadInt64(claude, "input_tokens") ?? 0) + Math.Max(0, ReadInt64(claude, "cache_creation_input_tokens") ?? 0);
            var output = Math.Max(0, ReadInt64(claude, "output_tokens") ?? 0);
            return input + cached + output > 0 ? new ContextBreakdown(input, cached, output) : null;
        }

        if (provider == ProviderKind.Codex && TryGetObject(root, "last", out var codex))
        {
            // Codex counts cached tokens inside inputTokens.
            var input = Math.Max(0, ReadInt64(codex, "inputTokens") ?? 0);
            var cached = Math.Clamp(ReadInt64(codex, "cachedInputTokens") ?? 0, 0, input);
            var output = Math.Max(0, ReadInt64(codex, "outputTokens") ?? 0);
            return input + output > 0 ? new ContextBreakdown(input - cached, cached, output) : null;
        }

        return null;
    }

    private static ParsedPayload? ParseCodexPayload(
        JsonElement root,
        long? previousCumulativeInput,
        long? previousCumulativeOutput,
        bool preferTotal)
    {
        var hasTotal = TryGetObject(root, "total", out var totalObj) || TryGetObject(root, "total_token_usage", out totalObj);
        var hasLast = TryGetObject(root, "last", out var lastObj) || TryGetObject(root, "last_token_usage", out lastObj);
        var contextWindow = PositiveOrNull(
            ReadInt64(root, "modelContextWindow")
            ?? ReadInt64(root, "model_context_window")
            ?? ReadInt64(root, "contextWindow"));

        long? lastContextUsed = null;
        if (hasLast)
        {
            var lastIn = Math.Max(0, ReadInt64(lastObj, "inputTokens") ?? ReadInt64(lastObj, "input_tokens") ?? 0);
            var lastOut = Math.Max(0, ReadInt64(lastObj, "outputTokens") ?? ReadInt64(lastObj, "output_tokens") ?? 0);
            var lastTotal = ReadInt64(lastObj, "totalTokens") ?? ReadInt64(lastObj, "total_tokens") ?? (lastIn + lastOut);
            lastContextUsed = lastTotal > 0 ? lastTotal : null;
        }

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
                return new ParsedPayload(0, 0, 0, 0, null, null, cumIn, cumOut, lastContextUsed, contextWindow);
            }

            var contextUsed = lastContextUsed ?? (deltaIn + deltaOut);
            return new ParsedPayload(deltaIn, deltaOut, cached, cacheWrite, null, null, cumIn, cumOut, contextUsed, contextWindow);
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

            return new ParsedPayload(lastIn, lastOut, cached, cacheWrite, null, null, ContextUsedTokens: lastContextUsed ?? (lastIn + lastOut), ContextWindow: contextWindow);
        }

        var flatIn = Math.Max(0, ReadInt64(root, "inputTokens") ?? ReadInt64(root, "input_tokens") ?? 0);
        var flatOut = Math.Max(0, ReadInt64(root, "outputTokens") ?? ReadInt64(root, "output_tokens") ?? 0);
        var flatCached = Math.Max(0, ReadInt64(root, "cachedInputTokens") ?? ReadInt64(root, "cached_input_tokens") ?? 0);
        if (flatIn == 0 && flatOut == 0)
        {
            return null;
        }

        return new ParsedPayload(flatIn, flatOut, flatCached, 0, null, null, ContextUsedTokens: flatIn + flatOut, ContextWindow: contextWindow);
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
            ?? ReadInt64(usageObj, "promptTokenCount")
            ?? ReadInt64(usageObj, "input")
            ?? 0;
        var output = ReadInt64(usageObj, "outputTokens")
            ?? ReadInt64(usageObj, "output_tokens")
            ?? ReadInt64(usageObj, "completionTokens")
            ?? ReadInt64(usageObj, "completion_tokens")
            ?? ReadInt64(usageObj, "candidatesTokenCount")
            ?? ReadInt64(usageObj, "output")
            ?? 0;
        var cached = ReadInt64(usageObj, "cachedReadTokens")
            ?? ReadInt64(usageObj, "cached_tokens")
            ?? ReadInt64(usageObj, "cached")
            ?? 0;

        if (input == 0 && output == 0)
        {
            var total = ReadInt64(usageObj, "totalTokens") ?? ReadInt64(usageObj, "total_tokens") ?? ReadInt64(usageObj, "totalTokenCount") ?? 0;
            if (total <= 0)
            {
                return null;
            }

            input = total;
        }

        var safeIn = Math.Max(0, input);
        var safeOut = Math.Max(0, output);
        var contextWindow = PositiveOrNull(ReadInt64(root, "contextWindow") ?? ReadInt64(usageObj, "contextWindow"));
        return new ParsedPayload(safeIn, safeOut, Math.Max(0, cached), 0, null, null, ContextUsedTokens: safeIn + safeOut, ContextWindow: contextWindow);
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
        string.IsNullOrWhiteSpace(model) || string.Equals(model.Trim(), "<synthetic>", StringComparison.OrdinalIgnoreCase)
            ? string.Empty : model.Trim();

    internal static string NormalizeStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return "ok";
        }

        return status.Trim().ToLowerInvariant() switch
        {
            "ok" or "completed" or "success" => "ok",
            "rate_limited" => "rate_limited",
            "interrupted" or "cancelled" or "aborted" => "interrupted",
            _ => "error",
        };
    }

    private static string? NormalizeOptionalModel(string? model) =>
        NormalizeModel(model) is { Length: > 0 } name ? name : null;

    private static string? NormalizeOptionalId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static long? PositiveOrNull(long? value) => value is > 0 ? value : null;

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

    internal static double? ReadDouble(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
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

    internal static bool? ReadBool(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}
