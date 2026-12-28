using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;

namespace KanbanShift.Modules.Workflow.Contracts;

/// <summary>Board columns. Serialized camelCase: backlog, explain, plan, implement, testing, codeReview, done.</summary>
public enum Column
{
    Backlog,
    Explain,
    Plan,
    Implement,
    Testing,
    CodeReview,
    Done,
}

/// <summary>Where a ticket is inside its column. Agent approvals are shown from the session, not as a workflow substate.</summary>
public enum Substate
{
    Idle,
    Running,
    AwaitingUser,
    Blocked,
    Interrupted,
}

/// <summary>Stable reason codes for AwaitingUser / Blocked / Interrupted.</summary>
public static class WorkflowReasons
{
    public const string ConfirmAc = "confirmAc";
    public const string ManualChanges = "manualChanges";
    public const string InvalidStructuredOutput = "invalidStructuredOutput";
    public const string RetryBudgetExhausted = "retryBudgetExhausted";
    public const string StepFailed = "stepFailed";
    public const string ProviderUnavailable = "providerUnavailable";

    /// <summary>D5: the provider sign-in expired; sign in again and retry.</summary>
    public const string AuthExpired = "authExpired";

    /// <summary>D5: the subscription's usage limit was reached; the user retries after the reset.</summary>
    public const string RateLimited = "rateLimited";

    /// <summary>D5: the provider refused the account (policy); never switched to API billing automatically.</summary>
    public const string ProviderPolicy = "providerPolicy";
    public const string TicketBusy = "ticketBusy";
    public const string NoVerificationCommands = "noVerificationCommands";
    public const string VerificationError = "verificationError";
    public const string VerificationStale = "verificationStale";
    public const string TestsFailed = "testsFailed";

    /// <summary>D35: existing tests were changed, renamed or deleted; the user reads the changes and decides.</summary>
    public const string TestProtection = "testProtection";

    /// <summary>D35: a test expects behaviour that the ticket changes; the user decides whether the test or the code changes.</summary>
    public const string TestOutdated = "testOutdated";

    /// <summary>D35: nobody could tell why the tests failed.</summary>
    public const string TestCauseUnknown = "testCauseUnknown";

    /// <summary>D35: the computer, not the code, stopped the tests (missing browser, port in use).</summary>
    public const string TestEnvironment = "testEnvironment";
    public const string TestEvidenceStale = "testEvidenceStale";
    public const string ReviewInvalid = "reviewInvalid";

    /// <summary>D37: the code review passed, and Z3 checks the rules. Nobody has to do anything.</summary>
    public const string FormalRunning = "formalRunning";

    /// <summary>D37: the code review passed, but the rules are broken, could not be checked, or there are none. The user decides.</summary>
    public const string FormalDecision = "formalDecision";

    /// <summary>D38: one of several reviewers failed. A review never passes with fewer reviewers than the user chose.</summary>
    public const string ReviewerFailed = "reviewerFailed";
    public const string TicketChanged = "ticketChanged";
    public const string ReviewQuestion = "reviewQuestion";
    /// <summary>D11: the plan is ready; the user approves it before any code changes.</summary>
    public const string ApproveImplementation = "approveImplementation";
    public const string BranchChanged = "branch_changed";
    public const string Cancelled = "cancelled";
    public const string AppRestarted = "appRestarted";

    /// <summary>D43: the user took over in the chat. The step starts again when the user resumes the workflow.</summary>
    public const string PausedForChat = "pausedForChat";
}

public sealed record RetryBudgetDto(int TestingUsed, int CodeReviewUsed, int ImplementationUsed, RetryLimits Limits);

/// <summary>D11 defaults; a rejection loop beyond the limit blocks the ticket until a human starts a new revision.</summary>
public sealed record RetryLimits(int Testing = 3, int CodeReview = 3, int Implementation = 5);

