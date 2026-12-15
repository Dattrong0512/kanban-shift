namespace KanbanShift.Modules.IssueTracking;

/// <summary>Jira/Atlassian MCP settings. Only DI can change the endpoint (tests point it at a local fake server).</summary>
public sealed class JiraOptions
{
    public Uri Endpoint { get; init; } = new("https://mcp.atlassian.com/v2/mcp");

    /// <summary>Read-only scopes (D14). Write scopes are requested later by incremental consent, never here.</summary>
    public IReadOnlyList<string> Scopes { get; init; } =
    [
        "read:me",
        "read:account",
        "offline_access",
        "read:jira:agent-interface",
        "search:jira:agent-interface",
        "read:confluence:agent-interface",
        "search:confluence:agent-interface",
    ];

    public TimeSpan AuthorizationTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Longest wait the client accepts before a call when the rate-limit window is exhausted.</summary>
    public TimeSpan MaxRateLimitWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Resolves a site URL to its cloudId (API-token mode when the MCP server does not list sites).</summary>
    public Func<Uri, CancellationToken, Task<string?>>? TenantInfoResolver { get; init; }
}
