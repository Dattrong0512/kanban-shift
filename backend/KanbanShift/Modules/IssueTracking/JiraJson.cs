using System.Text.Json;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.IssueTracking.Contracts;

namespace KanbanShift.Modules.IssueTracking;

/// <summary>Defensive readers for Atlassian MCP payloads: absent fields mean empty (PoC #10), shapes may be nested one level.</summary>
internal static class JiraJson
{
    public static IReadOnlyList<JiraSiteDto> ParseSites(JsonElement root)
    {
        var array = FindArray(root, "resources", "sites", "items");
        var sites = new List<JiraSiteDto>();
        if (array is not { } items)
        {
            return sites;
        }

        foreach (var item in items.EnumerateArray())
        {
            var id = String(item, "id") ?? String(item, "cloudId");
            var url = String(item, "url");
            if (id is null || url is null || sites.Any(s => s.CloudId == id))
            {
                continue;
            }

            sites.Add(new JiraSiteDto(id, String(item, "name") ?? url, url.TrimEnd('/')));
        }

        return sites;
    }

    public static IReadOnlyList<JiraProjectDto> ParseVisibleProjects(JsonElement root)
    {
        var array = FindArray(root, "values", "projects", "items", "result", "data");
        if (array is not { } items)
        {
            return [];
        }

        var projects = new List<JiraProjectDto>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var key = String(item, "key")?.Trim().ToUpperInvariant();
            if (!JiraBoardSource.IsValidProjectKey(key) || !seen.Add(key!))
            {
                continue;
            }

            var name = String(item, "name")?.Trim();
            projects.Add(new JiraProjectDto(key!, string.IsNullOrEmpty(name) ? key! : name));
        }

