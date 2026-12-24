namespace KanbanShift.Modules.Git.Contracts;

/// <summary>What to compare: the code the ticket started from with one exact workspace fingerprint.</summary>
/// <param name="BaseBranch">The branch the ticket syncs from, or null when the ticket works directly on it.</param>
/// <param name="Tree">A <see cref="Fingerprint.Tree"/>.</param>
public sealed record TestChangesRequest(string BaseSha, string? BaseBranch, string Tree);

/// <summary>An existing test, or test runner setting, that differs from the base.</summary>
/// <param name="Status">modified, renamed or deleted.</param>
public sealed record TestFileChange(string Path, string? OldPath, string Status, string OldBlob, string? NewBlob, string? Mode = null)
{
    /// <summary>The unified diff, when asked for. Null when it is too large to show.</summary>
    public string? Patch { get; init; }
}

/// <param name="BaseSha">The commit that was compared: newer than the ticket's start after a sync from the base branch.</param>
/// <param name="Hash">Identifies exactly this set of changes. Empty when there are none.</param>
public sealed record TestChangeSet(string BaseSha, string Hash, IReadOnlyList<TestFileChange> Files);
