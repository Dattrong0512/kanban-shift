using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers;

/// <summary>
/// Turns what each CLI reports into the model list of the pickers. Names, reasoning levels and defaults come from the CLI and are
/// never guessed. Generations are read from the reported ids, so no version number is written here (see <see cref="ModelReleases"/>).
/// </summary>
internal static partial class ProviderModelCatalog
{
    /// <summary>Claude Code resolves these names to its newest models by itself; used only when it did not report a list.</summary>
    internal static IReadOnlyList<ModelDto> ClaudeAliases() =>
    [
        new ModelDto("opus", "Opus (latest)", false, []),
        new ModelDto("sonnet", "Sonnet (latest)", false, []),
        new ModelDto("fable", "Fable (latest)", false, []),
        new ModelDto("haiku", "Haiku (latest)", false, []),
    ];

    internal static string? NextCodexCursor(JsonNode? response) =>
        response is JsonObject obj ? StringNode(obj, "nextCursor", "next_cursor") : null;

    /// <summary>PoC-Claude F5: the initialize control request lists models without calling a model.</summary>
    internal static List<ModelDto> ParseClaudeModels(JsonArray? rawModels)
    {
        var models = new List<ModelDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? defaultId = null;
        foreach (var m in (rawModels ?? []).OfType<JsonObject>())
        {
            var id = StringNode(m, "value", "id", "model") ?? "";
            var name = StringNode(m, "displayName", "display_name", "name") ?? id;
            var description = StringNode(m, "description");
            var resolved = StringNode(m, "resolvedModel", "resolved_model") ?? ClaudeIdFromText(id, name, description);
            if (string.Equals(id, "default", StringComparison.OrdinalIgnoreCase))
            {
                // Not a model of its own: it names the model the CLI uses when none is chosen.
                defaultId = resolved ?? ClaudeIdFromText(null, description);
                continue;
            }

            if (id.Length == 0 || IsRetired(m) || !seen.Add(id))
            {
                continue;
            }

            var efforts = BoolNode(m, "supportsEffort", "supports_effort") == false
                ? []
                : EffortList(ArrayNode(m, "supportedEffortLevels", "supported_effort_levels"));
            models.Add(new ModelDto(id, ClaudeDisplayName(id, name, resolved, description), BoolNode(m, "isDefault", "is_default") == true,
                efforts, DefaultEffort(m, efforts, "defaultEffortLevel", "defaultEffort", "default_effort"), description, resolved ?? id));
        }

        if (defaultId is not null && !models.Any(m => m.IsDefault))
        {
            SetDefault(models, models.FindIndex(m => string.Equals(m.ResolvedId, defaultId, StringComparison.OrdinalIgnoreCase)));
        }

        return [.. Finish(models, preserveProviderOrder: true).OrderBy(m => m.Older).ThenBy(m => m.Id switch
        {
            "opus" => 0,
            "sonnet" => 1,
            "fable" => 2,
            "haiku" => 3,
            _ => 4,
        })];
    }

