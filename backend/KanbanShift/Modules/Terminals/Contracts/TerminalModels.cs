using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Terminals.Contracts;

/// <summary>
/// Whether an interactive terminal runs an AI provider CLI (<see cref="Agent"/>), a local workspace shell (<see cref="Shell"/>), or shows the CLI
/// of a chat (<see cref="Chat"/>, D42).
/// </summary>
public enum TerminalKind
{
    Agent,
    Shell,
    Chat,
}

/// <summary>Whether an interactive terminal is working on code or inspecting a read-only review (D33).</summary>
public enum TerminalRole
{
    Code,
    Review,
}

/// <summary>CLI permission mode chosen when launching an interactive terminal (D33).</summary>
public enum TerminalPermissionMode
{
    Default,
    AcceptEdits,
    BypassPermissions,
    FullAccess,
    ReadOnly,
}

/// <summary>Lifecycle state of an interactive terminal session.</summary>
public enum TerminalStatus
{
    Queued,
    Starting,
    Running,
    Exited,
    Stopped,
    Failed,
    Interrupted,
}

/// <summary>Server-assessed resume readiness states (single source of truth).</summary>
public static class ResumeStates
{
    public const string Ready = "ready";
    public const string Busy = "busy";
    public const string SignedOut = "signed_out";
    public const string TranscriptMissing = "transcript_missing";
    public const string WorkspaceMissing = "workspace_missing";
    public const string Unsupported = "unsupported";
}

/// <summary>Server-assessed resume state for a terminal or workflow session.</summary>
public sealed record ResumeInfo(
    string State,
    string? Reason = null,
    string? ActiveTerminalId = null);

/// <summary>Merged resumable session item returned by <c>GET /api/tickets/{ticketId}/resumable-sessions</c>.</summary>
public sealed record ResumableSessionDto(
    string Id,
    string Source,
    ProviderKind Provider,
    string? Model,
    string? Effort,
    string Role,
    string? WorkflowStep,
    string? CliSessionId,
    long? StartedAt,
    long? EndedAt,
    string? LastLine,
    ResumeInfo Resume);

/// <summary>Public metadata for an active or recently ended interactive terminal session (D33).</summary>
public sealed record TerminalDescriptor(
    string TerminalId,
    string ProjectId,
    string? TicketId,
    string? TicketKey,
    ProviderKind Provider,
    string? ProfileId,
    string? Model,
    string? Effort,
    TerminalRole Role,
    bool IsReadOnly,
    TerminalPermissionMode PermissionMode,
    string? CliSessionId,
    string? ResumedFromSessionId,
    string WorkspacePath,
    string? CodexHomePath,
    TerminalStatus Status,
    string? WaitingCode,
    string? WaitingDetail,
    bool HoldsWorkspaceLease,
    int? ExitCode,
    string? ErrorDetail,
    int Cols,
    int Rows,
    long CreatedAt,
    long? StartedAt,
    long? EndedAt)
{
    public TerminalKind Kind { get; init; } = TerminalKind.Agent;

    /// <summary>The chat that this terminal shows.</summary>
    public string? ChatSessionId { get; init; }

    public string? ReplacedTerminalId { get; init; }

    public long? HiddenAt { get; init; }

    public ResumeInfo? Resume { get; init; }
}

/// <summary>Snapshot + UTF-8 scrollback slice returned when opening a terminal tab or reconnecting.</summary>
public sealed record TerminalSnapshotDto(
    TerminalDescriptor Terminal,
    string Scrollback,
    long StartOffset,
    long EndOffset,
    bool Truncated,
    string? ModePrefix = null,
    IReadOnlyList<SessionLogConversationTurn>? Transcript = null);

/// <summary>Request to launch or resume an interactive provider CLI terminal or workspace shell in a ticket's workspace.</summary>
public sealed record StartTerminalRequest(
    ProviderKind? Provider = null,
    string? ProfileId = null,
    string? Model = null,
    string? Effort = null,
    TerminalPermissionMode? PermissionMode = null,
    TerminalRole? Role = null,
    string? ResumeSessionId = null,
    string? CliSessionId = null,
    int? Cols = null,
    int? Rows = null,
    string? ReplaceTerminalId = null,
    TerminalKind? Kind = null);

public sealed record TerminalInputRequest(string Data);

public sealed record TerminalResizeRequest(int Cols, int Rows);

public sealed record StopTerminalRequest(string? Reason = null);

/// <summary>One streamed PTY output chunk delivered strictly to the terminal's SignalR group.</summary>
public sealed record TerminalOutputChunk(
    string TerminalId,
    string Data,
    long StartOffset,
    long EndOffset);

public static class TerminalEventTypes
{
    /// <summary>SignalR hub client method for raw terminal output chunks (scoped to AppHub.TerminalGroup).</summary>
    public const string OutputMethod = "terminalOutput";

    /// <summary>EventEnvelope type emitted to project + ticket groups on lifecycle changes (never carries raw PTY bytes).</summary>
    public const string Changed = "TerminalChanged";

    /// <summary>EventEnvelope type emitted to project + ticket groups when a terminal tab is dismissed.</summary>
    public const string Dismissed = "TerminalDismissed";
}

public sealed class TerminalException(string code, string message, string? activeTerminalId = null) : Exception(message)
{
    public string Code { get; } = code;

    public string? ActiveTerminalId { get; } = activeTerminalId;
}

/// <summary>Public facade of the Terminals module (D21, D33).</summary>
public interface ITerminalsModule
{
    Task<TerminalDescriptor> StartAsync(string ticketId, StartTerminalRequest request, CancellationToken ct = default);

    IReadOnlyList<TerminalDescriptor> ListAll(bool includeEnded = true);

    IReadOnlyList<TerminalDescriptor> ListForProject(string projectId, bool includeEnded = true);

    IReadOnlyList<TerminalDescriptor> ListForTicket(string ticketId, bool includeEnded = true);

    Task SendInputAsync(string terminalId, string data, CancellationToken ct = default);

    Task ResizeAsync(string terminalId, int cols, int rows, CancellationToken ct = default);

    Task<TerminalDescriptor> StopAsync(string terminalId, string? reason = null, CancellationToken ct = default);

    Task<TerminalDescriptor> HandBackAsync(string terminalId, CancellationToken ct = default);

    Task<TerminalDescriptor?> DismissAsync(string terminalId, CancellationToken ct = default);

    Task<TerminalDescriptor?> ShowAsync(string terminalId, CancellationToken ct = default);

    Task<TerminalDescriptor?> HideAsync(string terminalId, CancellationToken ct = default);

    Task<IReadOnlyList<ResumableSessionDto>> ListResumableSessionsAsync(string ticketId, CancellationToken ct = default);

    Task RefreshProviderCacheAsync(CancellationToken ct = default) => Task.CompletedTask;

    (int Active, int Queued) GetLiveCounts();

    bool HasActiveStreamingTerminal() => GetLiveCounts().Active > 0;

    event Action<TerminalDescriptor>? Changed;
}
