using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace KanbanShift.Modules.Providers.Contracts;

/// <summary>Ask and Review are read-only (D8, D11); Write may change files in the workspace.</summary>
public enum AgentMode
{
    Ask,
    Write,
    Review,
}

/// <summary>
/// D15 approval level controlling how edits and shell commands are gated for write-capable providers.
/// Read-only sessions (Ask chat mode, Explain/Plan/Review workflow steps) always stay <see cref="ReadOnly"/>.
/// </summary>
public enum ApprovalMode
{
    Ask,
    AutoEdits,
    FullAccess,
    ReadOnly,
}

/// <summary>How a message sent during a running turn reaches the agent (never faked).</summary>
public enum SteeringMode
{
    None,
    Queued,
    Inject,
}

/// <summary>Error codes other modules react to.</summary>
public static class AgentErrorCodes
{
    public const string AgentError = "agent_error";

    /// <summary>The CLI no longer has the conversation it was asked to resume.</summary>
    public const string ResumeNotFound = "resume_not_found";
}

public sealed record AgentCapabilities(SteeringMode LiveSteering, bool Resume, bool Interrupt, bool NativeStructuredOutput, bool ApprovalRequests,
    bool Streaming = true, bool ReadOnly = true, bool StrictMcp = true, string? BlockedReason = null, bool StructuredOutputFallback = false)
{
    public const string NoHostApproval = "The CLI cannot request host approval before executing tools.";

    public static readonly IReadOnlyList<ApprovalMode> WriteApprovalModes =
        [ApprovalMode.Ask, ApprovalMode.AutoEdits, ApprovalMode.FullAccess];

    public static readonly IReadOnlyList<ApprovalMode> ReadOnlyApprovalModes =
        [ApprovalMode.ReadOnly];

    public bool SupportsStructuredOutput => NativeStructuredOutput || StructuredOutputFallback;

    public IReadOnlyList<ApprovalMode> SupportedApprovalModes =>
        ApprovalRequests ? WriteApprovalModes : ReadOnlyApprovalModes;
}

/// <summary>Canonical IDs of built-in D15 rules enforced in structured agent runs (all enabled by default).</summary>
public static class BuiltInPermissionRuleIds
{
    public const string DenyGitHistoryMutations = "deny.git_history_mutations";
    public const string DenyGitBranchWorktree = "deny.git_branch_worktree";
    public const string DenyGitRefRewrite = "deny.git_ref_rewrite";
    public const string DenyCredentials = "deny.credentials";
    public const string DenyDownloadAndRun = "deny.download_and_run";
    public const string DenyWorkspaceBoundary = "deny.workspace_boundary";

    public const string AllowWorkspaceReads = "allow.workspace_reads";
    public const string AllowReadOnlyCommands = "allow.readonly_commands";
    public const string AllowApprovedVerification = "allow.approved_verification";
    public const string AllowDefaultBuildTest = "allow.default_build_test";
    public const string AllowKanbanShiftMcp = "allow.kanbanshift_mcp";

    public static bool IsEnabled(IReadOnlySet<string>? disabledRuleIds, string ruleId) =>
        disabledRuleIds is null || !disabledRuleIds.Contains(ruleId);
}

/// <summary>Everything needed to spawn one provider process for a session.</summary>
public sealed record AgentSessionSpec(
    string SessionId,
    string WorkspacePath,
    AgentMode Mode,
    ResolvedProfile Profile,
    string? Model,
    string? SystemPrompt,
    string? OutputJsonSchema,
    Uri? McpEndpoint,
    string? McpToken,
    string? ResumeCliSessionId,
    ApprovalMode ApprovalMode = ApprovalMode.Ask,
    string? Effort = null)
{
    /// <summary>Built-in D15 rule IDs explicitly turned off for this project's structured runs (null/empty = all ON).</summary>
    public IReadOnlySet<string>? DisabledBuiltInRules { get; init; }

    /// <summary>
    /// KanbanShift MCP tools a read-only session may call besides reading files. Claude Code denies every tool it is not told to allow.
    /// </summary>
    public IReadOnlyList<string> AllowedMcpTools { get; init; } = [];

    /// <summary>Context size at which the CLI should compact the conversation by itself, where it documents a setting for that; null = its default.</summary>
    public long? AutoCompactAtTokens { get; init; }
}