    internal static List<ModelDto> ParseCodexModels(IEnumerable<JsonObject> rawModels)
    {
        var models = new List<ModelDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? defaultId = null;
        foreach (var m in rawModels)
        {
            var id = StringNode(m, "id", "model") ?? "";
            if (id.Length == 0 || string.Equals(id, "default", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
            {
                continue;
            }

            var isDefault = BoolNode(m, "isDefault", "is_default") == true;
            if (IsRetired(m))
            {
                // A default that the CLI replaces points at its replacement.
                defaultId = isDefault ? StringNode(m, "upgrade") : defaultId;
                continue;
            }

            var name = StringNode(m, "displayName", "display_name") ?? id;
            // The app server uses labels like GPT-6.2-Sol; the picker uses GPT-6.2 Sol.
            if (name.StartsWith("GPT-", StringComparison.Ordinal))
            {
                name = name[..4] + name[4..].Replace('-', ' ');
            }

            var efforts = CodexEfforts(ArrayNode(m, "supportedReasoningEfforts", "supported_reasoning_efforts"));
            models.Add(new ModelDto(id, NameWithId(name, id), isDefault, efforts,
                DefaultEffort(m, efforts, "defaultReasoningEffort", "default_reasoning_effort"), StringNode(m, "description"), id));
        }

        if (defaultId is not null && !models.Any(m => m.IsDefault))
        {
            SetDefault(models, models.FindIndex(m => string.Equals(m.Id, defaultId, StringComparison.OrdinalIgnoreCase)));
        }

        return Finish(models, preserveProviderOrder: true);
    }

    /// <summary>
    /// Marks older models and puts them last unless the caller preserves the provider's order.
    /// An older default moves to the newest model of its family.
    /// </summary>
    internal static List<ModelDto> Finish(List<ModelDto> models, bool preserveProviderOrder = false)
    {
        if (models.Count == 0)
        {
            return models;
        }

        if (!models.Any(m => m.IsDefault))
        {
            SetDefault(models, 0);
        }

        var generations = models.ConvertAll(m => ModelGeneration.Parse(m.ResolvedId ?? m.Id));
        var newest = generations.OfType<ModelGeneration>()
            .GroupBy(g => g.Family, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Max()!, StringComparer.OrdinalIgnoreCase);
        var older = models.Select((m, i) => ModelReleases.IsReplaced(m.ResolvedId ?? m.Id)
            || (generations[i] is { } own && own.CompareTo(newest[own.Family]) < 0)).ToList();

        // An automatic choice such as "auto" is as old as the oldest model it names.
        var oldIds = models.Where((_, i) => older[i]).Select(m => m.Id).ToList();
        for (var i = 0; i < models.Count; i++)
        {
            older[i] |= generations[i] is null && models[i].Description is { } text
                && oldIds.Exists(id => text.Contains(id, StringComparison.OrdinalIgnoreCase));
        }

        var current = models.FindIndex(m => m.IsDefault);
        if (older.TrueForAll(o => o))
        {
            older[current] = false;
        }
        else if (older[current])
        {
            var family = generations[current]?.Family;
            var next = older.Select((o, i) => (Old: o, Index: i)).Where(x => !x.Old)
                .OrderByDescending(x => family is not null && string.Equals(generations[x.Index]?.Family, family, StringComparison.OrdinalIgnoreCase))
                .First().Index;
            models = models.ConvertAll(m => m with { IsDefault = false });
            SetDefault(models, next);
        }

        var marked = models.Select((m, i) => m with { Older = older[i] });
        return [.. (preserveProviderOrder ? marked : marked.OrderBy(m => m.Older))];
    }

    private static void SetDefault(List<ModelDto> models, int index)
    {
        if (index >= 0)
        {
            models[index] = models[index] with { IsDefault = true };
        }
    }

    /// <summary>Hidden, deprecated or replaced: the CLI itself does not want new work to use this model.</summary>
    private static bool IsRetired(JsonObject m) =>
        BoolNode(m, "hidden", "isHidden") == true
        || BoolNode(m, "deprecated", "isDeprecated") == true
        || StringNode(m, "upgrade") is not null
        || m["upgradeInfo"] is JsonObject;

    /// <summary>Effort levels as the CLI reports them; only short lowercase words are kept (they become CLI arguments).</summary>
    private static List<string> EffortList(JsonArray? values) =>
        [.. (values ?? []).Select(EffortValue).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static List<string> CodexEfforts(JsonArray? values) =>
        [.. (values ?? []).Select(v => EffortValue(v is JsonObject o ? o["reasoningEffort"] ?? o["reasoning_effort"] : v))
            .OfType<string>().Distinct(StringComparer.Ordinal)];

    private static string? DefaultEffort(JsonObject m, List<string> efforts, params string[] keys) =>
        StringNode(m, keys) is { } value && efforts.Contains(value, StringComparer.Ordinal) ? value : null;

    private static string? EffortValue(JsonNode? value) =>
        value?.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Trim() is { } text && EffortLevels.IsValid(text) ? text : null;

    private static string? StringNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>().Trim() is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }

    private static bool? BoolNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag))
            {
                return flag;
            }
        }

        return null;
    }

    private static JsonArray? ArrayNode(JsonObject obj, params string[] keys) => keys.Select(key => obj[key]).OfType<JsonArray>().FirstOrDefault();

    private static string ClaudeDisplayName(string id, string name, string? resolved, string? description)
    {
        var fullId = resolved ?? id;
        var title = name;
        if (ModelGeneration.Parse(fullId) is { } generation && generation.Family.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            var family = generation.Family["claude-".Length..].Split('[')[0].Replace('-', ' ');
            title = $"Claude {CultureInfo.InvariantCulture.TextInfo.ToTitleCase(family)} {generation.Label}";
        }

        var largeContext = id.Contains("[1m]", StringComparison.OrdinalIgnoreCase)
            || name.Contains("1M", StringComparison.Ordinal)
            || description?.Contains("1M context", StringComparison.OrdinalIgnoreCase) == true;
        return NameWithId(largeContext && !title.Contains("1M", StringComparison.Ordinal) ? title + " 1M" : title, fullId);
    }

    private static string NameWithId(string name, string id) =>
        name.Contains(id, StringComparison.Ordinal) ? name : $"{name} ({id})";

    /// <summary>
    /// Claude Code versions without <c>resolvedModel</c> name the version only in the text, such as "Opus 5.5 · For complex work".
    /// </summary>
    private static string? ClaudeIdFromText(string? alias, params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (text is not null && FamilyVersionRegex().Match(text) is { Success: true } match
                && (alias is null || string.Equals(alias.Split('[')[0], match.Groups[1].Value, StringComparison.OrdinalIgnoreCase)))
            {
                return $"claude-{match.Groups[1].Value.ToLowerInvariant()}-{match.Groups[2].Value.Replace('.', '-')}";
            }
        }

        return null;
    }

    [GeneratedRegex(@"\b([A-Z][a-z]+) (\d+(?:\.\d+)?)\b", RegexOptions.CultureInvariant)]
    private static partial Regex FamilyVersionRegex();
}

