using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.IssueTracking.Contracts;

namespace KanbanShift.Modules.IssueTracking;

/// <summary>
/// D30: acceptance criteria come from a configured custom field (by id) or from a heading section of the markdown
/// description. Items are list entries; without list markers, blank-line separated paragraphs.
/// </summary>
internal static partial class AcceptanceCriteriaParser
{
    public const int MaxItems = 50;
    public const int MaxItemLength = 2000;

    public static (IReadOnlyList<string> Items, bool Found) Extract(JsonElement issue, string? description, AcSourceDto source)
    {
        switch (source.Kind)
        {
            case AcSourceDto.Field:
                var value = FindCustomField(issue, source.FieldId);
                if (value is null)
                {
                    return ([], false);
                }

                var items = value.Value.ValueKind == JsonValueKind.Array
                    ? [.. value.Value.EnumerateArray().Select(TextOf).Where(t => t.Length > 0).Select(Clean)]
                    : SplitItems(TextOf(value.Value));
                return (Limit(items), items.Count > 0);
            case AcSourceDto.Heading:
                var section = FindSection(description ?? "", source.Headings ?? AcSourceDto.DefaultHeadings);
                if (section is null)
                {
                    return ([], false);
                }

                var parsed = SplitItems(section);
                return (Limit(parsed), parsed.Count > 0);
            default:
                return ([], false);
        }
    }

    /// <summary>Text used for matching AC across versions: folded case/diacritics, collapsed whitespace, no trailing punctuation.</summary>
    public static string Normalize(string text)
    {
        var folded = VietFold.Fold(text);
        var collapsed = WhitespaceRegex().Replace(folded, " ").Trim();
        return collapsed.TrimEnd('.', ';', ',', ':', '!').Trim();
    }

    /// <summary>The markdown between a matching heading and the next heading of the same or a higher level.</summary>
    internal static string? FindSection(string markdown, IReadOnlyList<string> headings)
    {
        var wanted = headings.Select(Normalize).Where(h => h.Length > 0).ToHashSet(StringComparer.Ordinal);
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var (level, title, inline) = HeadingOf(lines[i]);
            if (level == 0)
            {
                // "AC: the user can sign in" — a label with inline content only starts a section when it is a wanted heading.
                var label = LabelHeadingRegex().Match(lines[i].Trim());
                if (label.Success)
                {
                    (level, title, inline) = (7, label.Groups[1].Value.Trim(), label.Groups[2].Value);
                }
            }

            if (level == 0 || !wanted.Contains(Normalize(title)))
            {
                continue;
            }

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(inline))
            {
                sb.Append(inline).Append('\n');
            }

            for (var j = i + 1; j < lines.Length; j++)
            {
                var (nextLevel, _, _) = HeadingOf(lines[j]);
                if (nextLevel != 0 && nextLevel <= level)
                {
                    break;
                }

                sb.Append(lines[j]).Append('\n');
            }

