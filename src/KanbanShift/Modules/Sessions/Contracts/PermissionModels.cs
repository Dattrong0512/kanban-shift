namespace KanbanShift.Modules.Sessions.Contracts;

public enum PermissionRuleKind
{
    /// <summary>A shell command (normalized, lower case); a trailing <c>*</c> matches any command with that prefix.</summary>
    Command,

    /// <summary>A non-shell tool name such as <c>WebFetch</c>.</summary>
    Tool,
}

public enum PermissionRuleDecision
{
    Allow,
    Deny,
}

/// <summary>How far an "Allow" from an approval card reaches (D15).</summary>
public enum ApprovalScope
{
    Once,
    Ticket,
    Project,
}

/// <summary>A user rule of the D15 policy. <see cref="TicketId"/> null = the whole project.</summary>
public sealed record PermissionRuleDto(string Id, string ProjectId, string? TicketId, PermissionRuleKind Kind, string Pattern,
    PermissionRuleDecision Decision, string Source, long CreatedAt);

public sealed record AddPermissionRuleRequest(PermissionRuleKind Kind, string Pattern, PermissionRuleDecision Decision);

/// <summary>
/// Approved verification commands of a project (D10), auto-allowed by the D15 policy. Implemented by the module that owns
/// them (Workflow), so Sessions never reads another module's tables.
/// </summary>
public interface IApprovedCommandSource
{
    Task<IReadOnlyList<string>> ApprovedCommandsAsync(string projectId, CancellationToken ct = default);
}
