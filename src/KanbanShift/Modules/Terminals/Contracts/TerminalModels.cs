using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Terminals.Contracts;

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
}

/// <summary>Public metadata for an active or recently ended interactive terminal session (D33).</summary>
public sealed record TerminalDescriptor(
    string TerminalId,
    string ProjectId,
    string TicketId,
    string TicketKey,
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
    long? EndedAt);

/// <summary>Snapshot + UTF-8 scrollback slice returned when opening a terminal tab or reconnecting.</summary>
public sealed record TerminalSnapshotDto(
    TerminalDescriptor Terminal,
    string Scrollback,
    long StartOffset,
    long EndOffset,
    bool Truncated);

/// <summary>Request to launch or resume an interactive provider CLI terminal in a ticket's workspace.</summary>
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
    int? Rows = null);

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

    TerminalDescriptor? GetTerminal(string terminalId);

    TerminalSnapshotDto? GetSnapshot(string terminalId, long? afterOffset = null, int? tailBytes = null);

    Task SendInputAsync(string terminalId, string data, CancellationToken ct = default);

    Task ResizeAsync(string terminalId, int cols, int rows, CancellationToken ct = default);

    Task<TerminalDescriptor> StopAsync(string terminalId, string? reason = null, CancellationToken ct = default);

    Task<TerminalDescriptor?> DismissAsync(string terminalId, CancellationToken ct = default);

    (int Active, int Queued) GetLiveCounts();

    event Action<TerminalDescriptor>? Changed;
}
