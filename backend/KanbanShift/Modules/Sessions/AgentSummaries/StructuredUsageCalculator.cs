using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Sessions.SessionLogs;

namespace KanbanShift.Modules.Sessions.AgentSummaries;

/// <summary>Computes <c>contextPercent</c> (0-100) and <see cref="AgentTokenUsageDto"/> from structured-mode usage payloads.</summary>
internal static class StructuredUsageCalculator
{
    internal static int? ComputeContextPercent(ProviderKind provider, string? model, JsonNode? usageNode)
    {
        if (usageNode is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(usageNode.ToJsonString());
            return ComputeContextPercent(provider, model, doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static int? ComputeContextPercent(ProviderKind provider, string? model, string? usageJson)
    {
        if (string.IsNullOrWhiteSpace(usageJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(usageJson);
            return ComputeContextPercent(provider, model, doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static AgentTokenUsageDto? ParseTokenUsage(ProviderKind provider, string? model, JsonNode? usageNode)
    {
        if (usageNode is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(usageNode.ToJsonString());
            return ParseTokenUsage(provider, model, doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static AgentTokenUsageDto? ParseTokenUsage(ProviderKind provider, string? model, string? usageJson)
    {
        if (string.IsNullOrWhiteSpace(usageJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(usageJson);
            return ParseTokenUsage(provider, model, doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static AgentTokenUsageDto? ParseTokenUsage(ProviderKind provider, string? model, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        long? input;
        long? output;
        long? cacheRead;
        long? cacheCreation = null;
        long? total;
        long? contextWindow;
        decimal? reportedCost = null;

        if (provider == ProviderKind.ClaudeCode)
        {
            var usage = root.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            input = PositiveOrNull(ReadUsageLong(usage, "input_tokens", "inputTokens"));
            cacheCreation = PositiveOrNull(ReadUsageLong(usage, "cache_creation_input_tokens", "cacheCreationInputTokens"));
            cacheRead = PositiveOrNull(ReadUsageLong(usage, "cache_read_input_tokens", "cacheReadInputTokens"));
            output = PositiveOrNull(ReadUsageLong(usage, "output_tokens", "outputTokens"));

            var explicitTotal = PositiveOrNull(ReadUsageLong(usage, "total_tokens", "totalTokens"));
            var sum = (input ?? 0) + (cacheCreation ?? 0) + (cacheRead ?? 0) + (output ?? 0);
            total = explicitTotal ?? PositiveOrNull(sum);
            contextWindow = PositiveOrNull(ReadUsageLong(root, "contextWindow", "context_window"))
                ?? PositiveOrNull(ReadUsageLong(usage, "contextWindow", "context_window"));
            reportedCost = ReadUsageDecimal(root, "costUsd", "total_cost_usd", "costUSD", "totalCostUSD");
        }
        else if (provider == ProviderKind.Codex)
        {
            var bucket = root;
            if (root.TryGetProperty("last", out var lastObj) && lastObj.ValueKind == JsonValueKind.Object)
            {
                bucket = lastObj;
            }
            else if (root.TryGetProperty("last_token_usage", out var snakeLast) && snakeLast.ValueKind == JsonValueKind.Object)
            {
                bucket = snakeLast;
            }
            else if (root.TryGetProperty("total", out var totalObj) && totalObj.ValueKind == JsonValueKind.Object)
            {
                bucket = totalObj;
            }
            else if (root.TryGetProperty("total_token_usage", out var snakeTotal) && snakeTotal.ValueKind == JsonValueKind.Object)
            {
                bucket = snakeTotal;
            }

            input = PositiveOrNull(ReadUsageLong(bucket, "inputTokens", "input_tokens"));
            output = PositiveOrNull(ReadUsageLong(bucket, "outputTokens", "output_tokens"));
            cacheRead = PositiveOrNull(ReadUsageLong(bucket, "cachedInputTokens", "cached_input_tokens"));
            cacheCreation = PositiveOrNull(ReadUsageLong(bucket, "cacheWriteInputTokens", "cache_write_input_tokens"));

            var explicitTotal = PositiveOrNull(ReadUsageLong(bucket, "totalTokens", "total_tokens"));
            var sum = (input ?? 0) + (output ?? 0);
            total = explicitTotal ?? PositiveOrNull(sum);
            contextWindow = PositiveOrNull(ReadUsageLong(root, "modelContextWindow", "model_context_window", "contextWindow", "context_window"));
        }
        else
        {
            var usage = root.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            input = PositiveOrNull(ReadUsageLong(usage, "inputTokens", "input_tokens", "promptTokenCount", "promptTokens", "prompt_tokens", "input"));
            output = PositiveOrNull(ReadUsageLong(usage, "outputTokens", "output_tokens", "candidatesTokenCount", "completionTokens", "completion_tokens", "output"));
            cacheRead = PositiveOrNull(ReadUsageLong(usage, "cachedReadTokens", "cached_tokens", "cached"));

            var explicitTotal = PositiveOrNull(ReadUsageLong(usage, "totalTokens", "total_tokens", "totalTokenCount"));
            var sum = (input ?? 0) + (output ?? 0);
            total = explicitTotal ?? PositiveOrNull(sum);
            contextWindow = PositiveOrNull(ReadUsageLong(root, "contextWindow", "modelContextWindow"))
                ?? PositiveOrNull(ReadUsageLong(usage, "contextWindow", "modelContextWindow"));
        }

        if (input is null && output is null && cacheRead is null && cacheCreation is null && total is null)
        {
            return null;
        }

        contextWindow ??= ModelContextWindows.Resolve(provider, model, null);
        return new AgentTokenUsageDto(input, output, cacheRead, cacheCreation, total, contextWindow, reportedCost);
    }

    internal static int? ComputeContextPercent(ProviderKind provider, string? model, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (provider == ProviderKind.ClaudeCode)
        {
            // ClaudeCodeAgent emits { usage: { input_tokens, cache_creation_input_tokens, cache_read_input_tokens, output_tokens }, costUsd, durationMs }.
            // contextUsage holds the latest request; older saved turns only have the total of all requests.
            var usage = root.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
            if (root.TryGetProperty("contextUsage", out var context))
            {
                if (context.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                usage = context;
            }

            var input = Long(usage, "input_tokens") ?? Long(usage, "inputTokens") ?? 0;
            var cacheCreate = Long(usage, "cache_creation_input_tokens") ?? Long(usage, "cacheCreationInputTokens") ?? 0;
            var cacheRead = Long(usage, "cache_read_input_tokens") ?? Long(usage, "cacheReadInputTokens") ?? 0;
            var output = Long(usage, "output_tokens") ?? Long(usage, "outputTokens") ?? 0;
            var total = input + cacheCreate + cacheRead + output;
            if (total <= 0)
            {
                return null;
            }

            var reportedWindow = Long(root, "contextWindow") ?? Long(root, "context_window") ?? Long(usage, "contextWindow");
            var window = ModelContextWindows.Resolve(provider, model, reportedWindow);
            return ModelContextWindows.ComputePercent(total, window);
        }

        if (provider == ProviderKind.Codex)
        {
            // CodexAgent emits { total: { totalTokens, inputTokens, cachedInputTokens, outputTokens }, last: { ... }, modelContextWindow? }.
            var reportedWindow = Long(root, "modelContextWindow") ?? Long(root, "model_context_window") ?? Long(root, "contextWindow");
            JsonElement bucket;
            if (root.TryGetProperty("last", out var lastObj) && lastObj.ValueKind == JsonValueKind.Object)
            {
                bucket = lastObj;
            }
            else if (root.TryGetProperty("last_token_usage", out var snakeLast) && snakeLast.ValueKind == JsonValueKind.Object)
            {
                bucket = snakeLast;
            }
            else if (root.TryGetProperty("total", out var totalObj) && totalObj.ValueKind == JsonValueKind.Object)
            {
                bucket = totalObj;
            }
            else
            {
                bucket = root;
            }

            var totalTokens = Long(bucket, "totalTokens") ?? Long(bucket, "total_tokens");
            if (totalTokens is null)
            {
                var input = Long(bucket, "inputTokens") ?? Long(bucket, "input_tokens") ?? 0;
                var output = Long(bucket, "outputTokens") ?? Long(bucket, "output_tokens") ?? 0;
                if (input + output > 0)
                {
                    totalTokens = input + output;
                }
            }

            if (totalTokens is null or <= 0)
            {
                return null;
            }

            var window = ModelContextWindows.Resolve(provider, model, reportedWindow);
            return ModelContextWindows.ComputePercent(totalTokens.Value, window);
        }

        // Gemini CLI or generic usage objects.
        var genericInput = Long(root, "inputTokens") ?? Long(root, "input_tokens") ?? Long(root, "promptTokenCount") ?? 0;
        var genericOutput = Long(root, "outputTokens") ?? Long(root, "output_tokens") ?? Long(root, "candidatesTokenCount") ?? 0;
        var genericTotal = Long(root, "totalTokens") ?? Long(root, "total_tokens") ?? Long(root, "totalTokenCount") ?? (genericInput + genericOutput);
        if (genericTotal <= 0)
        {
            return null;
        }

        var genericWindow = ModelContextWindows.Resolve(provider, model, Long(root, "contextWindow") ?? Long(root, "modelContextWindow"));
        return ModelContextWindows.ComputePercent(genericTotal, genericWindow);
    }

    private static long? Long(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value) ? value : null;

    private static long? PositiveOrNull(long? value) => value is > 0 ? value : null;

    private static long? ReadUsageLong(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static decimal? ReadUsageDecimal(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var value) && value >= 0)
            {
                return value;
            }
        }

        return null;
    }
}
