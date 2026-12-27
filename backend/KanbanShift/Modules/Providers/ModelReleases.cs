using System.Collections.Frozen;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers;

/// <summary>
/// The few facts about models that a CLI does not report itself. Everything else in the pickers comes from the CLI.
/// Checked 2026-12-26:
///   Claude  https://platform.claude.com/docs/en/models/overview and the Claude Code changelog
///   Gemini  https://aistudio.google.com/docs/models
/// </summary>
internal static class ModelReleases
{
    private sealed record Release(ProviderKind Kind, string Family, int[] Version, string Name, Version MinCli);

    /// <summary>Newest models that an older CLI does not know: its alias still starts the previous generation.</summary>
    private static readonly Release[] NeedNewerCli =
    [
        new(ProviderKind.ClaudeCode, "claude-opus", [5, 6], "Opus 5.6", new Version(2, 1, 354)),
        new(ProviderKind.ClaudeCode, "claude-sonnet", [5, 6], "Sonnet 5.6", new Version(2, 1, 354)),
    ];

    // Claude Code's initialize response lists the current aliases. These explicit IDs are also
    // offered by its interactive picker and were checked with --model and initialize on 2.1.358.
    private static readonly (string Id, string Name)[] AdditionalClaudeModels =
    [
        ("claude-opus-5-5", "Opus 5.5"),
        ("claude-sonnet-5-5", "Sonnet 5.5"),
        ("claude-fable-5-1", "Fable 5.1"),
        ("claude-haiku-4-5-20251001", "Haiku 4.5"),
        ("claude-sonnet-5", "Sonnet 5"),
        ("claude-opus-5", "Opus 5"),
        ("claude-fable-5", "Fable 5"),
        ("claude-opus-4-8", "Opus 4.8"),
        ("claude-opus-4-7", "Opus 4.7"),
        ("claude-opus-4-6", "Opus 4.6"),
    ];

    public static IReadOnlyList<ModelDto> WithAdditionalClaudeModels(string? cliVersion, IReadOnlyList<ModelDto> models)
    {
        // Third-party Claude endpoints supply their own catalog. Use the resolved hosted alias as a guard.
        if (!Version.TryParse(cliVersion?.Split('-', '+')[0], out var installed) || installed < new Version(2, 1, 354)
            || !models.Any(m => m.Id == "opus" && m.ResolvedId?.StartsWith("claude-opus-", StringComparison.Ordinal) == true))
        {
            return models;
        }

        var seen = models.SelectMany(m => new[] { m.Id, m.ResolvedId ?? m.Id }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. models, .. AdditionalClaudeModels.Where(m => seen.Add(m.Id)).Select(m => new ModelDto(
            m.Id, $"Claude {m.Name}", false, m.Id switch
            {
                "claude-haiku-4-5-20251001" => [],
                "claude-opus-4-6" => ["low", "medium", "high", "max"],
                _ => ["low", "medium", "high", "xhigh", "max"],
            }, Description: "Availability depends on your Claude account.", ResolvedId: m.Id, Older: true))];
    }

    /// <summary>Google turned these off or serves another model under their name, but Gemini CLI can still list them.</summary>
    private static readonly FrozenSet<string> Replaced = new[]
    {
        "gemini-2.0-flash",
        "gemini-2.0-flash-lite",
        "gemini-2.5-flash",
        "gemini-2.5-pro",
        "gemini-3-pro-preview",
        "gemini-3.1-flash-lite-preview",
        "gemini-4-argon",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsReplaced(string id) => Replaced.Contains(id);

    /// <summary>Tells the user when only an update of the CLI brings the newest models. Null when there is nothing to do.</summary>
    public static string? UpdateNotice(ProviderKind kind, string? cliVersion, IReadOnlyList<ModelDto> models)
    {
        if (!Version.TryParse(cliVersion?.Split('-', '+')[0], out var installed))
        {
            return null;
        }

        var missing = NeedNewerCli.Where(r => r.Kind == kind && installed < r.MinCli && OffersOnlyOlder(models, r)).ToList();
        if (missing.Count == 0)
        {
            return null;
        }

        var names = string.Join(" and ", missing.Select(r => r.Name));
        return $"{names} {(missing.Count == 1 ? "needs" : "need")} {ProviderCatalog.DisplayName(kind)} {missing.Max(r => r.MinCli)} or newer. "
            + "Run `claude update`, then refresh.";
    }

    private static bool OffersOnlyOlder(IReadOnlyList<ModelDto> models, Release release)
    {
        var newest = new ModelGeneration(release.Family, release.Version);
        var offered = models.Select(m => ModelGeneration.Parse(m.ResolvedId ?? m.Id)).OfType<ModelGeneration>()
            .Where(g => string.Equals(g.Family.Split('[')[0], release.Family, StringComparison.OrdinalIgnoreCase)).ToList();
        return offered.Count > 0 && offered.TrueForAll(g => g.CompareTo(newest) < 0);
    }
}
