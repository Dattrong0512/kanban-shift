using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Modules.Providers;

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

    internal static readonly (ProviderKind Kind, string Command)[] Known =
    [
        (ProviderKind.ClaudeCode, "claude"),
        (ProviderKind.Codex, "codex"),
        (ProviderKind.GeminiCli, "gemini"),
    ];

    public async Task<IReadOnlyList<ProviderInstallation>> DetectAsync(CancellationToken ct = default)
    {
        var tasks = Known.Select(async k =>
        {
            var r = await CommandProbe.RunAsync(k.Command, ["--version"], Timeout, ct: ct).ConfigureAwait(false);
            return BuildInstallation(k.Kind, k.Command, r);
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    internal static ProviderInstallation BuildInstallation(ProviderKind kind, string command, ProbeResult result)
    {
        var version = result.Output is null ? null : VersionPattern().Match(result.Output) is { Success: true } m ? m.Value : null;
        return new ProviderInstallation(
            kind,
            ProviderCatalog.DisplayName(kind),
            command,
            result.Found,
            version,
            ProviderCatalog.InstallHint(kind));
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?([-+.][0-9A-Za-z.-]+)?")]
    private static partial Regex VersionPattern();
}
