namespace KanbanShift.Modules.Providers.Contracts;

/// <summary>Canonical wire names and query parsing for providers, shared across approval modes, workflow, and agent-config preview.</summary>
public static class ProviderWireNames
{
    public static bool TryParse(string? value, out ProviderKind kind)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            kind = default;
            return false;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "claudeCode", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProviderKind.ClaudeCode;
            return true;
        }

        if (string.Equals(trimmed, "codex", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProviderKind.Codex;
            return true;
        }

        if (string.Equals(trimmed, "geminiCli", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProviderKind.GeminiCli;
            return true;
        }

        kind = default;
        return false;
    }

    public static string ToWireName(ProviderKind kind) => kind switch
    {
        ProviderKind.ClaudeCode => "claudeCode",
        ProviderKind.Codex => "codex",
        ProviderKind.GeminiCli => "geminiCli",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported provider."),
    };
}