/// <summary>One slash command reported live by a structured CLI session (Claude init or ACP available_commands_update).</summary>
public sealed record AgentSlashCommand(string Name, string? Description = null, string? ArgumentHint = null);

public enum AgentEventKind
{
    /// <summary>The CLI reported its own session/thread id (resume key) and model.</summary>
    Started,
    /// <summary>The CLI reported the slash commands that work in this structured session.</summary>
    AvailableCommands,
    MessageDelta,
    ReasoningDelta,
    MessageCompleted,
    ToolStarted,
    ToolCompleted,
    ApprovalRequested,
    Usage,

    /// <summary>Subscription quota update (<see cref="AgentEvent.Quota"/>).</summary>
    Quota,

    /// <summary>What the CLI is busy with when it shows no text, such as repeating a failed request.</summary>
    Notice,
    TurnCompleted,
    Error,
    /// <summary>The provider process ended (no more events).</summary>
    Exited,
}

/// <summary>Provider-neutral agent event (D18). Only the fields relevant to <see cref="Kind"/> are set.</summary>
public sealed record AgentEvent(AgentEventKind Kind)
{
    public string? CliSessionId { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<AgentSlashCommand>? SlashCommands { get; init; }
    public string? MessageId { get; init; }
    public string? Text { get; init; }
    public string? CallId { get; init; }
    public string? ToolName { get; init; }
    public JsonNode? Input { get; init; }
    public bool? IsError { get; init; }
    public string? RequestId { get; init; }
    public string? Description { get; init; }

    /// <summary>TurnCompleted: completed | interrupted | failed.</summary>
    public string? Status { get; init; }

    public JsonNode? Structured { get; init; }
    public JsonNode? Usage { get; init; }
    public long? DurationApiMs { get; init; }
    public ProviderQuotaDto? Quota { get; init; }

    /// <summary>Error/TurnCompleted: machine code such as auth_expired, auth_source_mismatch, process_exited.</summary>
    public string? Code { get; init; }

    public int? ExitCode { get; init; }
}

public enum ApprovalDecision
{
    Allow,
    Deny,

    /// <summary>Allow, and let the provider remember it for the rest of its session where it can (Codex acceptForSession).</summary>
    AllowForSession,
}

/// <summary>One running provider process. Events end with <see cref="AgentEventKind.Exited"/>.</summary>
public interface IAgentSession : IAsyncDisposable
{
    AgentCapabilities Capabilities { get; }

    string? CliSessionId { get; }

    ChannelReader<AgentEvent> Events { get; }

    Task SendAsync(string text, CancellationToken ct = default);

    /// <summary>Injects text into the running turn. Only valid when <see cref="AgentCapabilities.LiveSteering"/> is Inject.</summary>
    Task SteerAsync(string text, CancellationToken ct = default);

    Task InterruptAsync(CancellationToken ct = default);

    Task ResolveApprovalAsync(string requestId, ApprovalDecision decision, string? reason, CancellationToken ct = default);

    /// <summary>Applies a new approval mode for subsequent turns without restarting the process.</summary>
    Task SetApprovalModeAsync(ApprovalMode mode, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Applies updated model and/or reasoning effort for subsequent turns on a live session.
    /// Returns <c>true</c> if applied in-place, or <c>false</c> if the host should restart with <c>--resume</c> before the next turn.
    /// </summary>
    Task<bool> UpdateSettingsAsync(string? model, bool updateModel, string? effort, bool updateEffort, CancellationToken ct = default) =>
        Task.FromResult(false);
}

/// <summary>Starts provider processes; implemented by the Providers module, used by Sessions (M4) and the workflow (M5).</summary>
public interface IAgentLauncher
{
    AgentCapabilities CapabilitiesOf(ProviderKind kind);

    Task<IAgentSession> StartAsync(AgentSessionSpec spec, CancellationToken ct = default);
}

public sealed class AgentStartException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
