using System.Text.Json;
using System.Text.Json.Serialization;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

/// <summary>Session lifecycle. Idle = the process is alive and waits for the next message.</summary>
public enum SessionStatus
{
    Queued,
    Starting,
    Running,
    AwaitingApproval,
    Idle,
    Completed,
    Failed,
    Cancelled,
    Interrupted,
}

/// <summary>How a message sent while a turn runs is delivered (no faked capability).</summary>
public enum MessageDelivery
{
    /// <summary>Wait until the current turn ends.</summary>
    Queue,

    /// <summary>Inject into the running turn (Codex); falls back to Queue when the provider cannot.</summary>
    Steer,

    /// <summary>Interrupt the running turn, then send.</summary>
    Interrupt,

    /// <summary>Reach the agent as soon as possible: Steer when the CLI can inject, otherwise Interrupt.</summary>
    Now,
}

/// <summary>A message the user sent into a workflow step while its agent was working.</summary>
public sealed record StepMessageDto(string Id, string SessionId, string Step, string Text, long At);

/// <summary>Pending host approval prompt for an Ask-mode tool call awaiting user decision (D15).</summary>
public sealed record PendingApprovalDto(
    string RequestId,
    string? ToolName,
    string? Description,
    JsonElement? Input,
    string? Reason,
    bool CanRemember,
    long CreatedAt);

public sealed record SessionDto(
    string Id,
    string ProjectId,
    string? TicketId,
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    AgentMode Mode,
    SessionStatus Status,
    string? StatusCode,
    string? StatusDetail,
    long LastSeq,
    SteeringMode Steering,
    JsonElement? Usage,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt,
    int? QueuePosition,
    ApprovalMode ApprovalMode = ApprovalMode.Ask,
    ApprovalMode? PendingApprovalMode = null,
    string? Effort = null,
    string? CliSessionId = null,
    string? WorkflowStep = null,
    PendingApprovalDto? PendingApproval = null)
{
    /// <summary>D38: the name of this agent in its team, such as the label of a worker. Null outside a team.</summary>
    public string? AgentLabel { get; init; }

    /// <summary>D38: the step run whose agents work at the same time. Null outside a team.</summary>
    public string? StepGroup { get; init; }

    /// <summary>One of <see cref="AgentRoles"/>, or null when nobody gave the session a role.</summary>
    public string? AgentRole { get; init; }
}

/// <summary>What an agent does for a ticket. Usage totals are grouped by these names.</summary>
public static class AgentRoles
{
    /// <summary>D39: the ticket's coding agent. It explains, plans, implements, reworks and answers in the chat.</summary>
    public const string Lead = "lead";

    /// <summary>Implements one part of the plan in its own worktree.</summary>
    public const string Worker = "worker";

    /// <summary>Reviews the code, or finds out why tests failed.</summary>
    public const string Reviewer = "reviewer";

    /// <summary>Writes the claims of a formal verification.</summary>
    public const string Formal = "formal";

    /// <summary>Tests the application in Browser QA.</summary>
    public const string Evidence = "evidence";

    /// <summary>D43: answers in the chat while a step of the workflow runs. It never writes.</summary>
    public const string Reader = "reader";
}

/// <summary>Structured session metadata needed by the Terminals module to resume a session interactively (D33).</summary>
public sealed record SessionResumeInfo(
    string SessionId,
    string ProjectId,
    string? TicketId,
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    string? Effort,
    AgentMode Mode,
    string? WorkflowStep,
    string WorkspacePath,
    string? CliSessionId,
    SessionStatus Status);

/// <summary>Structured session summary exposed via <see cref="ISessions"/> for the ticket resumable-sessions list (D21, D33).</summary>
public sealed record ResumableWorkflowSessionInfo(
    string SessionId,
    string ProjectId,
    string? TicketId,
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    string? Effort,
    AgentMode Mode,
    string? WorkflowStep,
    string WorkspacePath,
    string? CliSessionId,
    SessionStatus Status,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt,
    string? LastLine);

public sealed record SessionMessageDto(string Id, long Seq, long SeqLast, string Role, string Content, string Status, long CreatedAt, long? CompletedAt);

