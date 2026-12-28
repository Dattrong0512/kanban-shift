using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;

namespace KanbanShift.Modules.Terminals;

/// <summary>Bridges <see cref="ITerminalsModule"/> into <see cref="ITerminalSessionSource"/> for board agent summaries (D21, D33).</summary>
internal sealed class TerminalSessionSourceAdapter : ITerminalSessionSource, IDisposable
{
    private readonly TerminalManager _terminals;
    private readonly Action<TerminalDescriptor> _handler;

    public TerminalSessionSourceAdapter(TerminalManager terminals)
    {
        _terminals = terminals;
        _handler = descriptor =>
        {
            if (descriptor.Kind != TerminalKind.Agent)
            {
                return;
            }

            Changed?.Invoke(Map(descriptor));
        };
        _terminals.Changed += _handler;
    }

    public event Action<TerminalSessionDescriptor>? Changed;

    public IReadOnlyList<TerminalSessionDescriptor> ListAll(bool includeEnded = true) =>
        [.. _terminals.ListAllIncludingHiddenActive(includeEnded)
            .Where(d => d.Kind == TerminalKind.Agent && d.TicketId is not null && d.TicketKey is not null)
            .Select(Map)];

    public IReadOnlyList<TerminalSessionDescriptor> ListForProject(string projectId, bool includeEnded = true) =>
        [.. _terminals.ListForProjectIncludingHiddenActive(projectId, includeEnded)
            .Where(d => d.Kind == TerminalKind.Agent && d.TicketId is not null && d.TicketKey is not null)
            .Select(Map)];

    public void Dispose()
    {
        _terminals.Changed -= _handler;
    }

    private static TerminalSessionDescriptor Map(TerminalDescriptor d) => new(
        d.TerminalId,
        d.ProjectId,
        d.TicketId!,
        d.TicketKey!,
        d.Provider,
        d.Model,
        d.Effort,
        d.Role == TerminalRole.Review ? "review" : "code",
        d.IsReadOnly,
        MapPermissionMode(d.PermissionMode),
        d.CliSessionId,
        d.WorkspacePath,
        d.CodexHomePath,
        MapStatus(d.Status),
        d.WaitingCode,
        d.WaitingDetail,
        d.HoldsWorkspaceLease,
        d.ErrorDetail,
        d.CreatedAt,
        d.StartedAt,
        d.EndedAt);

    private static string MapPermissionMode(TerminalPermissionMode mode) => mode switch
    {
        TerminalPermissionMode.AcceptEdits => "acceptEdits",
        TerminalPermissionMode.BypassPermissions => "bypassPermissions",
        TerminalPermissionMode.FullAccess => "fullAccess",
        TerminalPermissionMode.ReadOnly => "readOnly",
        _ => "default",
    };

    private static string MapStatus(TerminalStatus status) => status switch
    {
        TerminalStatus.Queued => "queued",
        TerminalStatus.Starting => "starting",
        TerminalStatus.Running => "running",
        TerminalStatus.Exited => "exited",
        TerminalStatus.Stopped => "stopped",
        TerminalStatus.Failed => "failed",
        TerminalStatus.Interrupted => "interrupted",
        _ => "queued",
    };
}