            return sb.ToString();
        }

        return null;
    }

    /// <summary>
    /// Heading level of a line: markdown "#".."######" are 1-6; a bold line "**Title**" or a bare "Title:" line is level 7
    /// (a weak heading that ends at any other heading).
    /// </summary>
    private static (int Level, string Title, string? Inline) HeadingOf(string line)
    {
        var t = line.Trim();
        var md = MarkdownHeadingRegex().Match(t);
        if (md.Success)
        {
            return (md.Groups[1].Value.Length, md.Groups[2].Value.Trim().Trim('*', '_', ':', ' '), null);
        }

        var bold = BoldHeadingRegex().Match(t);
        if (bold.Success)
        {
            return (7, bold.Groups[1].Value.Trim().TrimEnd(':'), bold.Groups[2].Value);
        }

        var label = LabelHeadingRegex().Match(t);
        if (label.Success && label.Groups[2].Value.Trim().Length == 0)
        {
            return (7, label.Groups[1].Value.Trim(), null);
        }

        return (0, "", null);
    }

    internal static List<string> SplitItems(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var items = new List<StringBuilder>();
        var sawMarker = lines.Any(l => ListItemRegex().IsMatch(l));
        StringBuilder? current = null;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0)
            {
                if (!sawMarker)
                {
                    current = null;
                }

                continue;
            }

            var item = ListItemRegex().Match(line);
            if (item.Success)
            {
                current = new StringBuilder(item.Groups[1].Value.Trim());
                items.Add(current);
                continue;
            }

            if (current is null)
            {
                if (sawMarker)
                {
                    // Intro text before the first list item ("The user can:") is not a criterion.
                    continue;
                }

                current = new StringBuilder(line.Trim());
                items.Add(current);
                continue;
            }

            current.Append(' ').Append(line.Trim());
        }

        return [.. items.Select(b => Clean(b.ToString())).Where(s => s.Length > 0)];
    }

    private static string Clean(string text)
    {
        var t = CheckboxRegex().Replace(text.Trim(), "");
        t = WhitespaceRegex().Replace(t, " ").Trim();
        return t.Length > MaxItemLength ? t[..MaxItemLength] : t;
    }

    private static List<string> Limit(List<string> items) => items.Count > MaxItems ? [.. items.Take(MaxItems)] : items;

    /// <summary>evidence view: customFields maps display name → {id, value}; it may sit at the root or under fields.</summary>
    private static JsonElement? FindCustomField(JsonElement rawIssue, string? fieldId)
    {
        if (string.IsNullOrEmpty(fieldId))
        {
            return null;
        }

        var issue = JiraJson.UnwrapIssue(rawIssue);
        foreach (var holder in new[] { issue, JiraJson.Fields(issue) })
        {
            if (holder.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (holder.TryGetProperty(fieldId, out var direct) && direct.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                return direct;
            }

            if (!holder.TryGetProperty("customFields", out var custom) || custom.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var p in custom.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Object
                    && JiraJson.String(p.Value, "id") == fieldId
                    && p.Value.TryGetProperty("value", out var v)
                    && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    return v;
                }
            }
        }

        return null;
    }

    /// <summary>Custom fields of an issue for the AC-source picker.</summary>
    public static IReadOnlyList<JiraFieldDto> ListCustomFields(JsonElement rawIssue)
    {
        var result = new List<JiraFieldDto>();
        var issue = JiraJson.UnwrapIssue(rawIssue);
        foreach (var holder in new[] { issue, JiraJson.Fields(issue) })
        {
            if (holder.ValueKind != JsonValueKind.Object || !holder.TryGetProperty("customFields", out var custom) || custom.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var p in custom.EnumerateObject())
            {
                var id = p.Value.ValueKind == JsonValueKind.Object ? JiraJson.String(p.Value, "id") : null;
                if (id is not null && result.All(r => r.Id != id))
                {
                    var hasValue = p.Value.TryGetProperty("value", out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                    result.Add(new JiraFieldDto(id, p.Name, hasValue));
                }
            }
        }

        return result;
    }

    /// <summary>Plain text of a JSON value: strings as-is; ADF/objects by concatenating their "text" nodes.</summary>
    internal static string TextOf(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString() ?? "";
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return value.ToString();
            case JsonValueKind.Object or JsonValueKind.Array:
                var sb = new StringBuilder();
                AppendAdf(value, sb);
                return sb.ToString().Trim();
            default:
                return "";
        }
    }

    private static void AppendAdf(JsonElement node, StringBuilder sb)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
            {
                AppendAdf(child, sb);
            }

            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var type = JiraJson.String(node, "type");
        if (type == "listItem")
        {
            sb.Append("\n- ");
        }
        else if (type is "paragraph" or "heading" && sb.Length > 0 && sb[^1] != ' ')
        {
            sb.Append('\n');
        }

        var hasAdfField = false;
        if (JiraJson.String(node, "text") is { } text)
        {
            sb.Append(text);
            hasAdfField = true;
        }

        if (node.TryGetProperty("content", out var content))
        {
            AppendAdf(content, sb);
            hasAdfField = true;
        }

        if (!hasAdfField)
        {
            if (JiraJson.String(node, "markdown") is { } markdown)
            {
                sb.Append(markdown);
            }
            else if (JiraJson.String(node, "value") is { } val)
            {
                sb.Append(val);
            }
            else if (JiraJson.String(node, "plain") is { } plain)
            {
                sb.Append(plain);
            }
            else if (JiraJson.String(node, "rendered") is { } rendered)
            {
                sb.Append(rendered);
            }
            else if (JiraJson.String(node, "raw") is { } raw)
            {
                sb.Append(raw);
            }
            else if (node.TryGetProperty("adf", out var adf))
            {
                AppendAdf(adf, sb);
            }
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*$")]
    private static partial Regex MarkdownHeadingRegex();

    [GeneratedRegex(@"^\*\*(.+?)\*\*\s*:?\s*(.*)$")]
    private static partial Regex BoldHeadingRegex();

    [GeneratedRegex(@"^([\p{L}][\p{L}\p{M} ]{0,40}):\s*(.*)$")]
    private static partial Regex LabelHeadingRegex();

    [GeneratedRegex(@"^\s*(?:[-*+•]|\d{1,3}[.)]|[a-zA-Z][.)])\s+(.*)$")]
    private static partial Regex ListItemRegex();

    [GeneratedRegex(@"^\[[ xX]\]\s*")]
    private static partial Regex CheckboxRegex();
}
