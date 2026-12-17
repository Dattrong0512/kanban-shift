namespace KanbanShift.Modules.McpProxy.Contracts;

/// <summary>What an agent process receives in its temporary MCP config: the loopback endpoint and its bearer token.</summary>
public sealed record AgentMcpAccess(Uri Endpoint, string BearerToken);

/// <summary>Public facade of the McpProxy module (D14). Sessions (M4) grant access on spawn and revoke it on exit.</summary>
public interface IAgentMcpProxy
{
    AgentMcpAccess Grant(string sessionId, string projectId, string? ticketId, string? workflowStep = null, string? provider = null);

    int Revoke(string sessionId);
}
