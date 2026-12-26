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
