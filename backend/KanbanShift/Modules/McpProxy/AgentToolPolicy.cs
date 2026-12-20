using System.Text.Json;

namespace KanbanShift.Modules.McpProxy;

/// <summary>One argument an agent may pass, with an optional rewrite (clamp, forced value).</summary>
internal sealed record AllowedArgument(string Name, string SchemaJson, Func<JsonElement, JsonElement?>? Rewrite = null);

internal sealed record AllowedTool(string Name, string Description, IReadOnlyList<AllowedArgument> Arguments, IReadOnlyList<string> Required,
    IReadOnlyDictionary<string, JsonElement>? Defaults = null);

/// <summary>
/// D14 allowlist for the Agent MCP Proxy: read-only Atlassian tools by name, <c>executeRead</c> by operation name,
/// unknown arguments dropped, views forced to compact/evidence and page sizes clamped. Everything else — including
/// <c>discover</c>, <c>executeWrite</c>, <c>executeDestructive</c>, <c>search</c> and any tool Atlassian adds later — is blocked.
/// </summary>
internal static class AgentToolPolicy
{
    public static readonly IReadOnlySet<string> AllowedReadOperations = new HashSet<string>(StringComparer.Ordinal)
    {
        "listJiraIssueChangelogs",
    };

    public static readonly IReadOnlySet<string> NeverExposed = new HashSet<string>(StringComparer.Ordinal)
    {
        "discover",
        "executeWrite",
        "executeDestructive",
        "search",
    };

    private const string StringSchema = """{"type":"string"}""";
    private const string StringArraySchema = """{"type":"array","items":{"type":"string"}}""";

    private static readonly AllowedArgument IssueKey = new("issueIdOrKey", """{"type":"string","description":"Issue key, e.g. PROJ-123"}""");
    private static readonly AllowedArgument Fields = new("fields", StringArraySchema);
    private static readonly AllowedArgument ContentFormat = new("responseContentFormat", """{"type":"string","enum":["markdown","html"]}""");

    public static readonly IReadOnlyList<AllowedTool> Tools =
    [
        new("getJiraIssue",
            "Read one Jira issue (compact or evidence view).",
            [IssueKey, Fields, new("view", """{"type":"string","enum":["compact","evidence"]}""", ForceView("evidence")), ContentFormat],
            ["issueIdOrKey"],
            Defaults(("view", "evidence"))),
        new("searchJiraIssuesUsingJql",
            "Search Jira issues with JQL (at most 50 per page).",
            [
                new("jql", StringSchema),
                new("maxResults", """{"type":"integer","minimum":1,"maximum":50}""", Clamp(1, 50)),
                new("nextPageToken", StringSchema),
                Fields,
                new("view", """{"type":"string","enum":["compact"]}""", ForceView("compact", allowEvidence: false)),
                ContentFormat,
            ],
            ["jql"],
            Defaults(("view", "compact"), ("maxResults", 20))),
        new("listJiraIssueComments",
            "List comments of a Jira issue (at most 50 per page).",
            [
                IssueKey,
                new("startAt", """{"type":"integer","minimum":0}""", Clamp(0, 100_000)),
                new("maxResults", """{"type":"integer","minimum":1,"maximum":50}""", Clamp(1, 50)),
                new("orderBy", StringSchema),
                ContentFormat,
            ],
            ["issueIdOrKey"],
            Defaults(("maxResults", 20))),
        new("searchConfluence",
            "Search Confluence pages with CQL (at most 25 per page).",
            [new("cql", StringSchema), new("limit", """{"type":"integer","minimum":1,"maximum":25}""", Clamp(1, 25)), new("cursor", StringSchema)],
            ["cql"],
            Defaults(("limit", 10))),
        new("getConfluenceContent",
            "Read one Confluence page as markdown.",
            [new("contentId", StringSchema), new("content_format", """{"type":"string","enum":["markdown"]}""", _ => JsonSerializer.SerializeToElement("markdown"))],
            ["contentId"],
            Defaults(("content_format", "markdown"))),
        new("getAccessibleAtlassianResources",
            "List the Atlassian sites this connection can read.",
            [],
            []),
        new("executeRead",
            "Run an allowed read-only Jira operation. Allowed names: " + string.Join(", ", AllowedReadOperations) + ".",
            [
                new("name", """{"type":"string","enum":["listJiraIssueChangelogs"]}"""),
                new("inputs", """{"type":"object"}"""),
            ],
            ["name"]),
    ];

    public static AllowedTool? Find(string name) => Tools.FirstOrDefault(t => t.Name == name);

    /// <summary>The arguments forwarded upstream, or an error message when the call is not allowed.</summary>
    public static (Dictionary<string, JsonElement>? Arguments, string? Error) Apply(AllowedTool tool, IReadOnlyDictionary<string, JsonElement>? input)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var arg in tool.Arguments)
        {
            if (input is null || !input.TryGetValue(arg.Name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            if (arg.Rewrite is not null)
            {
                var rewritten = arg.Rewrite(value);
                if (rewritten is null)
                {
                    continue;
                }

                value = rewritten.Value;
            }

            result[arg.Name] = value;
        }

        if (tool.Defaults is not null)
        {
            foreach (var (k, v) in tool.Defaults)
            {
                result.TryAdd(k, v);
            }
        }

        foreach (var required in tool.Required)
        {
            if (!result.ContainsKey(required))
            {
                return (null, $"Missing required argument '{required}'.");
            }
        }

        if (tool.Name == "executeRead")
        {
            var operation = result["name"].ValueKind == JsonValueKind.String ? result["name"].GetString() : null;
            if (operation is null || !AllowedReadOperations.Contains(operation))
            {
                return (null, $"Operation '{operation}' is not allowed for agents.");
            }

            if (result.TryGetValue("inputs", out var inputs) && inputs.ValueKind != JsonValueKind.Object)
            {
                return (null, "'inputs' must be an object.");
            }
        }

        return (result, null);
    }

    public static string InputSchema(AllowedTool tool)
    {
        var props = string.Join(",", tool.Arguments.Select(a => $"{JsonSerializer.Serialize(a.Name)}:{a.SchemaJson}"));
        var required = JsonSerializer.Serialize(tool.Required);
        return $$"""{"type":"object","properties":{{{props}}},"required":{{required}},"additionalProperties":false}""";
    }

    private static Func<JsonElement, JsonElement?> ForceView(string fallback, bool allowEvidence = true) => value =>
    {
        var view = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var ok = view == "compact" || (allowEvidence && view == "evidence");
        return JsonSerializer.SerializeToElement(ok ? view : fallback);
    };

    private static Func<JsonElement, JsonElement?> Clamp(int min, int max) => value =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n)
            ? JsonSerializer.SerializeToElement((int)Math.Clamp(n, min, max))
            : null;

    private static Dictionary<string, JsonElement> Defaults(params (string Key, object Value)[] values) =>
        values.ToDictionary(v => v.Key, v => JsonSerializer.SerializeToElement(v.Value), StringComparer.Ordinal);
}
