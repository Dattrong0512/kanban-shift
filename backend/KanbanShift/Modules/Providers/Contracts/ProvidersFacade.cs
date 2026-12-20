using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure.Diagnostics;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Providers;
using Microsoft.Data.Sqlite;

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

    private readonly SqliteDatabase? _db;
    private readonly AdditionalCli? _additional;
    private readonly ProviderOptions? _options;

    public ProvidersFacade()
        : this(null, null, null)
    {
    }

    internal ProvidersFacade(SqliteDatabase? db, AdditionalCli? additional, ProviderOptions? options = null)
    {
        _db = db;
        _additional = additional;
        _options = options;
    }

    internal static readonly (ProviderKind Kind, string Command)[] Known =
    [
        (ProviderKind.ClaudeCode, "claude"),
        (ProviderKind.Codex, "codex"),
        (ProviderKind.GeminiCli, "gemini"),
    ];

    public async Task<IReadOnlyList<ProviderInstallation>> DetectAsync(CancellationToken ct = default)
    {
        var overrides = await LoadPathOverridesAsync(ct).ConfigureAwait(false);
        var tasks = Known.Select(async k =>
        {
            overrides.TryGetValue(k.Kind, out var overridePath);
            var exe = ProviderLocator.Find(k.Kind, overridePath, _options);
            var r = exe is null
                ? new ProbeResult(false, null, null, null)
                : await CommandProbe.RunAsync(exe, ["--version"], Timeout, ct: ct).ConfigureAwait(false);
            return BuildInstallation(k.Kind, k.Command, r);
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<Dictionary<ProviderKind, string>> LoadPathOverridesAsync(CancellationToken ct)
    {
        var result = new Dictionary<ProviderKind, string>();
        if (_additional is not null)
        {
            var geminiOverride = await _additional.GetPathOverrideAsync(ProviderKind.GeminiCli, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(geminiOverride))
            {
                result[ProviderKind.GeminiCli] = geminiOverride;
            }
        }

        if (_db is null)
        {
            return result;
        }

        try
        {
            await using var c = await _db.OpenReadAsync(ct).ConfigureAwait(false);
            var rows = await c.QueryAsync<(string Kind, string? Path_Override)>(new CommandDefinition(
                "SELECT kind, path_override FROM providers WHERE path_override IS NOT NULL",
                cancellationToken: ct)).ConfigureAwait(false);
            foreach (var (kind, pathOverride) in rows)
            {
                if (!string.IsNullOrWhiteSpace(pathOverride))
                {
                    result[ProviderCatalog.FromDb(kind)] = pathOverride;
                }
            }
        }
        catch (SqliteException)
        {
            // Table may not exist yet before migrations run.
        }

        return result;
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
