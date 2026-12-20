using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Providers;

internal static partial class ProviderModelCatalog
{
    internal static string? NextCodexCursor(JsonNode? response) =>
        response is JsonObject obj ? StringNode(obj, "nextCursor", "next_cursor") : null;

    /// <summary>Effort levels as the CLI reports them; only short lowercase words are kept (they become CLI arguments).</summary>
    private static List<string> EffortList(JsonArray? values) =>
        [.. (values ?? []).Select(EffortValue).OfType<string>().Distinct(StringComparer.Ordinal)];

    private static string? EffortValue(JsonNode? value) =>
        value?.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { } s && s.Trim() is { } trimmed && EffortLevels.IsValid(trimmed)
            ? trimmed
            : null;

    private static string? StringNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                var text = value.GetValue<string>().Trim();
                if (text.Length > 0)
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static bool? BoolNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue value)
            {
                if (value.GetValueKind() == JsonValueKind.True)
                {
                    return true;
                }

                if (value.GetValueKind() == JsonValueKind.False)
                {
                    return false;
                }
            }
        }

        return null;
    }

    private static JsonArray? ArrayNode(JsonObject obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonArray array)
            {
                return array;
            }
        }

        return null;
    }

    internal static IReadOnlyList<ModelDto> ClaudeFallbackModels() =>
    [
        new ModelDto("claude-sonnet-4-6", "Claude Sonnet 4.6 (claude-sonnet-4-6)", true, ["low", "medium", "high"], "medium"),
        new ModelDto("claude-opus-4-6", "Claude Opus 4.6 (claude-opus-4-6)", false, ["low", "medium", "high", "max"], "high"),
        new ModelDto("claude-haiku-4-5", "Claude Haiku 4.5 (claude-haiku-4-5)", false, []),
    ];

    internal static List<ModelDto> ParseClaudeModels(JsonArray? rawModels)
    {
        var objects = (rawModels ?? []).OfType<JsonObject>().ToList();
        if (objects.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        string? defaultHint = null;
        List<string> defaultHintEfforts = [];
        foreach (var m in objects)
        {
            var rawId = StringNode(m, "value", "id", "model") ?? "";
            var rawName = StringNode(m, "displayName", "display_name", "name") ?? "";
            if (!IsClaudeDefaultPseudoModel(rawId, rawName))
            {
                continue;
            }

            defaultHint = StringNode(m, "resolvedModel", "resolved_model", "modelId", "model_id", "description", "displayName", "display_name");
            var hintSupportsEffort = BoolNode(m, "supportsEffort", "supports_effort");
            if (hintSupportsEffort != false)
            {
                defaultHintEfforts = EffortList(ArrayNode(m, "supportedEffortLevels", "supported_effort_levels", "effortLevels"));
            }
        }

        var parsed = new List<(ModelDto Model, string? ResolvedId, string? Description)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in objects)
        {
            var id = StringNode(m, "value", "id", "model") ?? "";
            var rawDisplay = StringNode(m, "displayName", "display_name", "name") ?? "";
            if (id.Length == 0 || IsClaudeDefaultPseudoModel(id, rawDisplay) || !seen.Add(id))
            {
                continue;
            }

            var description = StringNode(m, "description");
            var resolved = StringNode(m, "resolvedModel", "resolved_model", "modelId", "model_id");
            if (string.Equals(resolved, "default", StringComparison.OrdinalIgnoreCase))
            {
                resolved = null;
            }

            var displayName = FormatClaudeDisplayName(id, rawDisplay, resolved, description);
            var supportsEffort = BoolNode(m, "supportsEffort", "supports_effort");
            var efforts = ResolveClaudeEfforts(id, resolved, displayName, supportsEffort,
                ArrayNode(m, "supportedEffortLevels", "supported_effort_levels", "effortLevels"));
            var defaultEffort = EffortValue(m["defaultEffort"] ?? m["default_effort"] ?? m["defaultEffortLevel"]);
            if (defaultEffort is not null && !efforts.Contains(defaultEffort, StringComparer.Ordinal))
            {
                defaultEffort = null;
            }

            var explicitDefault = BoolNode(m, "isDefault", "is_default") == true;
            parsed.Add((new ModelDto(id, displayName, explicitDefault, efforts, defaultEffort, description), resolved, description));
        }

        if (parsed.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        var defaultIndex = parsed.FindIndex(item => item.Model.IsDefault);
        if (defaultIndex < 0 && !string.IsNullOrWhiteSpace(defaultHint))
        {
            defaultIndex = MatchClaudeDefaultIndex(parsed, defaultHint);
        }

        if (defaultIndex < 0)
        {
            defaultIndex = 0;
        }

        var result = new List<ModelDto>(parsed.Count);
        for (var i = 0; i < parsed.Count; i++)
        {
            var item = parsed[i].Model;
            var efforts = item.Efforts is { Count: > 0 }
                ? item.Efforts
                : i == defaultIndex && defaultHintEfforts.Count > 0
                    ? defaultHintEfforts
                    : item.Efforts;
            result.Add(item with
            {
                IsDefault = i == defaultIndex,
                Efforts = efforts,
            });
        }

        return result;
    }

    internal static List<ModelDto> NormalizeCachedClaudeModels(IReadOnlyList<ModelDto> stored)
    {
        if (stored.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        var result = new List<ModelDto>(stored.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in stored)
        {
            var id = (model.Id ?? "").Trim();
            var rawDisplay = (model.DisplayName ?? "").Trim();
            if (id.Length == 0 || IsClaudeDefaultPseudoModel(id, rawDisplay) || !seen.Add(id))
            {
                continue;
            }

            var displayName = FormatClaudeDisplayName(id, rawDisplay, null, null);
            var efforts = model.Efforts is { Count: > 0 }
                ? model.Efforts
                : DefaultClaudeEfforts(id, null, displayName);
            var defaultEffort = model.DefaultEffort is { } d && efforts.Contains(d, StringComparer.Ordinal) ? d : null;
            result.Add(new ModelDto(id, displayName, model.IsDefault, efforts, defaultEffort, model.Description));
        }

        if (result.Count == 0)
        {
            return [.. ClaudeFallbackModels()];
        }

        if (!result.Any(m => m.IsDefault))
        {
            result[0] = result[0] with
            {
                IsDefault = true,
            };
        }

        return result;
    }

    private static bool IsClaudeDefaultPseudoModel(string id, string displayName) =>
        string.Equals(id, "default", StringComparison.OrdinalIgnoreCase)
        || displayName.StartsWith("Default", StringComparison.OrdinalIgnoreCase);

    private static string FormatClaudeDisplayName(string id, string rawDisplay, string? resolvedModel, string? description)
    {
        var canonicalId = ResolveClaudeCanonicalId(id, resolvedModel, rawDisplay, description);
        var versionedTitle = BuildClaudeVersionedTitle(canonicalId, rawDisplay, description);
        var contextSuffix = ExtractClaudeContextSuffix(id, rawDisplay, description);
        var label = string.IsNullOrEmpty(contextSuffix) ? versionedTitle : $"{versionedTitle} {contextSuffix}";
        var badgeId = string.Equals(id, canonicalId, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(canonicalId)
            ? id
            : canonicalId;
        if (label.Contains($"({badgeId})", StringComparison.OrdinalIgnoreCase))
        {
            return label;
        }

        if (!string.IsNullOrEmpty(badgeId) && !label.Contains(badgeId, StringComparison.OrdinalIgnoreCase))
        {
            return $"{label} ({badgeId})";
        }

        return label;
    }

    private static string ResolveClaudeCanonicalId(string id, string? resolvedModel, string rawDisplay, string? description)
    {
        if (!string.IsNullOrWhiteSpace(resolvedModel))
        {
            return resolvedModel.Trim();
        }

        if (id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            return id;
        }

        foreach (var text in new[] { rawDisplay, description })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var explicitId = ClaudeModelIdRegex().Match(text);
            if (explicitId.Success)
            {
                return explicitId.Value.ToLowerInvariant();
            }

            var familyVersion = ClaudeFamilyVersionRegex().Match(text);
            if (familyVersion.Success)
            {
                var family = familyVersion.Groups[1].Value.ToLowerInvariant();
                var version = familyVersion.Groups[2].Value.Replace('.', '-');
                return $"claude-{family}-{version}";
            }
        }

        var baseAlias = StripBracketSuffix(id).ToLowerInvariant();
        return baseAlias switch
        {
            "opus" => "claude-opus-4-6",
            "sonnet" => "claude-sonnet-4-6",
            "haiku" => "claude-haiku-4-5",
            _ => id,
        };
    }

    private static string BuildClaudeVersionedTitle(string canonicalId, string rawDisplay, string? description)
    {
        var fromId = ClaudeIdVersionRegex().Match(canonicalId);
        if (fromId.Success)
        {
            var family = CapitalizeWord(fromId.Groups[1].Value);
            var version = fromId.Groups[2].Value.Replace('-', '.');
            return $"Claude {family} {version}";
        }

        foreach (var text in new[] { rawDisplay, description })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var match = ClaudeFamilyVersionRegex().Match(text);
            if (match.Success)
            {
                return $"Claude {CapitalizeWord(match.Groups[1].Value)} {match.Groups[2].Value}";
            }
        }

        return string.IsNullOrWhiteSpace(rawDisplay) ? canonicalId : rawDisplay;
    }

    private static string? ExtractClaudeContextSuffix(string id, string rawDisplay, string? description)
    {
        if (id.Contains("[1m]", StringComparison.OrdinalIgnoreCase)
            || rawDisplay.Contains("1M", StringComparison.OrdinalIgnoreCase)
            || (description is not null && description.Contains("1M context", StringComparison.OrdinalIgnoreCase)))
        {
            return "1M";
        }

        return null;
    }

    private static List<string> ResolveClaudeEfforts(string id, string? resolvedModel, string displayName, bool? supportsEffort, JsonArray? rawEfforts)
    {
        if (supportsEffort == false)
        {
            return [];
        }

        var parsed = EffortList(rawEfforts);
        if (parsed.Count > 0)
        {
            return parsed;
        }

        return DefaultClaudeEfforts(id, resolvedModel, displayName);
    }

    private static List<string> DefaultClaudeEfforts(string id, string? resolvedModel, string displayName)
    {
        var combined = $"{id} {resolvedModel} {displayName}";
        if (combined.Contains("haiku", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (combined.Contains("opus", StringComparison.OrdinalIgnoreCase))
        {
            return ["low", "medium", "high", "max"];
        }

        if (combined.Contains("sonnet", StringComparison.OrdinalIgnoreCase))
        {
            return ["low", "medium", "high"];
        }

        return [];
    }

    private static int MatchClaudeDefaultIndex(List<(ModelDto Model, string? ResolvedId, string? Description)> items, string hint)
    {
        var hintId = ClaudeModelIdRegex().Match(hint);
        if (hintId.Success)
        {
            var matched = items.FindIndex(item =>
                string.Equals(item.Model.Id, hintId.Value, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.ResolvedId, hintId.Value, StringComparison.OrdinalIgnoreCase)
                || item.Model.DisplayName.Contains(hintId.Value, StringComparison.OrdinalIgnoreCase));
            if (matched >= 0)
            {
                return matched;
            }
        }

        var hintFamily = ClaudeFamilyVersionRegex().Match(hint);
        if (hintFamily.Success)
        {
            var family = hintFamily.Groups[1].Value;
            var version = hintFamily.Groups[2].Value;
            var exact = items.FindIndex(item =>
                item.Model.DisplayName.Contains($"{family} {version}", StringComparison.OrdinalIgnoreCase)
                && !item.Model.Id.Contains('[', StringComparison.Ordinal));
            if (exact >= 0)
            {
                return exact;
            }

            var byFamily = items.FindIndex(item =>
                string.Equals(StripBracketSuffix(item.Model.Id), family, StringComparison.OrdinalIgnoreCase)
                && !item.Model.Id.Contains('[', StringComparison.Ordinal));
            if (byFamily >= 0)
            {
                return byFamily;
            }
        }

        foreach (var family in new[] { "opus", "sonnet", "haiku" })
        {
            if (hint.Contains(family, StringComparison.OrdinalIgnoreCase))
            {
                var idx = items.FindIndex(item =>
                    item.Model.Id.Contains(family, StringComparison.OrdinalIgnoreCase)
                    && !item.Model.Id.Contains('[', StringComparison.Ordinal));
                if (idx >= 0)
                {
                    return idx;
                }
            }
        }

        return -1;
    }

    private static string StripBracketSuffix(string value)
    {
        var idx = value.IndexOf('[');
        return idx > 0 ? value[..idx] : value;
    }

    private static string CapitalizeWord(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();

    /// <summary>PoC-Claude F5: the initialize control request lists models without calling a model.</summary>
    internal static List<ModelDto> ParseCodexModels(IEnumerable<JsonObject> rawModels)
    {
        var list = new List<ModelDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in rawModels)
        {
            var id = StringNode(m, "id", "model") ?? "";
            if (id.Length == 0 || string.Equals(id, "default", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
            {
                continue;
            }

            var rawDisplay = StringNode(m, "displayName", "display_name", "name") ?? id;
            var displayName = FormatCodexDisplayName(id, rawDisplay);
            var description = StringNode(m, "description");
            var isDefault = BoolNode(m, "isDefault", "is_default") == true;
            var effortNodes = ArrayNode(
                m,
                "supportedReasoningEfforts",
                "supported_reasoning_efforts",
                "reasoningEfforts",
                "reasoning_efforts",
                "supportedEffortLevels",
                "supported_effort_levels",
                "efforts");
            var efforts = ExtractCodexEfforts(effortNodes);
            var defaultEffort = EffortValue(m["defaultReasoningEffort"] ?? m["default_reasoning_effort"] ?? m["defaultEffort"] ?? m["default_effort"]);
            if (defaultEffort is not null && efforts.Count > 0 && !efforts.Contains(defaultEffort, StringComparer.Ordinal))
            {
                defaultEffort = null;
            }

            list.Add(new ModelDto(id, displayName, isDefault, efforts, defaultEffort, description));
        }

        if (list.Count > 0 && !list.Any(m => m.IsDefault))
        {
            list[0] = list[0] with
            {
                IsDefault = true,
            };
        }

        return list;
    }

    private static List<string> ExtractCodexEfforts(JsonArray? values)
    {
        var efforts = new List<string>();
        foreach (var item in values ?? [])
        {
            var value = item?.GetValueKind() == JsonValueKind.String
                ? EffortValue(item)
                : EffortValue(
                    item?["reasoningEffort"]
                    ?? item?["reasoning_effort"]
                    ?? item?["effort"]
                    ?? item?["value"]
                    ?? item?["level"]
                    ?? item?["id"]
                    ?? item?["name"]);
            if (value is not null && !efforts.Contains(value, StringComparer.Ordinal))
            {
                efforts.Add(value);
            }
        }

        return efforts;
    }

    private static string FormatCodexDisplayName(string id, string rawDisplay)
    {
        var trimmed = rawDisplay.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, id, StringComparison.Ordinal))
        {
            return id;
        }

        if (trimmed.Contains($"({id})", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return $"{trimmed} ({id})";
    }

    internal static List<ModelDto> NormalizeCachedCodexModels(List<ModelDto> stored)
    {
        var list = new List<ModelDto>(stored.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in stored)
        {
            var id = (model.Id ?? "").Trim();
            if (id.Length == 0 || string.Equals(id, "default", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
            {
                continue;
            }

            var displayName = FormatCodexDisplayName(id, model.DisplayName ?? id);
            list.Add(model with
            {
                Id = id,
                DisplayName = displayName,
            });
        }

        if (list.Count > 0 && !list.Any(m => m.IsDefault))
        {
            list[0] = list[0] with
            {
                IsDefault = true,
            };
        }

        return list;
    }

    [GeneratedRegex(@"claude-(?:opus|sonnet|haiku)-[0-9]+(?:-[0-9]+)*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeModelIdRegex();

    [GeneratedRegex(@"\b(opus|sonnet|haiku)\s+(\d+(?:\.\d+)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeFamilyVersionRegex();

    [GeneratedRegex(@"^claude-(opus|sonnet|haiku)-(\d+(?:-\d+)?)(?:-\d{8})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClaudeIdVersionRegex();
}