public sealed record StepRunDto(
    string Id,
    Column Step,
    int Attempt,
    int Revision,
    int TicketVersion,
    int? PlanVersion,
    string Status,
    string? SessionId,
    string? Note,
    string? OutcomeCode,
    string? OutcomeDetail,
    long StartedAt,
    long? EndedAt)
{
    /// <summary>Findings this run had to answer (Plan/Implement) or re-check (reviews), with the producer's response when known.</summary>
    public IReadOnlyList<FindingThreadDto> OpenFindings { get; init; } = [];

    /// <summary>Plan/Implement: the producer's answer per finding id (fixed / wont_fix).</summary>
    public IReadOnlyList<FindingResponseDto> FindingResponses { get; init; } = [];
}

/// <summary>The user's own text that started a step. Action: changeCode | changeScope | drag.</summary>
public sealed record UserRequestDto(string StepRunId, string Action, string Text, long At);

/// <summary>Producer → reviewer: what happened to one finding. Status: fixed | wont_fix.</summary>
public sealed record FindingResponseDto(string Id, string Status, string Note);

/// <summary>Reviewer → gate: the re-check of an earlier finding. Status: resolved | still_open | accepted. Carries the finding so it stays readable.</summary>
public sealed record FindingFollowupDto(string Id, string Status, string Note, string Severity, string Title, string Detail, string? File, int? Line)
{
    /// <summary>D38: the names of the reviewers who first reported the finding. Null with one reviewer and for older reviews.</summary>
    public IReadOnlyList<string>? Reviewers { get; init; }
}

/// <summary>An open finding and the producer's latest response to it.</summary>
public sealed record FindingThreadDto(ReviewFindingDto Finding, FindingResponseDto? Response);

/// <summary>Something only the user can decide: a reviewer question, or the two agents disagreeing on a finding.</summary>
public sealed record ReviewQuestionDto(string Id, string Kind, string Text)
{
    /// <summary>How the user answers: one of <see cref="QuestionFormats"/>. Reviews stored before formats existed stay free text.</summary>
    public string Format { get; init; } = QuestionFormats.Text;

    public IReadOnlyList<QuestionOptionDto> Options { get; init; } = [];

    /// <summary>The user may write their own answer instead of, or next to, the options.</summary>
    public bool AllowOther { get; init; }

    /// <summary>Selection limits of <see cref="QuestionFormats.Multiple"/>.</summary>
    public int MinChoices { get; init; } = 1;

    public int? MaxChoices { get; init; }

    /// <summary>Why the reviewer asks, shown under the question.</summary>
    public string? Rationale { get; init; }
}

public static class QuestionFormats
{
    public const string Text = "text";
    public const string YesNo = "yesNo";
    public const string SingleChoice = "single";
    public const string Multiple = "multiple";
    public const string Select = "select";
}

/// <summary>One choice. The id is stable within its question; an exclusive choice cannot be combined with another one.</summary>
public sealed record QuestionOptionDto(string Id, string Label, string? Detail = null, bool Recommended = false, bool Exclusive = false);

/// <summary>Answer is the user's own text (may be empty when options were picked). Once validated it holds the full readable answer.</summary>
public sealed record ReviewAnswerDto(string FindingId, string Answer, IReadOnlyList<string>? OptionIds = null);

/// <summary>Implement: also allow one implementation of the revised plan. It needs <paramref name="Target"/>.</summary>
public sealed record AnswerReviewRequest(IReadOnlyList<ReviewAnswerDto>? Answers, bool Implement = false, AnswerTargetDto? Target = null);

/// <summary>What the user was looking at when answering; a mismatch means the answer is stale and is refused.</summary>
public sealed record AnswerTargetDto(int TicketVersion, int Revision, int PlanVersion, string ReviewId);

public sealed record AcItemDto(string Key, string Text);

public sealed record WorkflowAcDto(int TicketVersion, string Source, string Status, IReadOnlyList<AcItemDto> Items);

public sealed record ExplainResultDto(
    string Id,
    string StepRunId,
    int TicketVersion,
    int Revision,
    string Summary,
    IReadOnlyList<string> Questions,
    IReadOnlyList<string> Notes,
    long CreatedAt);

