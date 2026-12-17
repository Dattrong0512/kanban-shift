using System.Text.Json.Serialization;

namespace KanbanShift.Modules.McpProxy.Contracts;

/// <summary>What an agent process receives in its temporary MCP config: the loopback endpoint and its bearer token.</summary>
public sealed record AgentMcpAccess(Uri Endpoint, string BearerToken);

/// <summary>Name and description of one read-only MCP tool exposed by the Agent MCP Proxy (D14).</summary>
public sealed record AgentMcpToolDescriptor(string Name, string Description);

/// <summary>Exact read-only MCP tool catalog that <c>tools/list</c> exposes for a project, grouped by source.</summary>
public sealed record AgentMcpToolCatalog(
    bool JiraConnected,
    [property: JsonPropertyName("kanbanshift")] IReadOnlyList<AgentMcpToolDescriptor> KanbanShift,
    IReadOnlyList<AgentMcpToolDescriptor> Jira,
    IReadOnlyList<AgentMcpToolDescriptor> Project);

/// <summary>Public facade of the McpProxy module (D14). Sessions (M4) grant access on spawn and revoke it on exit.</summary>
public interface IAgentMcpProxy
{
    AgentMcpAccess Grant(string sessionId, string projectId, string? ticketId, string? workflowStep = null, string? provider = null);

    int Revoke(string sessionId);
}

/// <summary>Read-only facade exposing the exact <c>tools/list</c> catalog for a project (shared with agent-config preview).</summary>
public interface IAgentMcpToolCatalog
{
    Task<AgentMcpToolCatalog> ListForProjectAsync(string projectId, string? workflowStep = null, string? provider = null, CancellationToken ct = default);
}
