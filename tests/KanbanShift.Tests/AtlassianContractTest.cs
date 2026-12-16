using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.McpProxy;
using KanbanShift.Modules.McpProxy.Contracts;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace KanbanShift.Tests;

/// <summary>
/// R15 contract tests: verify our MCP Proxy allowlist and JiraGateway tool usage against the checked-in
/// Atlassian MCP snapshot (<c>docs/poc/atlassian-mcp/tools.json</c>), and optionally diff against live Atlassian MCP.
/// </summary>
public sealed class AtlassianContractTest
{
    private sealed record ToolSnapshot(
        string Name,
        bool? ReadOnlyHint,
        bool? DestructiveHint,
        JsonElement InputSchema);

    private sealed record ContractDiffResult(
        IReadOnlyList<string> AddedTools,
        IReadOnlyList<string> RemovedTools,
        IReadOnlyList<string> AnnotationChanges,
        IReadOnlyList<string> SchemaChanges)
    {
        public bool HasDrift => AddedTools.Count > 0 || RemovedTools.Count > 0 || AnnotationChanges.Count > 0 || SchemaChanges.Count > 0;

        public string FormatReport()
        {
            var sb = new StringBuilder();
            if (AddedTools.Count > 0)
            {
                sb.AppendLine("Added server tools (blocked by default until explicitly allowlisted):");
                foreach (var item in AddedTools)
                {
                    sb.Append("  + ").AppendLine(item);
                }
            }

            if (RemovedTools.Count > 0)
            {
                sb.AppendLine("Removed server tools:");
                foreach (var item in RemovedTools)
                {
                    sb.Append("  - ").AppendLine(item);
                }
            }

            if (AnnotationChanges.Count > 0)
            {
                sb.AppendLine("Safety annotation changes on used tools:");
                foreach (var item in AnnotationChanges)
                {
                    sb.Append("  ! ").AppendLine(item);
                }
            }

            if (SchemaChanges.Count > 0)
            {
                sb.AppendLine("Input schema changes on used tools:");
                foreach (var item in SchemaChanges)
                {
                    sb.Append("  ~ ").AppendLine(item);
                }
            }

            return sb.ToString().TrimEnd();
        }
    }