public sealed record PlanDto(string Id, int Version, int TicketVersion, string Markdown, IReadOnlyList<PlanAcMappingDto> AcMapping, string Hash,
    string Status, string CreatedBy, long CreatedAt, long? ApprovedAt)
{
    /// <summary>When the user approved this version; null while it waits for that, or when approval is turned off.</summary>
    public long? UserApprovedAt { get; init; }
}

public sealed record PlanAcMappingDto(string CriterionId, string Approach);

public sealed record ReviewFindingDto(string Id, string Severity, string? File, int? Line, string Title, string Detail)
{
    /// <summary>
    /// D38: the names of the reviewers who reported it, when several reviewed the same code. Null with one reviewer and for older reviews.
    /// KanbanShift sets it; an agent never does.
    /// </summary>
    public IReadOnlyList<string>? Reviewers { get; init; }
}

public sealed record ReviewAcResultDto(string CriterionId, string Status, string Evidence);

public sealed record ReviewResultDto(
    string Id,
    string Kind,
    int Revision,
    int TicketVersion,
    int? PlanVersion,
    string? AiVerdict,
    string Effective,
    string? Summary,
    IReadOnlyList<ReviewFindingDto> Findings,
    IReadOnlyList<ReviewAcResultDto> AcceptanceCriteria,
    IReadOnlyList<string> GateProblems,
    long CreatedAt)
{
    /// <summary>Finding ids the user ticked as resolved. Tracking only: never changes the gate (D11).</summary>
    public IReadOnlyList<string> Resolved { get; init; } = [];

    /// <summary>The reviewer's re-check of the previous review's open findings.</summary>
    public IReadOnlyList<FindingFollowupDto> Followups { get; init; } = [];

    /// <summary>Questions for the user; while unanswered the ticket waits (reason reviewQuestion).</summary>
    public IReadOnlyList<ReviewQuestionDto> Questions { get; init; } = [];

    /// <summary>The user's answers, null until answered.</summary>
    public IReadOnlyList<ReviewAnswerDto>? Answers { get; init; }

    /// <summary>The review's step run (its openFindings carry the producer's responses the reviewer re-checked).</summary>
    public string? StepRunId { get; init; }
}

public sealed record VerificationCommandDto(string Id, string Name, string Command, string Cwd, int TimeoutSeconds, bool Required, string Source,
    string Status)
{
    /// <summary>A JUnit XML or TRX report this command writes: a path or pattern below its folder. Not part of the config hash.</summary>
    public string? ReportPath { get; init; }
}

public sealed record VerificationCommandRequest(string Name, string Command, string? Cwd, int? TimeoutSeconds, bool? Required, string? ReportPath = null);

public sealed record TestCommandResultDto(string Name, string Command, bool Required, int? ExitCode, bool TimedOut, long DurationMs, string Output)
{
    /// <summary>Totals and notes of the report this command left, or null without one.</summary>
    public TestSummaryDto? Tests { get; init; }

    /// <summary>One of <see cref="TestCauses"/> for a failed command that left no single tests.</summary>
    public string? Cause { get; init; }

    public string? CauseDetail { get; init; }

    /// <summary>rule, agent or user.</summary>
    public string? CauseSource { get; init; }
}

public sealed record TestResultDto(string Id, int Revision, string Status, string? Detail, string? FingerprintStart, string? FingerprintEnd,
    long StartedAt, long? EndedAt, IReadOnlyList<TestCommandResultDto> Commands)
{
    /// <summary>1 for the ticket's first run, counting every run.</summary>
    public int RunNumber { get; init; }

    /// <summary>
    /// The most important tests of the latest finished run (failed first, long text cut). Empty for older runs and without a report.
    /// All tests: <c>GET /tickets/{id}/workflow/tests/{resultId}/cases</c>.
    /// </summary>
    public IReadOnlyList<TestCaseDto> Cases { get; init; } = [];

    /// <summary>Files of the run as a whole. Files of a single test come with that test's details.</summary>
    public IReadOnlyList<TestEvidenceDto> Evidence { get; init; } = [];

    /// <summary>One of <see cref="TestCauses"/> for a failed or blocked run that was classified.</summary>
    public string? Cause { get; init; }

    public string? CauseDetail { get; init; }

    /// <summary>rule, agent or user.</summary>
    public string? CauseSource { get; init; }
}

