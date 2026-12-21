using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Usage;

/// <summary>
/// Versioned API list-price estimator for known Claude, Codex/OpenAI, and Gemini models (D5: never guesses pricing
/// for unknown models — returns <c>null</c> and surfaces <see cref="CostSources"/> honestly).
/// </summary>
internal static class ModelPricing
{
    internal const string PricingVersion = "2026-12";

    internal static class CostSources
    {
        public const string Reported = "reported";
        public const string Estimated = "estimated";
        public const string Mixed = "mixed";
        public const string None = "none";
    }

    internal sealed record ModelRate(
        string Prefix,
        decimal InputPerMillion,
        decimal OutputPerMillion,
        decimal CacheReadPerMillion,
        decimal CacheCreationPerMillion);

    // Ordered most-specific prefix first so mini/lite/dated variants match before base families.
    private static readonly ModelRate[] ClaudeRates =
    [
        new("claude-opus-4-6", 5.00m, 25.00m, 0.50m, 6.25m),
        new("claude-opus-4-5", 5.00m, 25.00m, 0.50m, 6.25m),
        new("claude-opus-4-1", 15.00m, 75.00m, 1.50m, 18.75m),
        new("claude-opus-4-0", 15.00m, 75.00m, 1.50m, 18.75m),
        new("claude-opus-4-", 15.00m, 75.00m, 1.50m, 18.75m),
        new("claude-3-opus", 15.00m, 75.00m, 1.50m, 18.75m),
        new("claude-sonnet-4-6", 3.00m, 15.00m, 0.30m, 3.75m),
        new("claude-sonnet-4-5", 3.00m, 15.00m, 0.30m, 3.75m),
        new("claude-sonnet-4-0", 3.00m, 15.00m, 0.30m, 3.75m),
        new("claude-sonnet-4-", 3.00m, 15.00m, 0.30m, 3.75m),
        new("claude-3-7-sonnet", 3.00m, 15.00m, 0.30m, 3.75m),
        new("claude-3-5-sonnet", 3.00m, 15.00m, 0.30m, 3.75m),
        new("claude-haiku-4-5", 1.00m, 5.00m, 0.10m, 1.25m),
        new("claude-haiku-4-", 1.00m, 5.00m, 0.10m, 1.25m),
        new("claude-3-5-haiku", 0.80m, 4.00m, 0.08m, 1.00m),
        new("claude-3-haiku", 0.25m, 1.25m, 0.03m, 0.30m),
    ];

    private static readonly ModelRate[] CodexRates =
    [
        new("gpt-5.4-mini", 0.25m, 2.00m, 0.025m, 0m),
        new("gpt-5.4", 1.75m, 14.00m, 0.175m, 0m),
        new("gpt-5.3-codex", 1.75m, 14.00m, 0.175m, 0m),
        new("gpt-5.2-codex", 1.75m, 14.00m, 0.175m, 0m),
        new("gpt-5.2", 1.75m, 14.00m, 0.175m, 0m),
        new("gpt-5.1-codex-mini", 0.25m, 2.00m, 0.025m, 0m),
        new("gpt-5.1-codex", 1.25m, 10.00m, 0.125m, 0m),
        new("gpt-5.1", 1.25m, 10.00m, 0.125m, 0m),
        new("gpt-5-codex-mini", 0.25m, 2.00m, 0.025m, 0m),
        new("gpt-5-codex", 1.25m, 10.00m, 0.125m, 0m),
        new("gpt-5-mini", 0.25m, 2.00m, 0.025m, 0m),
        new("gpt-5-nano", 0.05m, 0.40m, 0.005m, 0m),
        new("gpt-5", 1.25m, 10.00m, 0.125m, 0m),
        new("codex-mini-latest", 1.50m, 6.00m, 0.375m, 0m),
        new("o4-mini", 1.10m, 4.40m, 0.275m, 0m),
        new("o3-mini", 1.10m, 4.40m, 0.275m, 0m),
        new("o3", 2.00m, 8.00m, 0.50m, 0m),
        new("gpt-4.1-mini", 0.40m, 1.60m, 0.10m, 0m),
        new("gpt-4.1-nano", 0.10m, 0.40m, 0.025m, 0m),
        new("gpt-4.1", 2.00m, 8.00m, 0.50m, 0m),
        new("gpt-4o-mini", 0.15m, 0.60m, 0.075m, 0m),
        new("gpt-4o", 2.50m, 10.00m, 1.25m, 0m),
    ];

