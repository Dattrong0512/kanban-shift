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

                var fields = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("fields", out var f) ? f : item;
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
