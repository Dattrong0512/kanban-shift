using System.Text.Json.Nodes;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>
/// One question for a read-only agent outside a ticket's conversation. <paramref name="Brief"/> is the system prompt, <paramref name="Prompt"/> the
/// first message, and every answer matches <paramref name="Schema"/>. The agent can read files in <paramref name="Directory"/> and has no MCP server.
/// </summary>
public sealed record AgentQuestion(ProviderKind Provider, string Directory, string Brief, string Prompt, string Schema, TimeSpan Timeout)
{
    /// <summary>Looks at an answer and returns the next message, or null when the answer is final.</summary>
    public Func<JsonNode, CancellationToken, Task<string?>>? FollowUp { get; init; }

    /// <summary>Where the user sees live what the agent thinks and does. Null shows nothing.</summary>
    public AgentActivityTarget? Activity { get; init; }
}

/// <summary>The live feed <paramref name="Id"/> goes to the viewers of the ticket, or of the project when there is no ticket.</summary>
public sealed record AgentActivityTarget(string Id, string ProjectId, string? TicketId = null);

/// <summary>An agent of this computer. <paramref name="Reason"/> says what is missing when it cannot run now.</summary>
public sealed record HelperAgentDto(ProviderKind Kind, string Name, bool Available, string? Reason);

/// <summary>Which agents can do side work of a ticket or project, such as Browser QA, formal verification and finding applications.</summary>
public interface IHelperAgents
{
    Task<IReadOnlyList<HelperAgentDto>> ListAsync(CancellationToken ct = default);

    /// <summary>The first available of <paramref name="preferred"/>, else any available one. Throws <see cref="AgentQuestionException"/> when there is none.</summary>
    Task<ProviderKind> ChooseAsync(IEnumerable<ProviderKind?> preferred, CancellationToken ct = default);
}

public interface IAgentQuestions
{
    /// <summary>The last answer. Uses one place of the agent limit while it runs. Throws <see cref="AgentQuestionException"/> when there is no answer.</summary>
    Task<JsonNode> AskAsync(AgentQuestion question, CancellationToken ct = default);
}

/// <summary>The message is redacted and written for the user.</summary>
public sealed class AgentQuestionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
