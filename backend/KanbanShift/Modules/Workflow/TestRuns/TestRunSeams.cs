using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>One verification run (D10). <paramref name="EvidenceRoot"/> is outside every workspace, so evidence never changes a fingerprint.</summary>
internal sealed record TestRunContext(
    string ResultId,
    string ProjectId,
    string TicketId,
    int Revision,
    int TicketVersion,
    string Workspace,
    string? BaseSha,
    string? Fingerprint,
    string EvidenceRoot,
    ProjectWorkflowSettingsDto Settings)
{
    /// <summary>D35: asks a read-only agent about the described failures. Null when no agent can run. Throws only when the run was cancelled.</summary>
    public Func<string, CancellationToken, Task<AgentAnswer>>? AskAgent { get; init; }
}

/// <summary>What really runs for an approved command: the same command, optionally with reporter options and variables.</summary>
internal sealed record PreparedTestCommand(string CommandLine, IReadOnlyDictionary<string, string>? Environment, string EvidenceDirectory)
{
    /// <summary>Which report to read afterwards; null when the command runs without one.</summary>
    public ReportPlan? Report { get; init; }

    /// <summary>Why the command runs without evidence, in plain words.</summary>
    public string? Note { get; init; }
}

internal sealed record TestCaseRecord(TestCaseDto Case, IReadOnlyList<TestEvidenceRecord> Evidence);

/// <summary><paramref name="RelativePath"/> is relative to the evidence root of all runs (<see cref="EvidencePaths"/>).</summary>
internal sealed record TestEvidenceRecord(string Kind, string Label, string RelativePath, string ContentType, long SizeBytes);

internal sealed record CollectedTests(IReadOnlyList<TestCaseRecord> Cases, IReadOnlyList<TestEvidenceRecord> RunEvidence)
{
    public static readonly CollectedTests Empty = new([], []);

    public TestSummaryDto? Summary { get; init; }

    /// <summary>
    /// The added options may be the reason for a failure (no test ran, or a test clashed with the recording). When the command failed,
    /// the approved command runs once more without them and only that result counts.
    /// </summary>
    public bool RunUnchanged { get; init; }
}

/// <summary>Adds machine-readable reports and evidence to a test command and reads them afterwards.</summary>
internal interface ITestRunCollector
{
    Task<PreparedTestCommand> PrepareAsync(TestRunContext run, VerificationCommandDto command, int index, CancellationToken ct);

    /// <summary>Must not throw for a missing or broken report: the exit code alone decides whether a command passed.</summary>
    Task<CollectedTests> CollectAsync(TestRunContext run, VerificationCommandDto command, PreparedTestCommand prepared, string output, CancellationToken ct);
}

/// <summary>One finished command as the triage sees it.</summary>
internal sealed record TriagedCommand(VerificationCommandDto Command, int? ExitCode, bool TimedOut, string Output, string? SpawnError);

internal sealed record CaseCause(string Cause, string? Detail, string Source);

/// <summary><paramref name="CaseCauses"/> is keyed by test case id.</summary>
internal sealed record TriageResult(StepOutcome Outcome, string? Cause, string? CauseDetail, IReadOnlyDictionary<string, CaseCause> CaseCauses)
{
    /// <summary>rule, agent or user, for <see cref="Cause"/>.</summary>
    public string? CauseSource { get; init; }

    /// <summary>Causes of failed commands that left no single tests, by command name.</summary>
    public IReadOnlyDictionary<string, CaseCause> CommandCauses { get; init; } = new Dictionary<string, CaseCause>();
}

/// <summary>Decides what a failed run leads to: automatic fix, a question for the user, or an environment error.</summary>
internal interface ITestFailureTriage
{
    /// <summary>Called for failed and blocked runs only. It may never return a passed outcome.</summary>
    Task<TriageResult> TriageAsync(TestRunContext run, IReadOnlyList<TriagedCommand> commands, IReadOnlyList<TestCaseDto> cases, StepOutcome judged,
        CancellationToken ct);
}
