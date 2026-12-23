using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace KanbanShift.Modules.Usage;

/// <summary>Tokens of one turn. <see cref="Input"/> includes the cached and cache-write tokens for every provider.</summary>
internal readonly record struct BilledTokens(
    long Input,
    long Output,
    long CacheRead = 0,
    long CacheWrite = 0,
    long CacheWriteOneHour = 0);

/// <summary>
/// Official API list prices and the cost estimate built from them (D5). A model without a published price has no
/// estimate: <see cref="EstimateCostUsd"/> returns <c>null</c> and the page says "No list price".
/// </summary>
internal static partial class ModelPricing
{
    internal static class CostSources
    {
        public const string Reported = "reported";
        public const string Estimated = "estimated";
        public const string Mixed = "mixed";
        public const string None = "none";
        public const string NoListPrice = "noListPrice";
        public const string NoTokens = "noTokens";
    }

    /// <summary>USD per million tokens. <see cref="CacheWriteOneHour"/> is set only where the provider sells a longer cache.</summary>
    internal sealed record Rates(decimal Input, decimal CachedInput, decimal CacheWrite, decimal Output, decimal? CacheWriteOneHour = null);

    /// <summary>
    /// One row of the price table. Above <see cref="LongPromptAbove"/> prompt tokens the whole request uses <see cref="LongPrompt"/>.
    /// <see cref="From"/> is the UTC day the price starts; the newest row that has started wins.
    /// </summary>
    internal sealed record ModelPrice(string Model, Rates Standard, long? LongPromptAbove = null, Rates? LongPrompt = null, DateOnly? From = null);

    // THE PRICE TABLE. To update it, change only the rows below and the "checked" date.
    //
    // Checked 2026-12-23 against the official pages, then against https://models.dev/api.json (all listed rows agreed):
    //   Claude  https://platform.claude.com/docs/en/about-claude/pricing
    //   OpenAI  https://developers.openai.com/api/docs/pricing (Standard tier)
    //   Gemini  https://aistudio.google.com/docs/pricing and https://aistudio.google.com/docs/deprecations
    //
    // Column order: input, cached input, cache write, output (Claude also: 1-hour cache write).
    // Ids match exactly, after a "[1m]" marker or a release date is removed. A new version needs its own row: it never
    // borrows the price of a neighbour. Add a row with a `From` day when a price changes, so older turns keep their price.
    private const long OpenAiLongPrompt = 272_000;
    private const long GeminiLongPrompt = 200_000;
    private static readonly DateOnly Dec01 = new(2026, 12, 1);
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly DateOnly NewYear2027 = new(2027, 1, 1);

