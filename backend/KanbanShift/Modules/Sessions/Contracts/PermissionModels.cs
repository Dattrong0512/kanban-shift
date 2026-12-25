using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Sessions.Contracts;

public sealed record ProviderApprovalDefaultDto(
    ProviderKind Provider,
    ApprovalMode ApprovalMode,
    IReadOnlyList<ApprovalMode> SupportedModes,
    long? UpdatedAt);

public sealed record ProjectApprovalModesDto(
    string ProjectId,
    bool FullAccessConfirmed,
    long? FullAccessConfirmedAt,
    IReadOnlyList<ProviderApprovalDefaultDto> Providers);

public sealed record UpdateApprovalModeRequest(ApprovalMode ApprovalMode, bool ConfirmFullAccess = false);

public sealed record UpdateTicketApprovalModeRequest(ProviderKind Provider, ApprovalMode ApprovalMode, bool ConfirmFullAccess = false);

/// <summary>The level the user chose for a ticket, or null while the ticket follows the project's defaults.</summary>
public sealed record TicketApprovalModeDto(ApprovalMode? ApprovalMode);

/// <summary>Public facade for per-project provider default approval levels (D15, owned by Sessions).</summary>
public interface IApprovalPreferences
{
    Task<ApprovalMode> GetDefaultAsync(string projectId, ProviderKind provider, CancellationToken ct = default);

    /// <summary>The level the user chose for this ticket when the provider supports it, otherwise the project's default.</summary>
    Task<ApprovalMode> GetForTicketAsync(string ticketId, string projectId, ProviderKind provider, CancellationToken ct = default);
}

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

/// <summary>One switchable built-in D15 rule used in structured runs (all ON by default per project).</summary>
public sealed record BuiltInPermissionRuleDto(
    string Id,
    string Tier,
    string Title,
    string Description,
    string? RiskWarning,
    bool Enabled);

/// <summary>The built-in D15 permission tiers in words and per-rule switch state, shared by Settings and agent-config preview.</summary>
public sealed record BuiltInPermissionTiersDto(
    IReadOnlyList<string> AlwaysDenied,
    IReadOnlyList<string> AlwaysAllowed)
{
    public IReadOnlyList<BuiltInPermissionRuleDto> Rules { get; init; } = [];
}

public sealed record UpdateBuiltInPermissionRuleRequest(bool Enabled, bool ConfirmDisableDenial = false);

/// <summary>Read-only public facade for D15 built-in tiers and project-scoped custom rules (owned by Sessions).</summary>
public interface IPermissionPolicyQuery
{
    Task<BuiltInPermissionTiersDto> GetBuiltInTiersAsync(string projectId, CancellationToken ct = default);

    Task<IReadOnlyList<PermissionRuleDto>> ListProjectRulesAsync(string projectId, CancellationToken ct = default);
}

public sealed record AddPermissionRuleRequest(PermissionRuleKind Kind, string Pattern, PermissionRuleDecision Decision);

/// <summary>
/// Approved verification commands of a project (D10), auto-allowed by the D15 policy. Implemented by the module that owns
/// them (Workflow), so Sessions never reads another module's tables.
/// </summary>
public interface IApprovedCommandSource
{
    Task<IReadOnlyList<string>> ApprovedCommandsAsync(string projectId, CancellationToken ct = default);
}

/// <summary>Who holds a workspace's writer lease (D17).</summary>
public sealed record WorkspaceLeaseHolder(string Workspace, string HolderKind, string HolderId, string? TicketId, long AcquiredAt);

/// <summary>Shared holder-id conventions for <see cref="IWorkspaceLeases"/> (keeps 0015_workspace_leases CHECK constraint intact).</summary>
public static class WorkspaceLeaseHolders
{
    public const string TerminalPrefix = "terminal:";

    /// <summary>D38: a team run holds the ticket's folder between its sessions, so nothing else writes there.</summary>
    public const string TeamPrefix = "team:";

    public static string ForTerminal(string terminalId) => TerminalPrefix + terminalId;

    public static string ForTeam(string stepRunId) => TeamPrefix + stepRunId;

    public static bool IsTerminal(WorkspaceLeaseHolder? holder) =>
        holder is not null
        && (string.Equals(holder.HolderKind, "terminal", StringComparison.Ordinal)
            || holder.HolderId.StartsWith(TerminalPrefix, StringComparison.Ordinal));
}

/// <summary>
/// D17: one writer per workspace. Write sessions take the lease when they launch (Sessions); verification runs take it
/// before running the project's commands (Workflow). Released when the holder ends, dropped when KanbanShift restarts.
/// </summary>
public interface IWorkspaceLeases
{
    /// <summary>Takes the lease, or returns the current holder when someone else has it. Taking it twice is a no-op.</summary>
    Task<WorkspaceLeaseHolder?> TryAcquireAsync(string workspace, string holderKind, string holderId, string? ticketId, CancellationToken ct = default);

    Task ReleaseAsync(string holderId, CancellationToken ct = default);

    /// <summary>
    /// Atomically transfers an existing workspace writer lease from <paramref name="fromHolderId"/> to
    /// <paramref name="toHolderId"/> without releasing the lease or notifying waiters (D17, D33).
    /// </summary>
    Task<bool> TransferAsync(string workspace, string fromHolderId, string toHolderId, string? ticketId, CancellationToken ct = default) =>
        Task.FromResult(false);

    Task<WorkspaceLeaseHolder?> HolderAsync(string workspace, CancellationToken ct = default);

    /// <summary>Raised after any lease is released, so waiters can try again.</summary>
    event Action? Released;
}
