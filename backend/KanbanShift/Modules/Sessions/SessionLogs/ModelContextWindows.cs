using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.SessionLogs;

/// <summary>Resolves model context window sizes and computes clamped 0-100 context usage percentages.</summary>
internal static class ModelContextWindows
{
    private const long DefaultClaudeWindow = 200_000;
    private const long ExtendedClaudeWindow = 1_000_000;
    private const long DefaultCodexWindow = 272_000;
    private const long DefaultGeminiWindow = 1_000_000;

    internal static long? Resolve(ProviderKind provider, string? model, long? reportedWindow = null)
    {
        if (reportedWindow is > 0)
        {
            return reportedWindow;
        }

        var normalized = (model ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Contains("[1m]", StringComparison.Ordinal) || normalized.EndsWith("-1m", StringComparison.Ordinal))
        {
            return ExtendedClaudeWindow;
        }

        if (provider == ProviderKind.ClaudeCode || normalized.Contains("claude", StringComparison.Ordinal)
            || normalized.Contains("sonnet", StringComparison.Ordinal) || normalized.Contains("opus", StringComparison.Ordinal)
            || normalized.Contains("haiku", StringComparison.Ordinal))
        {
            // Without a model the CLI runs its default, which is a current one.
            return ClaudeContextWindow.Default(normalized) ?? (normalized.Length == 0 ? ExtendedClaudeWindow : DefaultClaudeWindow);
        }

        if (provider == ProviderKind.GeminiCli || normalized.Contains("gemini", StringComparison.Ordinal))
        {
            return DefaultGeminiWindow;
        }

        if (provider == ProviderKind.Codex || normalized.Contains("gpt", StringComparison.Ordinal)
            || normalized.Contains("codex", StringComparison.Ordinal) || normalized.StartsWith("o3", StringComparison.Ordinal)
            || normalized.StartsWith("o4", StringComparison.Ordinal))
        {
            return DefaultCodexWindow;
        }

        return null;
    }

    internal static int? ComputePercent(long? usedContextTokens, long? contextWindow)
    {
        if (usedContextTokens is not { } used || used < 0 || contextWindow is not { } window || window <= 0)
        {
            return null;
        }

        var raw = (int)Math.Round(used * 100.0 / window, MidpointRounding.AwayFromZero);
        return Math.Clamp(raw, 0, 100);
    }
}