        projects.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.Ordinal));
        return projects;
    }

    public static JiraSearchPage ParseSearchPage(JsonElement root)
    {
        var holder = UnwrapContainer(root);
        var issues = new List<JiraIssueSummary>();
        var found = FindArray(holder, "issues", "results", "values", "items")
                    ?? FindArray(root, "issues", "results", "values", "items");
        if (found is { } items)
        {
            foreach (var item in items.EnumerateArray())
            {
                var issue = UnwrapIssue(item);
                var fields = Fields(issue);
                var key = String(issue, "key") ?? String(item, "key") ?? String(fields, "key");
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                issues.Add(new JiraIssueSummary(
                    key,
                    Summary(issue, fields),
                    Named(fields, "status") ?? Named(issue, "status"),
                    Named(fields, "issuetype") ?? Named(fields, "issueType") ?? Named(issue, "issuetype") ?? Named(issue, "issueType"),
                    Named(fields, "priority") ?? Named(issue, "priority"),
                    String(fields, "updated") ?? String(issue, "updated")));
            }
        }

        var next = holder.ValueKind == JsonValueKind.Object ? String(holder, "nextPageToken") : null;
        if (next is null && root.ValueKind == JsonValueKind.Object)
        {
            next = String(root, "nextPageToken");
        }

        JsonElement last = default;
        var hasLastFlag = holder.ValueKind == JsonValueKind.Object && holder.TryGetProperty("isLast", out last);
        if (!hasLastFlag && root.ValueKind == JsonValueKind.Object)
        {
            hasLastFlag = root.TryGetProperty("isLast", out last);
        }

        var isLast = !hasLastFlag || last.ValueKind != JsonValueKind.False || next is null;
        return new JiraSearchPage(issues, isLast ? null : next, isLast);
    }

    /// <summary>Parent, sub-tasks and issue links of an issue's fields; absent arrays mean none (PoC #10).</summary>
    public static IReadOnlyList<JiraLinkDto> ParseLinks(JsonElement fields)
    {
        var links = new List<JiraLinkDto>();
        if (fields.ValueKind != JsonValueKind.Object)
        {
            return links;
        }

        if (fields.TryGetProperty("parent", out var parent) && Linked(parent, "parent") is { } p)
        {
            links.Add(p);
        }

        if (fields.TryGetProperty("subtasks", out var subtasks) && subtasks.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in subtasks.EnumerateArray())
            {
                if (Linked(s, "subtask") is { } link)
                {
                    links.Add(link);
                }
            }
        }

        if (fields.TryGetProperty("issuelinks", out var issueLinks) && issueLinks.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in issueLinks.EnumerateArray())
            {
                var type = l.ValueKind == JsonValueKind.Object && l.TryGetProperty("type", out var t) ? t : default;
                if (l.ValueKind == JsonValueKind.Object && l.TryGetProperty("outwardIssue", out var outward)
                    && Linked(outward, String(type, "outward") ?? String(type, "name") ?? "relates to") is { } o)
                {
                    links.Add(o);
                }

                if (l.ValueKind == JsonValueKind.Object && l.TryGetProperty("inwardIssue", out var inward)
                    && Linked(inward, String(type, "inward") ?? String(type, "name") ?? "relates to") is { } i)
                {
                    links.Add(i);
                }
            }
        }

        return links;
    }

    public static int CommentTotal(JsonElement fields) =>
        fields.ValueKind == JsonValueKind.Object
        && fields.TryGetProperty("comment", out var c)
        && c.ValueKind == JsonValueKind.Object
        && c.TryGetProperty("total", out var t)
        && t.TryGetInt32(out var n)
            ? n
            : 0;

    public static JiraCommentPage ParseComments(JsonElement root, int startAt, bool formatForDisplay = false)
    {
        var comments = new List<JiraCommentDto>();
        if (FindArray(root, "comments", "values") is { } items)
        {
            foreach (var c in items.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object || !c.TryGetProperty("id", out var idElement))
                {
                    continue;
                }

                var id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString()! : idElement.ToString();
                var body = c.TryGetProperty("body", out var b)
                    ? formatForDisplay ? AcceptanceCriteriaParser.CommentMarkdownOf(b) : AcceptanceCriteriaParser.TextOf(b)
                    : "";
                var author = c.TryGetProperty("author", out var a) ? String(a, "displayName") ?? Named(c, "author") : null;
                comments.Add(new JiraCommentDto(id, author, body, String(c, "created"), String(a, "accountId")));
            }
        }

        var obj = root.ValueKind == JsonValueKind.Object ? root : default;
        var total = obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("total", out var tt) && tt.TryGetInt32(out var tn) ? tn : comments.Count;
        var isLast = obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("isLast", out var last)
            ? startAt + comments.Count >= total
            : last.ValueKind != JsonValueKind.False;
        return new JiraCommentPage(comments, startAt, total, isLast);
    }

    private static JiraLinkDto? Linked(JsonElement rawIssue, string relation)
    {
        var issue = UnwrapIssue(rawIssue);
        var key = String(issue, "key") ?? String(rawIssue, "key");
        if (key is null)
        {
            return null;
        }

        var f = Fields(issue);
        var summary = Summary(issue, f);
        var rawUrl = String(issue, "browseUrl") ?? String(f, "browseUrl") ?? String(issue, "url");
        return new JiraLinkDto(
            key,
            summary.Length > 0 ? summary : null,
            Named(f, "status") ?? Named(issue, "status"),
            relation,
            Url: JiraSafeUrl.Sanitize(rawUrl));
    }

    /// <summary>A string property, or the "name"/"value" of an object property.</summary>
    public static string? Named(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(property, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Object => String(v, "name") ?? String(v, "value"),
            _ => null,
        };
    }

    /// <summary>
    /// Unwraps common Atlassian MCP envelope wrappers (<c>issue</c>, <c>evidence</c>, <c>data</c>, <c>result</c>, <c>payload</c>, <c>item</c>, <c>value</c>)
    /// until an issue-shaped object is reached.
    /// </summary>
    public static JsonElement UnwrapIssue(JsonElement raw)
    {
        var current = TryParseJsonObjectString(raw);
        for (var depth = 0; depth < 6 && current.ValueKind == JsonValueKind.Object; depth++)
        {
            if (HasIssueShape(current))
            {
                return current;
            }

            if (TryGetWrappedObject(current, "issue", out var issue))
            {
                current = issue;
                continue;
            }

            if (TryGetWrappedObject(current, "evidence", out var evidence))
            {
                current = evidence;
                continue;
            }

            if (TryGetWrappedObject(current, "data", out var data))
            {
                current = data;
                continue;
            }

            if (TryGetWrappedObject(current, "result", out var result))
            {
                current = result;
                continue;
            }

            if (TryGetWrappedObject(current, "payload", out var payload))
            {
                current = payload;
                continue;
            }

            if (TryGetWrappedObject(current, "item", out var item))
            {
                current = item;
                continue;
            }

            if (TryGetWrappedObject(current, "value", out var value))
            {
                current = value;
                continue;
            }

            if (TryExtractTextBlockJson(current, out var fromContent))
            {
                current = fromContent;
                continue;
            }

            break;
        }

        return current;
    }

    public static JsonElement Fields(JsonElement raw)
    {
        var issue = UnwrapIssue(raw);
        return issue.ValueKind == JsonValueKind.Object
               && TryGetPropertyInsensitive(issue, "fields", out var f)
               && f.ValueKind == JsonValueKind.Object
            ? f
            : issue;
    }

    public static string Summary(JsonElement issue, JsonElement fields) =>
        FirstNonBlank(
            Text(fields, "summary"),
            Text(issue, "summary"),
            Text(fields, "title"),
            Text(issue, "title")) ?? "";

    public static string Description(JsonElement issue, JsonElement fields) =>
        FirstNonBlank(
            Text(fields, "description"),
            Text(issue, "description"),
            RenderedFieldText(issue, "description")) ?? "";

    public static string? Text(JsonElement obj, string property)
    {
        if (obj.ValueKind != JsonValueKind.Object || !TryGetPropertyInsensitive(obj, property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return HtmlToMarkdown.Convert(value.GetString()!);
        }

        if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            var text = AcceptanceCriteriaParser.TextOf(value);
            return text.Length > 0 ? text : null;
        }

        return null;
    }

    public static string? String(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && TryGetPropertyInsensitive(obj, property, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static JsonElement UnwrapContainer(JsonElement root)
    {
        var current = TryParseJsonObjectString(root);
        for (var depth = 0; depth < 3 && current.ValueKind == JsonValueKind.Object; depth++)
        {
            if (HasAnyProperty(current, "issues", "results", "values", "items", "nextPageToken", "isLast"))
            {
                return current;
            }

            if (TryGetWrappedObject(current, "data", out var data))
            {
                current = data;
                continue;
            }

            if (TryGetWrappedObject(current, "result", out var result))
            {
                current = result;
                continue;
            }

            break;
        }

        return current;
    }

    private static bool HasIssueShape(JsonElement obj) =>
        obj.ValueKind == JsonValueKind.Object
        && ((TryGetPropertyInsensitive(obj, "fields", out var f) && f.ValueKind == JsonValueKind.Object && HasAnyChildProperty(f))
            || HasNonEmptyProperty(obj, "summary")
            || HasNonEmptyProperty(obj, "title")
            || HasNonEmptyProperty(obj, "description"));

    private static bool HasAnyChildProperty(JsonElement obj)
    {
        foreach (var _ in obj.EnumerateObject())
        {
            return true;
        }

        return false;
    }

    private static bool HasNonEmptyProperty(JsonElement obj, string property)
    {
        if (!TryGetPropertyInsensitive(obj, property, out var value))
        {
            return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
            JsonValueKind.Object or JsonValueKind.Array => true,
            _ => false,
        };
    }

    private static bool TryGetPropertyInsensitive(JsonElement obj, string property, out JsonElement value)
    {
        if (obj.TryGetProperty(property, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, property, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? RenderedFieldText(JsonElement issue, string property)
    {
        if (issue.ValueKind == JsonValueKind.Object
            && TryGetPropertyInsensitive(issue, "renderedFields", out var rendered)
            && rendered.ValueKind == JsonValueKind.Object)
        {
            return Text(rendered, property);
        }

        return null;
    }

    private static bool TryExtractTextBlockJson(JsonElement obj, out JsonElement nested)
    {
        if (obj.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object && block.TryGetProperty("text", out var text))
                {
                    var parsed = TryParseJsonObjectString(text);
                    if (parsed.ValueKind == JsonValueKind.Object)
                    {
                        nested = parsed;
                        return true;
                    }
                }
            }
        }

        nested = default;
        return false;
    }

    private static bool HasAnyProperty(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out _))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetWrappedObject(JsonElement obj, string property, out JsonElement nested)
    {
        if (TryGetPropertyInsensitive(obj, property, out var candidate))
        {
            var resolved = TryParseJsonObjectString(candidate);
            if (resolved.ValueKind == JsonValueKind.Object)
            {
                nested = resolved;
                return true;
            }
        }

        nested = default;
        return false;
    }

    private static JsonElement TryParseJsonObjectString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return value;
        }

        var text = value.GetString()?.Trim();
        if (string.IsNullOrEmpty(text) || text[0] != '{')
        {
            return value;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : value;
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static string? FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static JsonElement? FindArray(JsonElement root, params string[] names) =>
        FindArray(root, names, depth: 0);

    private static JsonElement? FindArray(JsonElement root, string[] names, int depth)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind != JsonValueKind.Object || depth > 2)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            {
                return v;
            }
        }

        foreach (var p in root.EnumerateObject())
        {
            if (p.Value.ValueKind == JsonValueKind.Object && FindArray(p.Value, names, depth + 1) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