    internal static readonly IReadOnlyList<ModelPrice> Table =
    [
        // Claude
        new("claude-fable-5-2", new(8m, 0.20m, 10m, 40m, 16m)),
        new("claude-mythos-5-2", new(8m, 0.20m, 10m, 40m, 16m)),
        new("claude-fable-5-1", new(10m, 0.25m, 12.50m, 50m, 20m)),
        new("claude-mythos-5-1", new(10m, 0.25m, 12.50m, 50m, 20m)),
        new("claude-fable-5", new(10m, 1m, 12.50m, 50m, 20m)),
        new("claude-mythos-5", new(10m, 1m, 12.50m, 50m, 20m)),
        new("claude-opus-5-6", new(4m, 0.20m, 5m, 20m, 8m)),
        new("claude-opus-5-5", new(4m, 0.20m, 5m, 20m, 8m)),
        new("claude-opus-5", new(5m, 0.50m, 6.25m, 25m, 10m)),
        new("claude-opus-4-8", new(5m, 0.50m, 6.25m, 25m, 10m)),
        new("claude-opus-4-7", new(5m, 0.50m, 6.25m, 25m, 10m)),
        new("claude-opus-4-6", new(5m, 0.50m, 6.25m, 25m, 10m)),
        new("claude-opus-4-5", new(5m, 0.50m, 6.25m, 25m, 10m)),
        new("claude-opus-4-1", new(15m, 1.50m, 18.75m, 75m, 30m)),
        new("claude-opus-4-0", new(15m, 1.50m, 18.75m, 75m, 30m)),
        new("claude-opus-4", new(15m, 1.50m, 18.75m, 75m, 30m)),
        new("claude-sonnet-5-6", new(2m, 0.10m, 2.50m, 10m, 4m)),
        new("claude-sonnet-5-5", new(2m, 0.10m, 2.50m, 10m, 4m)),
        new("claude-sonnet-5", new(2m, 0.20m, 2.50m, 10m, 4m)),
        new("claude-sonnet-4-6", new(3m, 0.30m, 3.75m, 15m, 6m)),
        new("claude-sonnet-4-5", new(3m, 0.30m, 3.75m, 15m, 6m)),
        new("claude-sonnet-4-0", new(3m, 0.30m, 3.75m, 15m, 6m)),
        new("claude-sonnet-4", new(3m, 0.30m, 3.75m, 15m, 6m)),
        new("claude-haiku-5-5", new(0.10m, 0.01m, 0.125m, 0.50m, 0.20m), 100_000, new(0.50m, 0.05m, 0.625m, 2.50m, 1m)),
        new("claude-haiku-4-5", new(1m, 0.10m, 1.25m, 5m, 2m)),

        // OpenAI. Where the page lists no cached or cache-write price, those tokens cost the input price.
        new("gpt-6.3-astra", new(8m, 0.40m, 10m, 40m), OpenAiLongPrompt, new(16m, 0.80m, 20m, 60m)),
        new("gpt-6.2-astra", new(8m, 0.40m, 10m, 40m), OpenAiLongPrompt, new(16m, 0.80m, 20m, 60m)),
        new("gpt-6-astra", new(10m, 1m, 12.50m, 50m), OpenAiLongPrompt, new(20m, 2m, 25m, 75m)),
        new("gpt-6.2-sol", new(2m, 0.10m, 2.50m, 10m), OpenAiLongPrompt, new(4m, 0.20m, 5m, 15m)),
        new("gpt-6.1-sol", new(2m, 0.10m, 2.50m, 10m), OpenAiLongPrompt, new(4m, 0.20m, 5m, 15m)),
        new("gpt-6-sol", new(2m, 0.20m, 2.50m, 10m), OpenAiLongPrompt, new(4m, 0.40m, 5m, 15m)),
        new("gpt-6.1-terra", new(1m, 0.05m, 1.25m, 5m), OpenAiLongPrompt, new(2m, 0.10m, 2.50m, 7.50m)),
        new("gpt-6-luna", new(0.10m, 0.01m, 0.125m, 0.50m), OpenAiLongPrompt, new(0.20m, 0.02m, 0.25m, 0.75m)),
        new("gpt-5.6-sol", new(5m, 0.50m, 6.25m, 30m), OpenAiLongPrompt, new(10m, 1m, 12.50m, 45m)),
        new("gpt-5.6", new(5m, 0.50m, 6.25m, 30m), OpenAiLongPrompt, new(10m, 1m, 12.50m, 45m)), // official alias of gpt-5.6-sol
        new("gpt-5.6-terra", new(2m, 0.20m, 2.50m, 12m), OpenAiLongPrompt, new(4m, 0.40m, 5m, 18m)),
        new("gpt-5.6-luna", new(0.20m, 0.02m, 0.25m, 1.20m), OpenAiLongPrompt, new(0.40m, 0.04m, 0.50m, 1.80m)),
        new("gpt-5.5", new(5m, 0.50m, 5m, 30m), OpenAiLongPrompt, new(10m, 1m, 10m, 45m)),
        new("gpt-5.5-pro", new(30m, 30m, 30m, 180m), OpenAiLongPrompt, new(60m, 60m, 60m, 270m)),
        new("gpt-5.4", new(2.50m, 0.25m, 2.50m, 15m), OpenAiLongPrompt, new(5m, 0.50m, 5m, 22.50m)),
        new("gpt-5.4-pro", new(30m, 30m, 30m, 180m), OpenAiLongPrompt, new(60m, 60m, 60m, 270m)),
        new("gpt-5.4-mini", new(0.75m, 0.075m, 0.75m, 4.50m)),
        new("gpt-5.4-nano", new(0.20m, 0.02m, 0.20m, 1.25m)),
        new("gpt-5.3-codex", new(1.75m, 0.175m, 1.75m, 14m)),
        new("gpt-5.2", new(1.75m, 0.175m, 1.75m, 14m)),
        new("gpt-5.2-pro", new(21m, 21m, 21m, 168m)),
        new("gpt-5.1", new(1.25m, 0.125m, 1.25m, 10m)),
        new("gpt-4.1", new(2m, 0.50m, 2m, 8m)),
        new("gpt-4.1-mini", new(0.40m, 0.10m, 0.40m, 1.60m)),
        new("gpt-4o", new(2.50m, 1.25m, 2.50m, 10m)),
        new("gpt-4o-mini", new(0.15m, 0.075m, 0.15m, 0.60m)),

        // Retired OpenAI models: gone from the official page. Last list price, still published by LiteLLM on 2026-12-23
        // (https://github.com/BerriAI/litellm/blob/main/model_prices_and_context_window.json), so old turns keep a cost.
        new("gpt-5.2-codex", new(1.75m, 0.175m, 1.75m, 14m)),
        new("gpt-5.1-codex-max", new(1.25m, 0.125m, 1.25m, 10m)),
        new("gpt-5.1-codex", new(1.25m, 0.125m, 1.25m, 10m)),
        new("gpt-5.1-codex-mini", new(0.25m, 0.025m, 0.25m, 2m)),
        new("gpt-5-codex", new(1.25m, 0.125m, 1.25m, 10m)),
        new("gpt-5", new(1.25m, 0.125m, 1.25m, 10m)),
        new("gpt-5-mini", new(0.25m, 0.025m, 0.25m, 2m)),
        new("gpt-5-nano", new(0.05m, 0.005m, 0.05m, 0.40m)),
        new("gpt-4.1-nano", new(0.10m, 0.025m, 0.10m, 0.40m)),
        new("o4-mini", new(1.10m, 0.275m, 1.10m, 4.40m)),
        new("o3", new(2m, 0.50m, 2m, 8m)),
        new("o3-mini", new(1.10m, 0.55m, 1.10m, 4.40m)),

        // Gemini (text rates). It bills no separate cache write; cache storage per hour is not part of the estimate.
        new("gemini-4-carbon", new(4m, 0.20m, 4m, 20m)),
        new("gemini-4-argon", new(4m, 0.20m, 4m, 20m), From: Dec15), // served and billed as gemini-4-carbon since that day
        new("gemini-4-neon", new(3m, 0.15m, 3m, 15m)),
        new("gemini-4-hydrogen", new(1.50m, 0.075m, 1.50m, 7.50m)),
        new("gemini-helium", new(1.50m, 0.075m, 1.50m, 7.50m)),
        new("gemini-3.8-flash", new(0.75m, 0.075m, 0.75m, 3.75m)),
        new("gemini-3.8-flash", new(1.50m, 0.15m, 1.50m, 7.50m), From: NewYear2027),
        new("gemini-3.6-flash", new(0.75m, 0.075m, 0.75m, 3.75m)),
        new("gemini-3.6-flash", new(1.50m, 0.15m, 1.50m, 7.50m), From: NewYear2027),
        new("gemini-3.5-flash-lite", new(0.30m, 0.03m, 0.30m, 2.50m)),
        new("gemini-3.1-pro-preview", new(2m, 0.20m, 2m, 12m), GeminiLongPrompt, new(4m, 0.40m, 4m, 18m)),
        new("gemini-3.1-pro-preview-customtools", new(2m, 0.20m, 2m, 12m), GeminiLongPrompt, new(4m, 0.40m, 4m, 18m)),
        new("gemini-3.1-flash-lite", new(0.25m, 0.025m, 0.25m, 1.50m)),
        new("gemini-3-flash-preview", new(0.50m, 0.05m, 0.50m, 3m)),
        new("gemini-2.5-flash-lite", new(0.10m, 0.01m, 0.10m, 0.40m)),

        // Shut down on 2026-12-01: Google serves and bills them as gemini-3.8-flash and gemini-3.5-flash-lite since then.
        // The earlier price is the last list price, still published by LiteLLM.
        new("gemini-2.5-pro", new(1.25m, 0.125m, 1.25m, 10m), GeminiLongPrompt, new(2.50m, 0.25m, 2.50m, 15m)),
        new("gemini-2.5-pro", new(0.75m, 0.075m, 0.75m, 3.75m), From: Dec01),
        new("gemini-2.5-pro", new(1.50m, 0.15m, 1.50m, 7.50m), From: NewYear2027),
        new("gemini-2.5-flash", new(0.30m, 0.03m, 0.30m, 2.50m)), // the same price before and after
    ];

