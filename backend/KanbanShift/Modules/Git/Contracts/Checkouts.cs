namespace KanbanShift.Modules.Git.Contracts;

/// <summary>One registered checkout: the project folder or a worktree. The id is issued here and is never a path.</summary>
/// <param name="Primary">The project folder itself.</param>
/// <param name="Branch">Null when HEAD is detached.</param>
/// <param name="HoldsBase">The project's configured base branch is checked out here.</param>
/// <param name="Locked">Why Git locked this worktree.</param>
/// <param name="Busy">Who is writing here now.</param>
/// <param name="Missing">The folder is gone but Git still lists it.</param>
public sealed record GitCheckout(
    string Id,
    string Name,
    string Path,
    bool Primary,
    string? Branch,
    string? HeadSha,
    bool HoldsBase,
    string? TicketId,
    string? TicketKey,
    string? Locked,
    string? Busy,
    bool Missing);

/// <summary>Action keys of <see cref="CheckoutState.Actions"/>, as the web app names them.</summary>
public static class CheckoutActions
{
    public const string OpenMain = "openMain";
    public const string Track = "track";
    public const string Fetch = "fetch";
    public const string Pull = "pull";
    public const string Push = "push";
    public const string Sync = "sync";
    public const string Commit = "commit";
    public const string Merge = "merge";
    public const string UpdateFromBase = "updateFromBase";
    public const string RemoveWorktree = "removeWorktree";
}

/// <param name="Reason">Short reason when disabled.</param>
/// <param name="Fix">The action (<see cref="CheckoutActions"/>) that would fix it.</param>
public sealed record ActionState(bool Enabled, string? Reason = null, string? Fix = null);

public sealed record CheckoutUpstream(string Name, bool Gone);

/// <param name="PublishTo">The remote branch a first push would create.</param>
/// <param name="Merged">The branch is already contained in the base, with or without a push.</param>
public sealed record CheckoutState(
    GitCheckout Checkout,
    WorkingTreeStatus Status,
    CheckoutUpstream? Upstream,
    string? PublishTo,
    string? Base,
    bool Merged,
    IReadOnlyDictionary<string, ActionState> Actions)
{
    public string? PendingMergeHead { get; init; }

    /// <summary>Commits of this branch that the base does not have, and the other way round. Not the same as ahead and behind of the upstream.</summary>
    public int BaseAhead { get; init; }

    public int BaseBehind { get; init; }

    /// <summary>The remote already has a branch with the name of this one: follow it instead of publishing.</summary>
    public string? RemoteBranch { get; init; }

    public IReadOnlyList<string> Remotes { get; init; } = [];
}

/// <summary>What following <paramref name="RemoteBranch"/> would mean. Nothing is changed yet.</summary>
public sealed record TrackPreview(string RemoteBranch, string? Current, int Ahead, int Behind, string Token);

/// <summary>Pull then push as they would run now. The token is refused once either side moved.</summary>
public sealed record SyncPreview(string Upstream, int Incoming, int Outgoing, bool Diverged, string Token);

public sealed record QuickMergePreview : MergePreview
{
    public QuickMergePreview(MergePreview preview, bool fastForward, string token)
        : base(preview)
    {
        FastForward = fastForward;
        Token = token;
    }

    /// <summary>True when one click is enough: verified source, and the base only moves forward to it.</summary>
    public bool FastForward { get; }

    public string Token { get; }
}

/// <param name="PushError">The commit succeeded but the push that followed did not.</param>
public sealed record CheckoutCommitResult(string Sha, CheckoutState State, string? PushError);

/// <summary>A folder of the repository and the branch checked out in it.</summary>
public sealed record CheckoutPlace(string Path, string? Branch);

/// <summary>What the ticket workflow knows about a folder. Everything is null when no ticket works there and nothing runs in it.</summary>
/// <param name="Branch">The ticket's branch; the project folder may be on another one.</param>
/// <param name="BaseBranch">The base the ticket was started from.</param>
/// <param name="StartSha">The commit the ticket branch started from.</param>
/// <param name="Busy">Who is writing here now, for example "An agent is working here."</param>
/// <param name="InUse">Why files here must not change now: <paramref name="Busy"/>, or a terminal that is open.</param>
/// <param name="VerifiedTree">The Git tree that passed Testing and Final Code Review of a finished ticket.</param>
public sealed record CheckoutUse(
    string? TicketId = null,
    string? TicketKey = null,
    string? Branch = null,
    string? BaseBranch = null,
    string? StartSha = null,
    string? Busy = null,
    string? InUse = null,
    string? VerifiedTree = null);

public enum CheckoutWork
{
    /// <summary>Changes the index, commits or refs. An open terminal may stay.</summary>
    Commit,

    /// <summary>
    /// Undoes or saves file edits that the user picked. Like the user's own editor it needs no lease: an agent and terminals may keep working.
    /// </summary>
    EditFiles,

    /// <summary>Changes files or the checked-out branch.</summary>
    ChangeFiles,

    /// <summary>Removes the folder.</summary>
    Remove,
}

public sealed record CheckoutHold(string Path, CheckoutWork Work);

/// <summary>
/// The ticket side of a checkout (D21). Git owns discovery, refs and commands; ticket binding, evidence, locks and leases
/// belong to the workflow, which implements this.
/// </summary>
public interface ICheckoutTickets
{
    /// <summary>One entry per place, in the same order.</summary>
    Task<IReadOnlyList<CheckoutUse>> DescribeAsync(string projectId, IReadOnlyList<CheckoutPlace> places, CancellationToken ct = default);

    /// <summary>
    /// Takes the project, ticket and workspace locks of these folders until disposed. Refuses with a <see cref="WorkspaceException"/>
    /// while something works there; it never stops active work.
    /// </summary>
    Task<IAsyncDisposable> HoldAsync(string projectId, IReadOnlyList<CheckoutHold> folders, CancellationToken ct = default);

    /// <summary>Commits or refs of the ticket changed. Call it before the hold is released. <paramref name="merged"/> is null when unknown.</summary>
    Task DeliveryChangedAsync(string ticketId, bool? merged, CancellationToken ct = default);

    /// <summary>The ticket's worktree is gone. Its merged state stays.</summary>
    Task WorktreeRemovedAsync(string ticketId, bool branchDeleted, CancellationToken ct = default);
}
