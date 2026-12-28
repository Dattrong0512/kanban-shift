using System.Text.Json;

namespace KanbanShift.Modules.McpProxy.Contracts;

/// <summary>One tool that only the sessions of one step can see and call.</summary>
public sealed record AgentStepTool(string Name, string Description, string InputSchema);

public sealed record AgentStepToolResult(string Text, bool IsError = false);

/// <summary>
/// Extra tools for the sessions of one step, run by the host (D36). The proxy offers them only to a session whose own token was issued for
/// that step, and redacts and limits every result. Implementations must not depend on the Sessions module: it depends on the proxy.
/// </summary>
public interface IAgentStepTools
{
    string StepName { get; }

    bool Available(string sessionId) => true;

    IReadOnlyList<AgentStepTool> Tools { get; }

    Task<AgentStepToolResult> CallAsync(string sessionId, string tool, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken ct = default);
}
