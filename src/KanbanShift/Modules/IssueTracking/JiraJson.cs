using System.Text.Json;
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
        var issues = new List<JiraIssueSummary>();
        if (FindArray(root, "issues") is { } items)
        {
            foreach (var item in items.EnumerateArray())
            {
                var key = String(item, "key");
                if (key is null)
                {
                    continue;
                }

                var fields = Fields(item);
                issues.Add(new JiraIssueSummary(
                    key,
                    String(fields, "summary") ?? "",
                    Named(fields, "status"),
                    Named(fields, "issuetype"),
                    Named(fields, "priority"),
                    String(fields, "updated")));
            }
        }

        var holder = root.ValueKind == JsonValueKind.Object ? root : default;
        var next = holder.ValueKind == JsonValueKind.Object ? String(holder, "nextPageToken") : null;
        var isLast = holder.ValueKind != JsonValueKind.Object
                     || !holder.TryGetProperty("isLast", out var last)
                     || last.ValueKind != JsonValueKind.False
                     || next is null;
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

    public static JiraCommentPage ParseComments(JsonElement root, int startAt)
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
                var body = c.TryGetProperty("body", out var b) ? AcceptanceCriteriaParser.TextOf(b) : "";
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

    private static JiraLinkDto? Linked(JsonElement issue, string relation)
    {
        var key = String(issue, "key");
        if (key is null)
        {
            return null;
        }

        var f = Fields(issue);
        return new JiraLinkDto(key, String(f, "summary"), Named(f, "status"), relation);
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

    public static JsonElement Fields(JsonElement issue) =>
        issue.ValueKind == JsonValueKind.Object && issue.TryGetProperty("fields", out var f) ? f : issue;

    public static string? String(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static JsonElement? FindArray(JsonElement root, params string[] names)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind != JsonValueKind.Object)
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
            if (p.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in names)
                {
                    if (p.Value.TryGetProperty(name, out var nested) && nested.ValueKind == JsonValueKind.Array)
                    {
                        return nested;
                    }
                }
            }
        }

        return null;
    }
}
