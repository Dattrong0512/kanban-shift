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

    /// <summary>The provider profile. Null: the default profile.</summary>
    public string? ProfileId { get; init; }

    /// <summary>Null: the model of the profile, else the default of the CLI.</summary>
    public string? Model { get; init; }

    /// <summary>The reasoning effort. Null: the default of the CLI.</summary>
    public string? Effort { get; init; }

    /// <summary>Called when the CLI says which conversation it opened and which model it uses.</summary>
    public Func<AgentConversation, CancellationToken, Task>? Opened { get; init; }
}

/// <summary>The CLI's own id of a conversation, which its usage log also has, and the model that answers. Null when the CLI does not say it.</summary>
public sealed record AgentConversation(string? CliSessionId, string? Model);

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

    /// <summary>
    /// Why the agent that the user picked cannot run now, in words for the user; null when it can. Unlike <see cref="ChooseAsync"/> it never looks
    /// for another agent.
    /// </summary>
    Task<string?> ProblemAsync(ProviderKind provider, string? profileId, CancellationToken ct = default);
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