/// <summary>Queued user follow-up message waiting for dispatch on a session.</summary>
public sealed record QueuedSessionMessageDto(string Id, long Seq, string Text, long CreatedAt);

/// <summary>Cancelled queued follow-up message returned so the UI can restore its text into the composer.</summary>
public sealed record CancelledQueuedMessageDto(string Id, string Text);

/// <summary>
/// Provider-agnostic semantic classification attached additively as <c>actionType</c> on <c>toolStarted</c> and
/// <c>toolCompleted</c> session events across Claude Code, Codex, and Gemini CLI.
/// </summary>
public sealed record ToolActionTypeDto(string Kind)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Summary { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Command { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Query { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Server { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tool { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; init; }
}

/// <summary>Lightweight persisted session header exposed via <see cref="ISessions"/> for conversation indexing (D21).</summary>
public sealed record SessionConversationRecord(
    string SessionId,
    string ProjectId,
    string? TicketId,
    ProviderKind Provider,
    string? CliSessionId,
    string? WorkflowStep,
    string WorkspacePath,
    SessionStatus Status,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt);

/// <summary>One numbered session event. Types: userMessage, delta, reasoningDelta, message, started, toolStarted, toolCompleted,
/// approvalRequested, approvalResolved, policyDenied, approvalModeChanged, settingsChanged, turnCompleted, usage, status, error.</summary>
public sealed record SessionEventDto(long Seq, string Type, long At, JsonElement Data);

public sealed record SessionDetailDto(SessionDto Session, IReadOnlyList<SessionMessageDto> Messages, IReadOnlyList<SessionEventDto> Events);

/// <summary>Replay after a reconnect; <see cref="Gap"/> means the ring buffer no longer covers afterSeq: reload the snapshot.</summary>
public sealed record SessionReplayDto(IReadOnlyList<SessionEventDto> Events, long LastSeq, bool Gap);

public sealed record StartSessionRequest(
    string TicketId,
    ProviderKind Provider,
    AgentMode Mode,
    string Text,
    string? ProfileId = null,
    string? Model = null)
{
    /// <summary>Workflow steps (M5) run in their own workspace and pass their own brief and output schema.</summary>
    public string? SessionId { get; init; }
    public string? WorkspacePath { get; init; }
    public string? ExpectedBranch { get; init; }
    public string? WorkflowStep { get; init; }
    public string? SystemPrompt { get; init; }
    public string? OutputJsonSchema { get; init; }
    public ApprovalMode? ApprovalMode { get; init; }
    public bool ConfirmFullAccess { get; init; }

    /// <summary>Reasoning effort for the CLI (low … max); null = the CLI's default.</summary>
    public string? Effort { get; init; }

    /// <summary>Optional existing provider CLI session/thread ID to resume directly in structured Chat.</summary>
    public string? ResumeCliSessionId { get; init; }

    /// <summary>Optional active or ended interactive terminal ID to atomically stop and hand off into structured Chat.</summary>
    public string? ResumeTerminalId { get; init; }

    /// <summary>
    /// Chat and the Lead's steps (D39): go on in the ticket's latest conversation with this provider when its CLI still has it. A conversation that
    /// fills most of the model's context is not continued.
    /// </summary>
    public bool ContinueConversation { get; init; }

    /// <summary>Chat and the Lead's steps: give the agent a summary of the ticket's chat messages it has not seen.</summary>
    public bool IncludeSummary { get; init; }

    /// <summary>
    /// Chat only: the "Auto-compact at" size the previous conversation reached. The new conversation starts with a saved notice that says so.
    /// </summary>
    public long? AutoCompactedAt { get; init; }

    /// <summary>Internal flag set by the REST endpoint when Provider was omitted so it is inferred from ResumeTerminalId.</summary>
    public bool InferProviderFromTerminal { get; init; }

    /// <summary>
    /// D38: the step run of an agent team. Sessions with the same group may be active on a ticket at the same time; every other session waits
    /// its turn (D17). Null for a single agent.
    /// </summary>
    public string? StepGroup { get; init; }

    /// <summary>D38: the name of this agent in its team, shown next to its approvals.</summary>
    public string? AgentLabel { get; init; }

    /// <summary>One of <see cref="AgentRoles"/>, or null when nobody gave the session a role (chat).</summary>
    public string? AgentRole { get; init; }
}

/// <summary>Partial mid-session model and/or reasoning-effort update for <c>PATCH /api/sessions/{id}/settings</c>.</summary>
public sealed record UpdateSessionSettingsRequest(
    string? Model = null,
    string? Effort = null,
    bool UpdateModel = true,
    bool UpdateEffort = true);

/// <summary>Resolved metadata from stopping an interactive terminal for seamless Terminal -&gt; Chat handoff.</summary>
public sealed record TerminalHandoffResult(
    string TerminalId,
    string TicketId,
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    string? Effort,
    string WorkspacePath,
    string? CliSessionId);

/// <summary>Cross-module seam allowing Sessions to atomically stop a terminal and resume its CLI session ID (D21, D33).</summary>
public interface ITerminalHandoff
{
    Task<TerminalHandoffResult> StopForChatHandoffAsync(string terminalId, string expectedTicketId, CancellationToken ct = default);
}

/// <summary>D17: the status code of a queued session says why it has not launched yet.</summary>
public static class SessionQueueCodes
{
    /// <summary>The per-subscription concurrent agent limit for this provider is reached (D5: configurable 1–5, default 3).</summary>
    public const string SubscriptionLimit = "waiting_subscription";