    private static string SnapshotPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "kanban-shift.slnx")))
        {
            dir = dir.Parent;
        }

        var root = dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        return Path.Combine(root, "docs", "poc", "atlassian-mcp", "tools.json");
    }

    private static Dictionary<string, ToolSnapshot> LoadSnapshot()
    {
        var path = SnapshotPath();
        Assert.True(File.Exists(path), $"Missing Atlassian MCP snapshot at {path}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var tools = new Dictionary<string, ToolSnapshot>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.GetProperty("tools").EnumerateArray())
        {
            var name = item.GetProperty("name").GetString()!;
            bool? readOnly = item.TryGetProperty("readOnlyHint", out var ro) && ro.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? ro.GetBoolean()
                : null;
            bool? destructive = item.TryGetProperty("destructiveHint", out var d) && d.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? d.GetBoolean()
                : null;
            var schema = item.GetProperty("inputSchema").Clone();
            tools[name] = new ToolSnapshot(name, readOnly, destructive, schema);
        }

        return tools;
    }

    private static ContractDiffResult CompareSnapshots(
        IReadOnlyDictionary<string, ToolSnapshot> expected,
        IReadOnlyDictionary<string, ToolSnapshot> actual,
        IReadOnlySet<string> usedTools)
    {
        var added = actual.Keys
            .Where(name => !expected.ContainsKey(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        var removed = expected.Keys
            .Where(name => !actual.ContainsKey(name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => usedTools.Contains(name) ? $"{name} (USED by KanbanShift)" : name)
            .ToList();
        var annotations = new List<string>();
        var schemas = new List<string>();

        foreach (var toolName in usedTools.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!expected.TryGetValue(toolName, out var snap) || !actual.TryGetValue(toolName, out var live))
            {
                continue;
            }

            if (snap.ReadOnlyHint != live.ReadOnlyHint)
            {
                annotations.Add($"{toolName}.readOnlyHint: snapshot={snap.ReadOnlyHint}, live={live.ReadOnlyHint}");
            }

            if (snap.DestructiveHint != live.DestructiveHint)
            {
                annotations.Add($"{toolName}.destructiveHint: snapshot={snap.DestructiveHint}, live={live.DestructiveHint}");
            }

            DiffSchema($"{toolName}.inputSchema", snap.InputSchema, live.InputSchema, schemas);
        }

        return new ContractDiffResult(added, removed, annotations, schemas);
    }

    private static void DiffSchema(string path, JsonElement expected, JsonElement actual, List<string> diffs)
    {
        if (expected.ValueKind != actual.ValueKind)
        {
            diffs.Add($"{path}: kind changed from {expected.ValueKind} to {actual.ValueKind}");
            return;
        }

        if (expected.ValueKind == JsonValueKind.Object)
        {
            var expectedProps = expected.EnumerateObject()
                .Where(p => p.Name is not ("description" or "title" or "$schema"))
                .ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            var actualProps = actual.EnumerateObject()
                .Where(p => p.Name is not ("description" or "title" or "$schema"))
                .ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

            foreach (var key in expectedProps.Keys.Union(actualProps.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
            {
                var inExpected = expectedProps.TryGetValue(key, out var eVal);
                var inActual = actualProps.TryGetValue(key, out var aVal);
                if (inExpected && !inActual)
                {
                    diffs.Add($"{path}.{key}: removed (was {Compact(eVal)})");
                }
                else if (!inExpected && inActual)
                {
                    diffs.Add($"{path}.{key}: added ({Compact(aVal)})");
                }
                else
                {
                    DiffSchema($"{path}.{key}", eVal, aVal, diffs);
                }
            }

            return;
        }

        if (expected.ValueKind == JsonValueKind.Array)
        {
            var eItems = expected.EnumerateArray().Select(Compact).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var aItems = actual.EnumerateArray().Select(Compact).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (!eItems.SequenceEqual(aItems, StringComparer.Ordinal))
            {
                diffs.Add($"{path}: snapshot=[{string.Join(", ", eItems)}], live=[{string.Join(", ", aItems)}]");
            }

            return;
        }

        if (!string.Equals(expected.GetRawText(), actual.GetRawText(), StringComparison.Ordinal))
        {
            diffs.Add($"{path}: snapshot={expected.GetRawText()}, live={actual.GetRawText()}");
        }
    }

    private static string Compact(JsonElement element)
    {
        var raw = element.GetRawText();
        return raw.Length <= 120 ? raw : raw[..120] + "...";
    }

    [Fact]
    public void Proxy_allowlist_matches_snapshot_schemas_and_never_exposes_mutations()
    {
        var snapshot = LoadSnapshot();
        Assert.NotEmpty(snapshot);

        // Every write or destructive tool in Atlassian's catalog is never in either allowlist and stays in NeverExposed.
        foreach (var tool in snapshot.Values)
        {
            if (tool.ReadOnlyHint != true || tool.DestructiveHint == true)
            {
                Assert.Null(AgentToolPolicy.Find(tool.Name));
                Assert.DoesNotContain(tool.Name, JiraGateway.AllowedTools);
                Assert.Contains(tool.Name, AgentToolPolicy.NeverExposed);
            }
        }

        // Proxy and Gateway agree on allowed executeRead operations.
        Assert.True(AgentToolPolicy.AllowedReadOperations.SetEquals(JiraGateway.AllowedReadOperations));

        foreach (var allowed in AgentToolPolicy.Tools)
        {
            Assert.True(snapshot.TryGetValue(allowed.Name, out var snap), $"Proxy tool '{allowed.Name}' missing from tools.json.");
            Assert.True(snap.ReadOnlyHint == true, $"Proxy tool '{allowed.Name}' must have readOnlyHint=true in snapshot.");
            Assert.NotEqual(true, snap.DestructiveHint);
            Assert.Contains(allowed.Name, JiraGateway.AllowedTools);
            Assert.DoesNotContain(allowed.Name, AgentToolPolicy.NeverExposed);

            var snapProperties = snap.InputSchema.GetProperty("properties");
            var snapRequired = snap.InputSchema.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array
                ? reqEl.EnumerateArray().Select(r => r.GetString()!).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            // Every required server property (except cloudId, injected by JiraConnectionService) must be required or defaulted by Proxy.
            foreach (var req in snapRequired)
            {
                if (req == "cloudId")
                {
                    continue;
                }

                var provided = allowed.Required.Contains(req, StringComparer.Ordinal)
                               || (allowed.Defaults?.ContainsKey(req) == true);
                Assert.True(provided, $"Proxy tool '{allowed.Name}' misses required snapshot property '{req}'.");
            }

            // Every Proxy argument must exist in snapshot properties, and any enum subset must be valid in the snapshot.
            foreach (var arg in allowed.Arguments)
            {
                Assert.True(snapProperties.TryGetProperty(arg.Name, out var snapProp),
                    $"Proxy argument '{allowed.Name}.{arg.Name}' does not exist in tools.json.");

                using var argSchema = JsonDocument.Parse(arg.SchemaJson);
                if (argSchema.RootElement.TryGetProperty("enum", out var proxyEnum)
                    && snapProp.TryGetProperty("enum", out var snapEnum))
                {
                    var validValues = snapEnum.EnumerateArray().Select(v => v.GetString()!).ToHashSet(StringComparer.Ordinal);
                    foreach (var value in proxyEnum.EnumerateArray())
                    {
                        Assert.Contains(value.GetString()!, validValues);
                    }
                }
            }
        }
    }

    [Fact]
    public void Gateway_allowlist_and_direct_tool_usage_match_snapshot()
    {
        var snapshot = LoadSnapshot();

        foreach (var toolName in JiraGateway.AllowedTools)
        {
            Assert.True(snapshot.TryGetValue(toolName, out var snap), $"Gateway tool '{toolName}' missing from tools.json.");
            Assert.True(snap.ReadOnlyHint == true, $"Gateway tool '{toolName}' must have readOnlyHint=true in snapshot.");
            Assert.NotEqual(true, snap.DestructiveHint);
        }

        // Direct tool calls made by JiraConnectionService (sync/import/refresh/watcher/test).
        var directCalls = new (string Tool, string[] Arguments)[]
        {
            ("getAccessibleAtlassianResources", []),
            ("atlassianUserInfo", []),
            ("searchJiraIssuesUsingJql", ["cloudId", "jql", "maxResults", "fields", "nextPageToken"]),
            ("getJiraIssue", ["cloudId", "issueIdOrKey", "view"]),
            ("listJiraIssueComments", ["cloudId", "issueIdOrKey", "startAt", "maxResults"]),
            ("executeRead", ["cloudId", "name", "inputs"]),
        };

        foreach (var (tool, args) in directCalls)
        {
            Assert.Contains(tool, JiraGateway.AllowedTools);
            var snap = snapshot[tool];
            var properties = snap.InputSchema.GetProperty("properties");
            foreach (var arg in args)
            {
                Assert.True(properties.TryGetProperty(arg, out _), $"Direct call argument '{tool}.{arg}' missing from tools.json.");
            }

            if (snap.InputSchema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var req in required.EnumerateArray())
                {
                    Assert.Contains(req.GetString()!, args);
                }
            }
        }
    }

    [Fact]
    public async Task Unknown_non_allowlisted_and_mutation_tools_are_blocked_by_proxy_and_gateway()
    {
        var snapshot = LoadSnapshot();
        var proxyAllowedNames = AgentToolPolicy.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var blockedSnapshotTools = snapshot.Keys.Where(name => !proxyAllowedNames.Contains(name)).ToList();
        Assert.NotEmpty(blockedSnapshotTools);

        var unknownFutureTools = new[]
        {
            "createJiraIssue",
            "deleteJiraIssue",
            "transitionJiraIssue",
            "addCommentToJiraIssue",
            "futureAtlassianBetaTool",
            "executeAdmin",
        };

        await using var ctx = await IssueTrackingTests.SetupAsync();
        await ctx.ConnectAsync();
        var proxy = ctx.F.App.Services.GetRequiredService<IAgentMcpProxy>();
        var access = proxy.Grant("contract-session", "p-contract", null);
        await using var client = await McpProxyTests.ConnectAgentAsync(ctx, access);

        var advertised = (await client.ListToolsAsync()).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        ctx.Fake.Calls.Clear();

        foreach (var blocked in blockedSnapshotTools.Concat(unknownFutureTools))
        {
            Assert.DoesNotContain(blocked, advertised);
            var proxyResult = await client.CallToolAsync(blocked, new Dictionary<string, object?>());
            Assert.True(proxyResult.IsError, $"MCP Proxy must reject tool '{blocked}'.");
        }

        // Unapproved executeRead operation must be rejected by both Proxy and Gateway.
        var badProxyOp = await client.CallToolAsync("executeRead", new Dictionary<string, object?>
        {
            ["name"] = "unapprovedReadOperation",
        });
        Assert.True(badProxyOp.IsError);
        Assert.Empty(ctx.Fake.Calls);

        var gateway = ctx.F.App.Services.GetRequiredService<JiraGateway>();
        var auth = new JiraAuth("contract-test", JiraAuthKind.ApiToken, FakeAtlassianMcp.Email);
        foreach (var blocked in blockedSnapshotTools.Concat(unknownFutureTools).Where(name => !JiraGateway.AllowedTools.Contains(name)))
        {
            var ex = await Assert.ThrowsAsync<JiraException>(() =>
                gateway.CallAsync(auth, blocked, new Dictionary<string, object?>(), CancellationToken.None));
            Assert.Equal("read_only", ex.Code);
            Assert.Equal(403, ex.StatusCode);
        }

        var badGatewayOp = await Assert.ThrowsAsync<JiraException>(() =>
            gateway.CallAsync(auth, "executeRead", new Dictionary<string, object?>
            {
                ["name"] = "transitionJiraIssue",
            }, CancellationToken.None));
        Assert.Equal("read_only", badGatewayOp.Code);
        Assert.Equal(403, badGatewayOp.StatusCode);
        Assert.Empty(ctx.Fake.Calls);
    }

    [Fact]
    public void Contract_diff_reports_added_removed_and_schema_drift_clearly()
    {
        var snapshot = LoadSnapshot();
        var identical = CompareSnapshots(snapshot, snapshot, JiraGateway.AllowedTools);
        Assert.False(identical.HasDrift);

        // Prose-only description change does not trigger false drift.
        var mutated = new Dictionary<string, ToolSnapshot>(snapshot, StringComparer.Ordinal);
        var getIssue = snapshot["getJiraIssue"];
        mutated["getJiraIssue"] = getIssue with
        {
            InputSchema = JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "cloudId": { "type": "string" },
                    "issueIdOrKey": { "type": "string" },
                    "view": { "type": "string", "enum": ["compact", "full"] }
                  },
                  "required": ["cloudId", "issueIdOrKey", "newMandatoryParam"],
                  "additionalProperties": false
                }
                """),
        };
        mutated["executeRead"] = snapshot["executeRead"] with
        {
            ReadOnlyHint = false,
            DestructiveHint = true,
        };
        mutated.Remove("searchConfluence");
        mutated["brandNewAtlassianTool"] = new ToolSnapshot("brandNewAtlassianTool", true, false, JsonElement.Parse("""{"type":"object"}"""));

        var diff = CompareSnapshots(snapshot, mutated, JiraGateway.AllowedTools);
        Assert.True(diff.HasDrift);
        var report = diff.FormatReport();
        Assert.Contains("brandNewAtlassianTool", report, StringComparison.Ordinal);
        Assert.Contains("searchConfluence (USED by KanbanShift)", report, StringComparison.Ordinal);
        Assert.Contains("executeRead.readOnlyHint", report, StringComparison.Ordinal);
        Assert.Contains("executeRead.destructiveHint", report, StringComparison.Ordinal);
        Assert.Contains("getJiraIssue.inputSchema.properties.view.enum", report, StringComparison.Ordinal);
        Assert.Contains("getJiraIssue.inputSchema.required", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Live_atlassian_mcp_tools_match_snapshot()
    {
        if (Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE_JIRA") != "1"
            || string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Skip("Opt in with KANBANSHIFT_LIVE_JIRA=1 outside CI.");
        }

        var endpoint = Uri.TryCreate(Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE_JIRA_ENDPOINT"), UriKind.Absolute, out var custom)
            ? custom
            : new JiraOptions().Endpoint;
        var transportOptions = BuildLiveTransportOptions(endpoint);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45),
        };
        var transport = new HttpClientTransport(transportOptions, http, loggerFactory: null, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);

        var liveList = await client.ListToolsAsync(cancellationToken: timeout.Token);
        var liveTools = new Dictionary<string, ToolSnapshot>(StringComparer.Ordinal);
        foreach (var tool in liveList)
        {
            var protocolTool = tool.ProtocolTool;
            liveTools[protocolTool.Name] = new ToolSnapshot(
                protocolTool.Name,
                protocolTool.Annotations?.ReadOnlyHint,
                protocolTool.Annotations?.DestructiveHint,
                protocolTool.InputSchema.Clone());
        }

        var snapshot = LoadSnapshot();
        var diff = CompareSnapshots(snapshot, liveTools, JiraGateway.AllowedTools);
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine($"Live Atlassian MCP server={client.ServerInfo?.Name} {client.ServerInfo?.Version}, tools={liveTools.Count}");
        if (diff.HasDrift)
        {
            var report = diff.FormatReport();
            output?.WriteLine(report);
            Assert.Fail("Atlassian MCP tool surface drifted from docs/poc/atlassian-mcp/tools.json:\n" + report);
        }
    }

    private static HttpClientTransportOptions BuildLiveTransportOptions(Uri endpoint)
    {
        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            Name = "atlassian-live-contract",
        };
        var email = Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE_JIRA_EMAIL")?.Trim();
        var apiToken = Environment.GetEnvironmentVariable("KANBANSHIFT_LIVE_JIRA_API_TOKEN")?.Trim();
        if (!string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(apiToken))
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email}:{apiToken}"));
            transportOptions.AdditionalHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = new AuthenticationHeaderValue("Basic", basic).ToString(),
            };
            return transportOptions;
        }

        var store = new CredentialStore();
        var prefix = $"KanbanShift/{CredentialTokenCache.Kind}/";
        var oauthTarget = store.ListTargets()
            .FirstOrDefault(t => t.StartsWith(prefix, StringComparison.Ordinal) && !t.Contains('#', StringComparison.Ordinal));
        if (oauthTarget is not null)
        {
            var connectionId = oauthTarget[prefix.Length..];
            var options = new JiraOptions();
            transportOptions.OAuth = new ClientOAuthOptions
            {
                RedirectUri = new Uri("http://127.0.0.1/oauth/callback"),
                Scopes = [.. options.Scopes],
                TokenCache = new CredentialTokenCache(store, new SecretRedactor(), connectionId),
                AuthorizationCallbackHandler = (_, _) => throw new InvalidOperationException(
                    "Stored Atlassian OAuth sign-in expired. Reconnect Jira in KanbanShift before running KANBANSHIFT_LIVE_JIRA=1."),
            };
            return transportOptions;
        }

        throw new InvalidOperationException(
            "No Atlassian credentials available for KANBANSHIFT_LIVE_JIRA=1. Either connect Jira in KanbanShift via OAuth, "
            + "or set KANBANSHIFT_LIVE_JIRA_EMAIL and KANBANSHIFT_LIVE_JIRA_API_TOKEN for a demo site.");
    }
}