public sealed record WorkflowDto(
    string TicketId,
    string ProjectId,
    Column Column,
    Substate Substate,
    string? Reason,
    string? Detail,
    int Revision,
    RetryBudgetDto Budget,
    string? WorkspacePath,
    WorkspaceMode? WorkspaceMode,
    string? Branch,
    ProviderKind? CodeProvider,
    ProviderKind? ReviewProvider,
    IReadOnlyList<StepRunDto> Steps,
    WorkflowAcDto? AcceptanceCriteria,
    PlanDto? Plan,
    IReadOnlyList<ReviewResultDto> Reviews,
    IReadOnlyList<string> AllowedActions)
{
    /// <summary>What the user asked the workflow for, newest first. <see cref="Steps"/> holds only the latest run of each step.</summary>
    public IReadOnlyList<UserRequestDto> Requests { get; init; } = [];

    public IReadOnlyList<TestResultDto> Tests { get; init; } = [];

    public ExplainResultDto? Explain { get; init; }

    /// <summary>D26: earlier steps that the user chose to skip. A Done ticket with skipped steps is not verified.</summary>
    public IReadOnlyList<Column> SkippedSteps { get; init; } = [];

    public bool SignInRestored { get; init; }

    /// <summary>D17: why the running step has not started yet (<see cref="WorkflowWaiting"/>), or null.</summary>
    public string? Waiting { get; init; }

    public string? WaitingDetail { get; init; }

    /// <summary>D11: why the plan being written goes straight to code ("answer" or "autoUpdate"), or null.</summary>
    public string? ImplementAfterReview { get; init; }
    /// <summary>D23: a newer ticket version that waits until it is applied; the work above belongs to an older one.</summary>
    public int? PendingTicketVersion { get; init; }

    /// <summary>Persisted base branch and commit SHA resolved when the ticket started (null for pre-0038 tickets).</summary>
    public string? BaseBranch { get; init; }

    public string? BaseSha { get; init; }

    public string? CodeModel { get; init; }

    public string? CodeEffort { get; init; }

    public string? ReviewModel { get; init; }

    public string? ReviewEffort { get; init; }

    /// <summary>D38: the agents besides the Lead and the reviewer: the ticket's own, or the project's default before the ticket starts.</summary>
    public TeamDto? Team { get; init; }

    /// <summary>D39: the ticket's Lead, or null before the ticket is set up.</summary>
    public LeadDto? Lead { get; init; }

    /// <summary>D38: the latest run of this revision that used several agents, or null.</summary>
    public TeamRunDto? TeamRun { get; init; }
}

/// <summary>BeforeTicketStart (D26/D29): where the agent works and which providers run the code and review steps (snapshot).</summary>
/// <summary>What the Start form would create (BeforeTicketStart preview); nothing is created.</summary>
public sealed record StartPreviewRequest(WorkspaceMode WorkspaceMode, string? BaseBranch, bool ReuseExisting, string? BranchName = null);

public sealed record StartTicketRequest(
    WorkspaceMode WorkspaceMode,
    string? BaseBranch,
    bool ReuseExisting,
    ProviderKind CodeProvider,
    string? CodeProfileId,
    ProviderKind? ReviewProvider,
    string? ReviewProfileId,
    string? CodeModel = null,
    string? CodeEffort = null,
    string? ReviewModel = null,
    string? ReviewEffort = null,
    string? BranchName = null,
    bool OpenTerminal = false,
    Column? TargetColumn = null)
{
    /// <summary>D26: the user confirmed that the steps before <see cref="TargetColumn"/> are skipped.</summary>
    public bool Skip { get; init; }

    /// <summary>D38: the ticket's team. Null: the default team of the project. A team without any choice means a single agent.</summary>
    public TeamDto? Team { get; init; }
}