    /// <summary>Another writer (session or verification run) holds the workspace's writer lease.</summary>
    public const string WorkspaceBusy = "waiting_workspace";

    /// <summary>The global maximum of running agents is reached (D17: default 3).</summary>
    public const string ConcurrencyLimit = "waiting_slot";
}

public static class SessionStopCodes
{
    /// <summary>D43: a step of the workflow stopped because the user took over in the chat.</summary>
    public const string PausedForChat = "paused_for_chat";

    /// <summary>Nobody used the chat for a while. The next message wakes it up.</summary>
    public const string Asleep = "idle_timeout";
}

public sealed class SessionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class SessionEventTypes
{
    /// <summary>Envelope type of every streamed session event (ticket group, not persisted in the event store).</summary>
    public const string Event = "SessionEvent";

    /// <summary>The same, for an agent outside a session (<see cref="AgentActivityTarget"/>).</summary>
    public const string Activity = "AgentActivity";

    /// <summary>Status changes (project + ticket groups, persisted) for board badges and lists.</summary>
    public const string Changed = "SessionChanged";

    /// <summary>A turn ended (persisted): {sessionId, status, isError, code, message, structured}. Workflow steps read their result here.</summary>
    public const string TurnCompleted = "SessionTurnCompleted";

    /// <summary>Per-project default approval levels changed (project group): {projectId, provider, approvalMode}.</summary>
    public const string ApprovalModesChanged = "ApprovalModesChanged";

    /// <summary>Application-wide concurrency limits changed (global): {maxConcurrentAgents, maxPerSubscription, updatedAt}.</summary>
    public const string ConcurrencyLimitsChanged = "ConcurrencyLimitsChanged";
}

/// <summary>D39: the conversation of a CLI that the Lead's next session continues.</summary>
public sealed record LeadConversation(string SessionId, string CliSessionId);

/// <summary>Resolves a ticket's active workspace path (such as its dedicated worktree) for standalone ticket chat sessions.</summary>
public interface ITicketWorkspaceLookup
{
    Task<string?> PlanContextAsync(string ticketId, CancellationToken ct);

    /// <summary>D40: the facts that the agents of the ticket share, as text for a brief; null when there are none.</summary>
    Task<string?> SharedContextAsync(string ticketId, CancellationToken ct) => Task.FromResult<string?>(null);

    Task<bool> IsPlanningAsync(string ticketId, CancellationToken ct);

