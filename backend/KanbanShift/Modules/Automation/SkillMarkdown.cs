using System.Text;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Automation;

internal static class SkillMarkdown
{
    internal static string NormalizeLineEndings(string text) =>
        text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static string StripFrontmatter(string markdown)
    {
        var normalized = NormalizeLineEndings(markdown);
        var lines = normalized.Split('\n');
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            for (var i = 1; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed is "---" or "...")
                {
                    return string.Join('\n', lines.Skip(i + 1)).Trim();
                }
            }
        }

        return normalized.Trim();
    }

    internal static string RenderSkillMarkdown(string description, IReadOnlyList<string> steps, IReadOnlyList<string> providers, string instructionsBody)
    {
        var normalizedDescription = string.IsNullOrWhiteSpace(description)
            ? string.Empty
            : AutomationStore.NormalizeSkillDescription(description);
        var sb = new StringBuilder();
        sb.Append("---\n");
        if (normalizedDescription.Length > 0)
        {
            sb.Append("description: ").Append(FormatYamlDoubleQuoted(normalizedDescription)).Append('\n');
        }

        AppendYamlScopeField(sb, "steps", steps);
        AppendYamlScopeField(sb, "providers", providers);
        sb.Append("---\n\n");
        sb.Append(NormalizeLineEndings(instructionsBody).Trim());
        sb.Append('\n');
        return sb.ToString();
    }

    private static void AppendYamlScopeField(StringBuilder sb, string key, IReadOnlyList<string> values)
    {
        if (values.Count == 0 || values.Any(v => v == "*"))
        {
            sb.Append(key).Append(": \"*\"\n");
            return;
        }

        sb.Append(key).Append(":\n");
        foreach (var value in values.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
        {
            sb.Append("  - ").Append(value).Append('\n');
        }
    }

    internal static bool TryParseSkillForComparison(
        string rawMarkdown,
        out string description,
        out IReadOnlyList<string> steps,
        out IReadOnlyList<string> providers,
        out string body)
    {
        var parsed = Parse(rawMarkdown);
        if (parsed.Error is not null || NormalizeLineEndings(rawMarkdown).Length > RepositoryManifestReader.MaxSkillBodyLength)
        {
            description = string.Empty;
            steps = [];
            providers = [];
            body = string.Empty;
            return false;
        }

        description = parsed.Description;
        steps = parsed.Steps;
        providers = parsed.Providers;
        body = parsed.Body;
        return true;
    }

    private static string FormatYamlDoubleQuoted(string value)
    {
        var singleLine = value.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ').Trim();
        var escaped = singleLine.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    internal sealed record SkillMarkdownParseResult(
        string Description,
        IReadOnlyList<string> Steps,
        IReadOnlyList<string> Providers,
        string Body,
        string? Error);

    internal static SkillMarkdownParseResult Parse(string rawText)
    {
        var normalized = NormalizeLineEndings(rawText);
        var lines = normalized.Split('\n');
        var steps = (IReadOnlyList<string>)["*"];
        var providers = (IReadOnlyList<string>)["*"];
        string? frontmatterDescription = null;
        var bodyStartLine = 0;

        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var closing = -1;
            for (var i = 1; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed is "---" or "...")
                {
                    closing = i;
                    break;
                }
            }

            if (closing < 0)
            {
                return new SkillMarkdownParseResult(string.Empty, [], [], string.Empty,
                    "Skill YAML frontmatter is missing a closing '---' line.");
            }

            bodyStartLine = closing + 1;
            var fm = ParseSkillFrontmatter(lines, 1, closing);
            if (fm.Error is not null)
            {
                return new SkillMarkdownParseResult(string.Empty, [], [], string.Empty, fm.Error);
            }

            frontmatterDescription = fm.Description;
            steps = fm.Steps;
            providers = fm.Providers;
        }

        var body = string.Join('\n', lines.Skip(bodyStartLine)).Trim();
        if (string.IsNullOrWhiteSpace(body))
        {
            return new SkillMarkdownParseResult(string.Empty, [], [], string.Empty,
                "Skill markdown body must not be empty.");
        }

        var description = !string.IsNullOrWhiteSpace(frontmatterDescription)
            ? AutomationStore.NormalizeSkillDescription(frontmatterDescription)
            : AutomationStore.ExtractDescription(body);

        return new SkillMarkdownParseResult(description, steps, providers, body, null);
    }

    private sealed record FrontmatterParseResult(
        string? Description,
        IReadOnlyList<string> Steps,
        IReadOnlyList<string> Providers,
        string? Error);

    private static FrontmatterParseResult ParseSkillFrontmatter(string[] lines, int start, int end)
    {
        string? description = null;
        IReadOnlyList<string>? parsedSteps = null;
        IReadOnlyList<string>? parsedProviders = null;

        for (var i = start; i < end; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            if (char.IsWhiteSpace(line[0]))
            {
                return new FrontmatterParseResult(null, [], [], "Unexpected indentation in skill YAML frontmatter.");
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return new FrontmatterParseResult(null, [], [], "Invalid key-value line in skill YAML frontmatter.");
            }

            var key = line[..colon].Trim();
            var valuePart = line[(colon + 1)..].Trim();

            if (key.Equals("description", StringComparison.OrdinalIgnoreCase))
            {
                var (scalar, nextIndex) = ReadYamlScalar(lines, i, end, valuePart);
                description = scalar;
                i = nextIndex;
            }
            else if (key.Equals("steps", StringComparison.OrdinalIgnoreCase))
            {
                var (values, nextIndex, err) = ReadYamlStringOrList(lines, i, end, valuePart, "steps");
                if (err is not null)
                {
                    return new FrontmatterParseResult(null, [], [], err);
                }

                i = nextIndex;
                var normalizedSteps = NormalizeSkillSteps(values, out var stepError);
                if (stepError is not null)
                {
                    return new FrontmatterParseResult(null, [], [], stepError);
                }

                parsedSteps = normalizedSteps;
            }
            else if (key.Equals("providers", StringComparison.OrdinalIgnoreCase))
            {
                var (values, nextIndex, err) = ReadYamlStringOrList(lines, i, end, valuePart, "providers");
                if (err is not null)
                {
                    return new FrontmatterParseResult(null, [], [], err);
                }

                i = nextIndex;
                var normalizedProviders = NormalizeSkillProviders(values, out var providerError);
                if (providerError is not null)
                {
                    return new FrontmatterParseResult(null, [], [], providerError);
                }

                parsedProviders = normalizedProviders;
            }
            else if (key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                // Optional informational name field: skip any indented continuation lines cleanly.
                var (_, nextIndex) = ReadYamlScalar(lines, i, end, valuePart);
                i = nextIndex;
            }
            else
            {
                return new FrontmatterParseResult(null, [], [], $"Unsupported skill frontmatter field '{key}'.");
            }
        }

        return new FrontmatterParseResult(
            description,
            parsedSteps ?? ["*"],
            parsedProviders ?? ["*"],
            null);
    }

    private static (string Value, int LastConsumedLine) ReadYamlScalar(string[] lines, int lineIndex, int end, string raw)
    {
        if (raw is "|" or "|-" or "|+" or ">" or ">-" or ">+" || raw.Length == 0)
        {
            var parts = new List<string>();
            var last = lineIndex;
            for (var j = lineIndex + 1; j < end; j++)
            {
                var next = lines[j];
                if (next.Length == 0)
                {
                    last = j;
                    continue;
                }

                if (!char.IsWhiteSpace(next[0]))
                {
                    break;
                }

                parts.Add(next.Trim());
                last = j;
            }

            return (string.Join(' ', parts), last);
        }

        var continuation = new List<string> { raw };
        var lastLine = lineIndex;
        for (var j = lineIndex + 1; j < end; j++)
        {
            var next = lines[j];
            if (next.Length == 0 || !char.IsWhiteSpace(next[0]))
            {
                break;
            }

            continuation.Add(next.Trim());
            lastLine = j;
        }

        return (UnquoteYaml(string.Join(' ', continuation)), lastLine);
    }

    private static (List<string> Values, int LastConsumedLine, string? Error) ReadYamlStringOrList(
        string[] lines,
        int lineIndex,
        int end,
        string raw,
        string fieldName)
    {
        if (raw.StartsWith('['))
        {
            if (!raw.EndsWith(']'))
            {
                return ([], lineIndex, $"Skill frontmatter '{fieldName}' inline list is missing a closing ']'.");
            }

            var inner = raw[1..^1].Trim();
            if (inner.Length == 0)
            {
                return ([], lineIndex, $"Skill frontmatter '{fieldName}' cannot be empty.");
            }

            var items = inner
                .Split(',')
                .Select(s => UnquoteYaml(s.Trim()))
                .ToList();
            if (items.Any(string.IsNullOrWhiteSpace))
            {
                return ([], lineIndex, $"Skill frontmatter '{fieldName}' contains an empty item.");
            }

            return (items, lineIndex, null);
        }

        if (raw.Length > 0)
        {
            var single = UnquoteYaml(raw);
            return ([single], lineIndex, null);
        }

        var values = new List<string>();
        var last = lineIndex;
        for (var j = lineIndex + 1; j < end; j++)
        {
            var next = lines[j];
            if (string.IsNullOrWhiteSpace(next))
            {
                last = j;
                continue;
            }

            if (!char.IsWhiteSpace(next[0]))
            {
                break;
            }

            var trimmed = next.Trim();
            if (!trimmed.StartsWith('-'))
            {
                return ([], j, $"Skill frontmatter '{fieldName}' list items must start with '- '.");
            }

            var itemValue = UnquoteYaml(trimmed[1..].Trim());
            if (string.IsNullOrWhiteSpace(itemValue))
            {
                return ([], j, $"Skill frontmatter '{fieldName}' contains an empty list item.");
            }

            values.Add(itemValue);
            last = j;
        }

        if (values.Count == 0)
        {
            return ([], last, $"Skill frontmatter '{fieldName}' must be '*' or a non-empty list.");
        }

        return (values, last, null);
    }

    private static IReadOnlyList<string> NormalizeSkillSteps(List<string> rawSteps, out string? error)
    {
        error = null;
        if (rawSteps.Count == 0)
        {
            error = "Skill frontmatter 'steps' must be '*' or a non-empty list of workflow steps.";
            return [];
        }

        var normalized = new List<string>(rawSteps.Count);
        foreach (var raw in rawSteps)
        {
            var trimmed = raw.Trim();
            if (trimmed == "*")
            {
                return ["*"];
            }

            if (!WorkflowStepCatalog.TryParse(trimmed, out var meta))
            {
                error = $"Skill frontmatter references unknown workflow step '{trimmed}'.";
                return [];
            }

            normalized.Add(meta.Name);
        }

        return [.. normalized.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal)];
    }

    private static IReadOnlyList<string> NormalizeSkillProviders(List<string> rawProviders, out string? error)
    {
        error = null;
        if (rawProviders.Count == 0)
        {
            error = "Skill frontmatter 'providers' must be '*' or a non-empty list of providers.";
            return [];
        }

        var normalized = new List<string>(rawProviders.Count);
        foreach (var raw in rawProviders)
        {
            var trimmed = raw.Trim();
            if (trimmed == "*")
            {
                return ["*"];
            }

            if (!ProviderWireNames.TryParse(trimmed, out var providerKind))
            {
                error = $"Skill frontmatter references unknown provider '{trimmed}'.";
                return [];
            }

            normalized.Add(ProviderWireNames.ToWireName(providerKind));
        }

        return [.. normalized.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal)];
    }

    internal static string UnquoteYaml(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            var inner = raw[1..^1];
            var sb = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length)
                {
                    var next = inner[++i];
                    sb.Append(next switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => next,
                    });
                }
                else
                {
                    sb.Append(inner[i]);
                }
            }

            return sb.ToString();
        }

        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        return raw;
    }
}
