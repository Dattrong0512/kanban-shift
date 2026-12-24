using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>What test protection found in the workspace right now (D35).</summary>
public static class TestProtectionStatus
{
    /// <summary>The project does not protect existing tests.</summary>
    public const string Off = "off";

    /// <summary>No existing test differs from the ticket's base.</summary>
    public const string Clean = "clean";

    public const string NeedsApproval = "needsApproval";
    public const string Approved = "approved";

    /// <summary>The ticket's base is not known, so KanbanShift cannot tell whether existing tests changed. Never shown as safe.</summary>
    public const string Unknown = "unknown";
}

/// <param name="Hash">Identifies exactly these changes. An approval counts for this value only.</param>
/// <param name="ApprovedSource">user, or testUpdate when the change follows from an outdated test the user let the agent update.</param>
public sealed record TestChangesDto(string Status, string? BaseSha, string? Hash, IReadOnlyList<TestFileChange> Files, string? ApprovedSource);

public sealed record TestChangesRequestDto(string? Hash);

/// <summary>Action: fixCode (the tests are right) or updateTest (the expected behaviour changed). ResultId is the run the user looked at.</summary>
public sealed record TestDecisionRequest(string? Action, string? ResultId);

/// <summary>Sets the cause of one test, or of a command that left no report.</summary>
public sealed record TestCauseRequest(string? ResultId, string? CaseId, string? CommandName, string? Cause);

/// <summary><paramref name="Current"/> is false once the code or the ticket changed after the user confirmed.</summary>
public sealed record CriterionConfirmationDto(string CriterionId, int TicketVersion, long ConfirmedAt, bool Current);

/// <param name="Fingerprint">The code as it is now. Send it back when confirming, so a confirmation never covers code the user did not see.</param>
public sealed record AcceptanceStateDto(string? Fingerprint, int TicketVersion, IReadOnlyList<CriterionConfirmationDto> Confirmations);

public sealed record ConfirmCriterionRequest(bool Confirmed, string? Fingerprint, int TicketVersion);