    /// <summary>
    /// D38: a team of agents works on the ticket's running step. Between two of its sessions none is active, so a chat could take the ticket and
    /// stop the team from going on.
    /// </summary>
    Task<bool> IsTeamWorkingAsync(string ticketId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>D43: a step of the workflow runs, so a chat may only read.</summary>
    Task<bool> IsStepRunningAsync(string ticketId, CancellationToken ct) => Task.FromResult(false);

    Task<string?> FindWorkspacePathAsync(string ticketId, CancellationToken ct = default);
}

/// <summary>Public facade of the Sessions module (M4) used by the workflow engine (M5).</summary>
public interface ISessions
{
    Task<SessionDto> StartAsync(StartSessionRequest request, CancellationToken ct = default);

    Task<IReadOnlyList<SessionDto>> ListForTicketAsync(string ticketId, CancellationToken ct = default);

    Task<SessionDto?> GetAsync(string sessionId, CancellationToken ct = default);

    Task<SessionDetailDto?> GetDetailAsync(string sessionId, CancellationToken ct = default);

    Task<SessionDto> SendAsync(string sessionId, string text, MessageDelivery delivery, CancellationToken ct = default);

    Task<SessionDto> SetApprovalModeAsync(string sessionId, ApprovalMode mode, bool confirmFullAccess = false, CancellationToken ct = default);

    Task InterruptAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Changes the model and effort of an open session. A turn that runs keeps what it started with.</summary>
    Task<SessionDto> UpdateSettingsAsync(string sessionId, UpdateSessionSettingsRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>D39: what the Lead continues with this provider, or null when it has to start a new conversation.</summary>
    Task<LeadConversation?> FindLeadConversationAsync(string ticketId, ProviderKind provider, string? profileId, string? model, string workspacePath,
        CancellationToken ct = default) => Task.FromResult<LeadConversation?>(null);

    Task<SessionDto> StopAsync(string sessionId, CancellationToken ct = default);

    /// <summary>Ends a session the caller owns (a finished workflow step: Completed; a superseded one: Cancelled).</summary>
    Task<SessionDto> EndAsync(string sessionId, SessionStatus status, string code, CancellationToken ct = default);

    /// <summary>
    /// D43: ends the turn of a workflow step where nothing is half done: no tool runs, and no command goes on in the background. No new tool
    /// starts while this waits. The writer lease goes to <paramref name="heir"/>. Returns false when the session ends by itself first. When
    /// <paramref name="ct"/> stops the waiting, the turn goes on as if nothing happened.
    /// </summary>
    /// <param name="waitingFor">Gets what still runs, each time it changes.</param>
    Task<bool> PauseAsync(string sessionId, string heir, Action<string> waitingFor, CancellationToken ct = default) => Task.FromResult(false);

    Task<SessionDto> ResolveApprovalAsync(string sessionId, string requestId, ApprovalDecision decision, ApprovalScope scope = ApprovalScope.Once,
        CancellationToken ct = default);

    Task<SessionResumeInfo?> GetResumeInfoAsync(string sessionId, CancellationToken ct = default) =>
        Task.FromResult<SessionResumeInfo?>(null);

    Task<IReadOnlyList<ResumableWorkflowSessionInfo>> ListResumableForTicketAsync(string ticketId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ResumableWorkflowSessionInfo>>([]);

    /// <summary>D42: takes back the chats whose CLI went on while the app was closed. Every other one ends as interrupted. Called once, at the start.</summary>
    Task ReattachAsync(CancellationToken ct = default) => Task.CompletedTask;

    Task<IReadOnlyList<SessionConversationRecord>> ListRecentConversationsAsync(int limit = 100, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SessionConversationRecord>>([]);
}

/// <summary>What happened with a message for the agent of a ticket.</summary>
public enum TicketMessageOutcome
{
    Sent,

    /// <summary>The agent is busy. It gets the message when its turn ends.</summary>
    Queued,

    /// <summary>D43: the workflow writes the code now, so the user has to choose what happens first.</summary>
    NeedsDecision,
}

/// <summary>Sends a message to the chat of a ticket, under the rule of one writer per workspace.</summary>
public interface ITicketChat
{
    Task<TicketMessageOutcome> AskAsync(string ticketId, string text, CancellationToken ct = default);
}
