using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Diagnostics;

namespace KanbanShift.Modules.Providers.Contracts;

public enum ProviderKind
{
    ClaudeCode, Codex, GeminiCli
}

public sealed record ProviderInstallation(ProviderKind Kind, string DisplayName, string Command, bool Installed, string? Version,
    string InstallHint);

/// <summary>
/// Public facade of the Providers module for CLI install detection (`--version`).
/// Login status, profiles and sessions live in <see cref="IProviderRegistry"/> and never read the CLIs' credential files (D5).
/// </summary>
public sealed partial class ProvidersFacade
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private static readonly (ProviderKind Kind, string Name, string Command, string Hint)[] Known =
    [
        (ProviderKind.ClaudeCode, "Claude Code", "claude", "npm install -g @anthropic-ai/claude-code"),
        (ProviderKind.Codex, "Codex", "codex", "npm install -g @openai/codex"),
    ];

    public async Task<IReadOnlyList<ProviderInstallation>> DetectAsync(CancellationToken ct = default)
    {
        var tasks = Known.Select(async k =>
        {
            var r = await CommandProbe.RunAsync(k.Command, ["--version"], Timeout, ct: ct).ConfigureAwait(false);
            var version = r.Output is null ? null : VersionPattern().Match(r.Output) is { Success: true } m ? m.Value : null;
            return new ProviderInstallation(k.Kind, k.Name, k.Command, r.Found, version, k.Hint);
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?([-+.][0-9A-Za-z.-]+)?")]
    private static partial Regex VersionPattern();
}
