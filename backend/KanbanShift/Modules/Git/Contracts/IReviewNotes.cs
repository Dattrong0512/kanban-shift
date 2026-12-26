namespace KanbanShift.Modules.Git.Contracts;

/// <summary>A finding of the AI review. The id is unique in its ticket. Path and line are null when the reviewer named none.</summary>
public sealed record AiReviewNote(string Id, string? Path, int? Line, string Body);

/// <summary>Puts the findings of the AI review next to the comments of the user and of the pull request.</summary>
public interface IReviewNotes
{
    /// <param name="open">New and still open findings. A comment that the user resolved stays resolved.</param>
    /// <param name="settled">Ids of findings that the reviewer no longer sees as a problem.</param>
    Task ImportAsync(string ticketId, IReadOnlyList<AiReviewNote> open, IReadOnlyList<string> settled, CancellationToken ct = default);
}