    private static readonly FrozenDictionary<string, ModelPrice[]> PricesByModel = Table
        .GroupBy(p => p.Model, StringComparer.Ordinal)
        .ToFrozenDictionary(g => g.Key, g => g.OrderByDescending(p => p.From ?? DateOnly.MinValue).ToArray(), StringComparer.Ordinal);

    [GeneratedRegex(@"(?:\[[^\]]*\]|[-@]\d{8}|-\d{4}-\d{2}-\d{2})+$", RegexOptions.CultureInvariant)]
    private static partial Regex ContextOrDateSuffix();

    /// <summary>Finds the price of exactly this model on that day, or <c>null</c> when none is published.</summary>
    internal static ModelPrice? Resolve(string? model, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var id = ContextOrDateSuffix().Replace(model.Trim().ToLowerInvariant(), string.Empty);
        if (!PricesByModel.TryGetValue(id, out var prices))
        {
            return null;
        }

        var day = DateOnly.FromDateTime(at.UtcDateTime);
        return Array.Find(prices, p => p.From is null || p.From <= day);
    }

    /// <summary>
    /// Cost of the tokens at list price; <c>null</c> without a list price or without tokens. <paramref name="promptTokens"/> is
    /// the size of one request, which decides the long-prompt price; a turn's total may add up many requests.
    /// </summary>
    internal static decimal? EstimateCostUsd(string? model, BilledTokens tokens, DateTimeOffset at, long promptTokens)
    {
        var input = Math.Max(0, tokens.Input);
        var output = Math.Max(0, tokens.Output);
        if (input + output == 0 || Resolve(model, at) is not { } price)
        {
            return null;
        }

        var rates = price.LongPrompt is { } longPrompt && promptTokens > price.LongPromptAbove ? longPrompt : price.Standard;
        var cacheRead = Math.Clamp(tokens.CacheRead, 0, input);
        var cacheWrite = Math.Clamp(tokens.CacheWrite, 0, input - cacheRead);
        var oneHourWrite = rates.CacheWriteOneHour is null ? 0 : Math.Clamp(tokens.CacheWriteOneHour, 0, cacheWrite);

        var cost = ((input - cacheRead - cacheWrite) * rates.Input
            + cacheRead * rates.CachedInput
            + (cacheWrite - oneHourWrite) * rates.CacheWrite
            + oneHourWrite * (rates.CacheWriteOneHour ?? 0m)
            + output * rates.Output) / 1_000_000m;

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

        return hasEstimated ? CostSources.Estimated : CostSources.None;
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
}