public sealed class WorkflowException(string code, string message, string? detail = null) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>Extra output for the user (e.g. what a failing pre-commit hook printed), already redacted.</summary>
    public string? Detail { get; } = detail;
}

public static class WorkflowEvents
{
    /// <summary>{ticketId, column, substate, reason, revision} on the project and ticket groups; the Tickets module mirrors the column.</summary>
    public const string Changed = "WorkflowChanged";

    /// <summary>{ticketId, delivery} when the Git delivery status of a ticket's workspace changes (D26, information only).</summary>
    public const string DeliveryChanged = "WorkflowDeliveryChanged";

    /// <summary>{ticketId, waiting, waitingDetail} when a running step starts or stops waiting for a slot or its workspace (D17).</summary>
    public const string WaitingChanged = "WorkflowWaitingChanged";

    /// <summary>
    /// D38: {ticketId, stepRunId} when an agent of a team run starts or ends, when the run enters another phase, or when the ticket's team changes
    /// (then without a stepRunId). It never replaces <see cref="Changed"/>: other modules act on that one.
    /// </summary>
    public const string TeamChanged = "WorkflowTeamChanged";

    /// <summary>D45: {ticketId} when a question to the Lead, or a change it proposed, enters another state.</summary>
    public const string LeadChatChanged = "WorkflowLeadChatChanged";
}

/// <summary>D17 reasons a running step has not started yet.</summary>
public static class WorkflowWaiting
{
    public const string VerificationSlot = "verificationSlot";
    public const string WorkspaceBusy = "workspaceBusy";
    public const string SubscriptionLimit = "subscriptionLimit";
    public const string AgentSlot = "agentSlot";

    /// <summary>D43: a chat works in the workspace. The step starts when it is done.</summary>
    public const string Chat = "chat";

    /// <summary>D8: the agent is still answering the user's question about the plan; the step starts right after.</summary>
    public const string UserQuestion = "userQuestion";
}

/// <summary>Public facade of the Workflow module (M5).</summary>
/// <summary>UI guidelines: what a board card shows about the ticket's workflow (one query per project, not per card).</summary>
public sealed record WorkflowCardDto(
    string TicketId,
    Column Column,
    Substate Substate,
    string? Reason,
    int Revision,
    string? Branch,
    ProviderKind? CodeProvider,
    string? LastTest,
    string? LastCodeReview,
    long UpdatedAt)
{
    public bool SignInRestored { get; init; }

    /// <summary>D26: earlier steps that the user chose to skip.</summary>
    public IReadOnlyList<Column> SkippedSteps { get; init; } = [];

    /// <summary>worktree, localBranch, or null before the ticket starts.</summary>
    public string? WorkspaceMode { get; init; }

    /// <summary>D26 Git delivery status: uncommitted, committed, pushed, or null (not checked / nothing to deliver).</summary>
    public string? Delivery { get; init; }

    /// <summary>D17: why the running step has not started yet (<see cref="WorkflowWaiting"/>), or null.</summary>
    public string? Waiting { get; init; }

    public string? WaitingDetail { get; init; }

    public string? CodeModel { get; init; }

    public string? CodeEffort { get; init; }

    public ProviderKind? ReviewProvider { get; init; }

    public string? ReviewModel { get; init; }

    public string? ReviewEffort { get; init; }
}

public sealed record DeliveryTextDto(string CommitMessage, string Description);

/// <summary>A changed file of the ticket's workspace; <paramref name="Kind"/> is staged, unstaged, untracked or conflicted.</summary>
public sealed record DeliveryFileDto(string Path, string Kind, string? OriginalPath = null);