/// <summary>
/// Family and generation read from a model id: <c>gpt-6.2-sol</c> is family <c>gpt-sol</c> generation 6.2, and
/// <c>claude-opus-5-5</c> is family <c>claude-opus</c> generation 5.5. Ids without a version have no generation.
/// </summary>
internal sealed partial record ModelGeneration(string Family, IReadOnlyList<int> Version) : IComparable<ModelGeneration>
{
    public string Label => string.Join('.', Version);

    public static ModelGeneration? Parse(string id)
    {
        var bracket = id.IndexOf('[', StringComparison.Ordinal);
        var variant = bracket > 0 ? id[bracket..] : "";
        var tokens = (bracket > 0 ? id[..bracket] : id).Split('-');
        var start = Array.FindIndex(tokens, t => VersionToken().IsMatch(t));
        if (start < 0)
        {
            return null;
        }

        var version = tokens[start].Split('.').Select(int.Parse).ToList();
        if (version.Count == 1)
        {
            // Claude ids write 5.5 as 5-5. Longer numbers after it are release dates.
            version.AddRange(tokens.Skip(start + 1).TakeWhile(t => t.Length <= 2 && t.All(char.IsAsciiDigit)).Select(int.Parse));
        }

        var family = string.Join('-', tokens.Where(t => t.Length > 0 && !t.All(c => char.IsAsciiDigit(c) || c == '.')));
        return new ModelGeneration(family + variant, version);
    }

    public int CompareTo(ModelGeneration? other)
    {
        for (var i = 0; other is not null && i < Math.Max(Version.Count, other.Version.Count); i++)
        {
            var order = Version.ElementAtOrDefault(i).CompareTo(other.Version.ElementAtOrDefault(i));
            if (order != 0)
            {
                return order;
            }
        }

        return other is null ? 1 : 0;
    }

    [GeneratedRegex(@"^\d{1,2}(\.\d{1,2})*$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionToken();
}