    private static readonly ModelRate[] GeminiRates =
    [
        new("gemini-3.1-pro", 1.25m, 10.00m, 0.125m, 0m),
        new("gemini-3-pro", 1.25m, 10.00m, 0.125m, 0m),
        new("gemini-3-flash", 0.30m, 2.50m, 0.03m, 0m),
        new("gemini-2.5-pro", 1.25m, 10.00m, 0.125m, 0m),
        new("gemini-2.5-flash-lite", 0.10m, 0.40m, 0.025m, 0m),
        new("gemini-2.5-flash", 0.30m, 2.50m, 0.03m, 0m),
        new("gemini-2.0-flash-lite", 0.10m, 0.40m, 0.025m, 0m),
        new("gemini-2.0-flash", 0.10m, 0.40m, 0.025m, 0m),
    ];

    internal static ModelRate? ResolveRate(ProviderKind provider, string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var normalized = NormalizeModelId(model);
        if (normalized.Length == 0)
        {
            return null;
        }

        var primary = provider switch
        {
            ProviderKind.ClaudeCode => ClaudeRates,
            ProviderKind.Codex => CodexRates,
            ProviderKind.GeminiCli => GeminiRates,
            _ => [],
        };

        if (MatchRate(primary, normalized) is { } matched)
        {
            return matched;
        }

        // Fall back to other tables only when the model prefix clearly belongs to that family.
        return MatchRate(ClaudeRates, normalized)
            ?? MatchRate(CodexRates, normalized)
            ?? MatchRate(GeminiRates, normalized);
    }

    internal static decimal? EstimateCostUsd(
        ProviderKind provider,
        string? model,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens,
        long cacheCreationTokens)
    {
        var rate = ResolveRate(provider, model);
        if (rate is null)
        {
            return null;
        }

        var safeInput = Math.Max(0, inputTokens);
        var safeOutput = Math.Max(0, outputTokens);
        var safeCacheRead = Math.Max(0, cacheReadTokens);
        var safeCacheCreation = Math.Max(0, cacheCreationTokens);

        if (safeInput == 0 && safeOutput == 0 && safeCacheRead == 0 && safeCacheCreation == 0)
        {
            return 0m;
        }

        // Stored inputTokens includes cached + cache-creation prompt tokens for Claude, Codex, and Gemini.
        var uncachedInput = Math.Max(0, safeInput - safeCacheRead - safeCacheCreation);
        var cost = (uncachedInput * rate.InputPerMillion
            + safeCacheRead * rate.CacheReadPerMillion
            + safeCacheCreation * rate.CacheCreationPerMillion
            + safeOutput * rate.OutputPerMillion) / 1_000_000m;

        return Math.Round(cost, 6, MidpointRounding.AwayFromZero);
    }

    internal static string ResolveCostSource(bool hasReported, bool hasEstimated)
    {
        if (hasReported && hasEstimated)
        {
            return CostSources.Mixed;
        }

        if (hasReported)
        {
            return CostSources.Reported;
        }

        if (hasEstimated)
        {
            return CostSources.Estimated;
        }

        return CostSources.None;
    }

    internal static double? ComputeCacheHitPercent(long inputTokens, long cacheReadTokens, long cacheCreationTokens)
    {
        var safeInput = Math.Max(0, inputTokens);
        var safeCacheRead = Math.Max(0, cacheReadTokens);
        var safeCacheCreation = Math.Max(0, cacheCreationTokens);
        var denom = Math.Max(safeInput, safeCacheRead + safeCacheCreation);
        if (denom <= 0)
        {
            return null;
        }

        return Math.Round(Math.Clamp(safeCacheRead * 100.0 / denom, 0.0, 100.0), 1, MidpointRounding.AwayFromZero);
    }

    private static string NormalizeModelId(string model)
    {
        var trimmed = model.Trim().ToLowerInvariant();
        var bracketIdx = trimmed.IndexOf('[');
        if (bracketIdx > 0)
        {
            trimmed = trimmed[..bracketIdx];
        }

        return trimmed;
    }

    private static ModelRate? MatchRate(ModelRate[] rates, string normalized)
    {
        foreach (var rate in rates)
        {
            if (normalized.Equals(rate.Prefix, StringComparison.Ordinal)
                || normalized.StartsWith(rate.Prefix, StringComparison.Ordinal))
            {
                return rate;
            }
        }

        return null;
    }
}