/// <summary>
/// D26 Git delivery of a ticket's workspace: what can be committed, what Push would do, and the deterministic commit message and
/// PR description (no LLM). Commit and Push are always the user's click.
/// </summary>
public sealed record DeliveryDto(
    string? Status,
    string WorkspacePath,
    string? Branch,
    IReadOnlyList<DeliveryFileDto> Files,
    string? Upstream,
    int CommitsToPush,
    string? PushCommand,
    IReadOnlyList<string> SecretWarnings,
    string? PushProblem,
    bool StepRunning,
    string CommitMessage,
    string PrDescription)
{
    /// <summary>Deterministic digest of the reviewed push preview; binds secret acknowledgement to this exact state.</summary>
    public string? PreviewToken { get; init; }

    /// <summary>True when outgoing commits could not be scanned for secrets.</summary>
    public bool SecretScanFailed { get; init; }
}

public sealed record DeliveryCommitRequest(string? Message, IReadOnlyList<string>? Paths, bool StagedOnly = false);

public sealed record DeliveryStageRequest(IReadOnlyList<string>? Paths);

public sealed record DeliveryPushRequest(bool AcknowledgeSecrets, string? PreviewToken = null);

public sealed record CleanupTicketWorkspaceRequest(bool DeleteBranch = true);

public sealed record MergeTicketRequest(bool CleanupAfterMerge = false, bool DeleteBranch = true, string? PreviewToken = null, string? SourceBranch = null);

public sealed record DeliverySyncRequest(string? BaseBranch = null, string? Strategy = null, bool FetchFirst = false, bool? Fetch = null);

public sealed record DeliveryRevertRequest(string? Sha);

/// <summary>Result of Commit or Push: the new delivery state plus the commit sha and what git/hooks printed.</summary>
public sealed record DeliveryResultDto(DeliveryDto Delivery, string? Sha, string Output);

public sealed record FindingMarkRequest(bool Resolved);

/// <summary>D37: why the formal verification does not apply to this code.</summary>
public sealed record WaiveFormalRequest(string? Reason);

/// <summary>The agents that new tickets of a project start with. Models and efforts are empty until the user saves them in Settings.</summary>
public sealed record ProjectWorkflowDefaultsDto(
    ProviderKind CodeProvider,
    string? CodeProfileId,
    ProviderKind? ReviewProvider,
    string? ReviewProfileId,
    string? CodeModel = null,
    string? CodeEffort = null,
    string? ReviewModel = null,
    string? ReviewEffort = null)
{
    /// <summary>The user saved these in Settings, so the choices of a ticket do not replace them. Otherwise the last start sets the providers.</summary>
    public bool Saved { get; init; }
}

/// <summary>Per-project workflow options the user controls in Settings.</summary>
public sealed record ProjectWorkflowSettingsDto(bool RequirePlanApproval = true)
{
    /// <summary>D34: one of <see cref="EvidenceModes"/>.</summary>
    public string EvidenceMode { get; init; } = EvidenceModes.All;

    /// <summary>D34: existing tests that were changed, renamed or deleted need the user's approval before the tests run.</summary>
    public bool ProtectTests { get; init; } = true;

    /// <summary>D34: failures caused by the code go back to Implement without asking.</summary>
    public bool AutoFix { get; init; } = true;
}

public interface IWorkflow
{
    Task RunIdleStepAsync(string ticketId, CancellationToken ct = default);

    Task<WorkflowDto?> GetAsync(string ticketId, CancellationToken ct = default);

    Task<IReadOnlyList<WorkflowCardDto>> ListCardsAsync(string projectId, CancellationToken ct = default);

    Task<ProjectWorkflowDefaultsDto?> GetProjectDefaultsAsync(string projectId, CancellationToken ct = default) =>
        Task.FromResult<ProjectWorkflowDefaultsDto?>(null);

    /// <summary>D40: the facts that the agents of a ticket share, rules first.</summary>
    Task<IReadOnlyList<ContextEntryDto>> GetSharedContextAsync(string ticketId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContextEntryDto>>([]);

    /// <summary>D26: the prepared commit message and pull request description of a ticket.</summary>
    Task<DeliveryTextDto?> GetDeliveryTextAsync(string ticketId, CancellationToken ct = default) =>
        Task.FromResult<DeliveryTextDto?>(null);
}
