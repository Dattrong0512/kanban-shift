using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>Retry loops used in the current workflow revision (D11, D27). A new human revision starts from zero.</summary>
internal sealed record Budget(int Testing, int CodeReview, int Implementation)
{
    public static readonly Budget Fresh = new(0, 0, 0);
}

/// <summary>
/// D11: the user's standing permission to implement the next plan without a second approval. It covers one run of one ticket version and one
/// revision. It lives only while Plan runs; anything else that happens on the way clears it.
/// </summary>
internal sealed record ImplementPermission(string Source, int TicketVersion, int Revision)
{
    /// <summary>The user pressed "Answer &amp; implement" (<see cref="AnswerCommand"/>).</summary>
    public const string Answer = "answer";

    /// <summary>The user let the ticket watcher apply requirement updates to the code (<see cref="AutoPlanCommand"/>).</summary>
    public const string AutoUpdate = "autoUpdate";
}

/// <param name="PendingTicketVersion">D23: a new ticket version that arrived while a step was running; applied at the next step boundary.</param>
/// <param name="Implement">D11: set while a plan that may go straight to code is being written.</param>
/// <param name="Skipped">D26: earlier steps that the user chose to skip.</param>
internal sealed record WorkflowState(
    Column Column,
    Substate Substate,
    string? Reason,
    string? Detail,
    int Revision,
    Budget Used,
    int InvalidRetries,
    int? PendingTicketVersion = null, int? AutoVersion = null, ImplementPermission? Implement = null, SkippedSteps Skipped = SkippedSteps.None)
{
    public static readonly WorkflowState New = new(Column.Backlog, Substate.Idle, null, null, 1, Budget.Fresh, 0);

    public WorkflowState To(Column column, Substate substate, string? reason = null, string? detail = null) =>
        this with
        {
            Column = column,
            Substate = substate,
            Reason = reason,
            Detail = detail,
            Skipped = Skipped.Before(column),

            // The one place that ends a permission: it lives only while its own plan is written.
            Implement = column == Column.Plan && substate == Substate.Running && PendingTicketVersion is null
                && Implement?.Revision == Revision ? Implement : null,
        };
}

/// <summary>How a step ended, as judged by the engine (structured output validated, gates evaluated).</summary>
internal enum OutcomeKind
{
    /// <summary>Step done / gate passed / tests passed with a stable fingerprint.</summary>
    Passed,

    /// <summary>Review changes_requested or gate failed / tests failed: a retry loop back to the producing step.</summary>
    Rejected,

    /// <summary>Explain found no AC in Jira and proposed some: the user must confirm (D30).</summary>
    NeedsAcConfirmation,

    /// <summary>A review raised questions only the user can answer (or the agents disagree on a finding): wait for the answers.</summary>
    NeedsAnswer,

    /// <summary>D35: only the user can say how to go on after failed tests or changed test files. Code = the waiting reason.</summary>
    NeedsDecision,

    /// <summary>D37: the review passed, but Done also needs the formal verification. Code = the waiting reason.</summary>
    NeedsProof,

    /// <summary>Structured output missing or invalid: retried once, then Blocked (D11).</summary>
    Invalid,

    /// <summary>D5: transient auth failure while the CLI still reports signed in; retry in-place without flashing Blocked.</summary>
    AuthRetry,

    /// <summary>The step could not run or produce a result through no fault of the code (provider, verification setup…).</summary>
    Blocked,

    /// <summary>The session failed or was lost.</summary>
    Failed,

    /// <summary>The session was interrupted (app restart, user stop).</summary>
    Interrupted,
}

internal sealed record StepOutcome(OutcomeKind Kind, string? Code = null, string? Detail = null);

internal abstract record WorkflowCommand;

internal sealed record StartCommand(bool OpenTerminal = false, Column? TargetColumn = null, bool Skip = false) : WorkflowCommand;

internal sealed record StepCompletedCommand(Column Step, int Revision, StepOutcome Outcome, string? RunId = null) : WorkflowCommand;

internal sealed record ConfirmAcCommand : WorkflowCommand;

internal sealed record RetryCommand : WorkflowCommand;

/// <summary>D43: goes on after the user took over. Unchanged code keeps its results; changed code is tested and reviewed again.</summary>
internal sealed record ResumeCommand(bool CodeChanged, string? Note = null) : WorkflowCommand;

internal sealed record RunStepCommand(bool HandBack = false) : WorkflowCommand;

internal sealed record CancelCommand : WorkflowCommand;

/// <summary>D8: Change code (→ Implement) or Change scope (→ Plan); always a new human revision.</summary>
internal sealed record ReworkCommand(bool Scope, string Note) : WorkflowCommand;

/// <summary>Note: the user's answers to the Explain questions, sent along with Move to Plan.</summary>
/// <param name="Skip">D26: the user confirmed that the steps in between are skipped.</param>
internal sealed record DragCommand(Column Target, string? Note = null, bool Skip = false) : WorkflowCommand;

internal sealed record RunTestsCommand : WorkflowCommand;

/// <summary>D7: the fingerprint changed while no agent was writing.</summary>
internal sealed record ManualChangesCommand : WorkflowCommand;

/// <summary>D23/D27: the imported requirement changed (new ticket version).</summary>
internal sealed record TicketChangedCommand(int Version) : WorkflowCommand;

/// <summary>D23: the user applies the newest ticket version (Apply update).</summary>
internal sealed record ContinueCommand : WorkflowCommand;

/// <summary>
/// D23: the ticket watcher plans again for a new ticket version. <paramref name="Implement"/> is the one way to grant
/// <see cref="ImplementPermission.AutoUpdate"/>: set it only when the user opted in to automatic code changes for this ticket. The plan then
/// follows the same path as "Answer &amp; implement": Plan, then Implement without a second approval.
/// </summary>
internal sealed record AutoPlanCommand(int Version, bool Implement = false) : WorkflowCommand;
internal sealed record ApproveImplementationCommand : WorkflowCommand;

/// <summary>D7: after manual changes the workspace is back to the code that passed tests and review.</summary>
/// <param name="Proof">D37: why the ticket cannot be Done yet; null when it can.</param>
internal sealed record ManualRevertCommand(StepOutcome? Proof = null) : WorkflowCommand;

/// <summary>D16: the user saved an edited plan (a new version): it waits for the user's approval.</summary>
internal sealed record PlanEditedCommand : WorkflowCommand;

/// <summary>D11: the user answered the review's questions; the producing step runs again with the review feedback (no retry budget spent).</summary>
/// <param name="ImplementFor">"Answer &amp; implement": the ticket version the user allowed code changes for; null for a plain answer.</param>
internal sealed record AnswerCommand(string Note, int? ImplementFor = null) : WorkflowCommand;

/// <summary>D35: the user accepted the changes to existing tests; the tests run now.</summary>
internal sealed record ApproveTestChangesCommand : WorkflowCommand;

/// <summary>D35: the user chose how the agent goes on after a failed run or refused test changes. Costs no retry budget.</summary>
internal sealed record FixTestsCommand(string Note) : WorkflowCommand;

/// <summary>D35: the user corrected a cause. The ticket shows the new reason; nothing starts by itself.</summary>
internal sealed record TestCauseChangedCommand(StepOutcome Outcome) : WorkflowCommand;

/// <summary>D37: what the formal verification says now, for a ticket whose code review passed.</summary>
internal sealed record FormalSettledCommand(StepOutcome Outcome) : WorkflowCommand;

internal abstract record WorkflowEffect;

/// <summary>Start an agent step (or verification for Testing) for the state's revision. Note = what to fix / rework text.</summary>
internal sealed record StartStepEffect(Column Step, string? Note = null) : WorkflowEffect;

/// <summary>Stop whatever step is running (its session is cancelled, its step run marked cancelled/superseded).</summary>
internal sealed record StopStepEffect(string Status) : WorkflowEffect;

/// <summary>D7: test and review results no longer describe the workspace.</summary>
internal sealed record InvalidateResultsEffect : WorkflowEffect;

internal sealed record Decision(WorkflowState State, IReadOnlyList<WorkflowEffect> Effects, bool Changed = true, string? Error = null, string? ErrorMessage = null)
{
    public static Decision Reject(WorkflowState state, string code, string message) => new(state, [], false, code, message);

    public static Decision Ignore(WorkflowState state) => new(state, [], false);
}

/// <summary>Gate data the decider needs but cannot compute (read by the engine inside the command transaction).</summary>
internal sealed record DecideContext(bool HasConfirmedAc, RetryLimits Limits, bool HasApprovedPlan = false, string? ActiveRunId = null, bool AllowZeroAc = false, bool IsConfigured = false, bool HasPassedExplain = false)
{
    public bool HasScope => HasConfirmedAc || AllowZeroAc;

    /// <summary>D26: a skipped Explain means there may be no confirmed criteria, and a skipped Plan that there may be no approved plan.</summary>
    public DecideContext Without(SkippedSteps skipped) => this with
    {
        AllowZeroAc = AllowZeroAc || skipped.Has(SkippedSteps.Explain),
        HasApprovedPlan = HasApprovedPlan || skipped.Has(SkippedSteps.Plan),
        RequirePlanApproval = RequirePlanApproval && !skipped.Has(SkippedSteps.Plan),
    };

    /// <summary>D11: the project asks the user to approve every plan before code changes start.</summary>
    public bool RequirePlanApproval { get; init; }

    /// <summary>The user already approved the current plan version.</summary>
    public bool PlanApprovedByUser { get; init; }

    /// <summary>The imported ticket version.</summary>
    public int? TicketVersion { get; init; }

    /// <summary>The ticket version the latest Explain or Plan run worked from.</summary>
    public int? WorkVersion { get; init; }

    /// <summary>D23: Auto change code is on for this ticket right now.</summary>
    public bool AutoWrite { get; init; }

    /// <summary>D23: why an automatic update may not write in the workspace right now.</summary>
    public string? AutoWriteProblem { get; init; }
}

/// <summary>
/// The workflow state machine as a pure function. No I/O: the engine loads the state and context, applies the decision
/// in one write transaction and runs the effects afterwards.
/// </summary>
internal static class WorkflowDecider
{
    private static readonly Column[] Order =
        [Column.Backlog, Column.Explain, Column.Plan, Column.Implement, Column.Testing, Column.CodeReview, Column.Done];

    /// <summary>What the user reads when the review, plan or ticket moved on while they were answering.</summary>
    public const string StaleAnswer = "This question changed since you opened it. Read the latest version, then answer again.";

    public static int Index(Column c) => Array.IndexOf(Order, c);

    public static Decision Decide(WorkflowState s, WorkflowCommand command, DecideContext ctx) => Apply(s, command, ctx.Without(s.Skipped));

    private static Decision Apply(WorkflowState s, WorkflowCommand command, DecideContext ctx) => command switch
    {
        RunStepCommand { HandBack: true } when HasUpdate(s) => Decision.Ignore(s),
        _ when HasUpdate(s) && BuildsOnActiveWork(command) =>
            Decision.Reject(s, "ticket_changed", "Jira has a newer version of this ticket. Apply the update first."),
        AutoPlanCommand auto => AutoPlan(s, auto, ctx),
        ApproveImplementationCommand when s is
        {
            Column: Column.Plan, Substate: Substate.AwaitingUser,
            Reason: WorkflowReasons.ApproveImplementation
        } => RequirePlanForImplement(s, ctx) ?? Run(s with { AutoVersion = null }, Column.Implement),
        ApproveImplementationCommand => Decision.Reject(s, "not_awaiting_approval", "This ticket is not waiting for plan approval."),
        ReworkCommand { Scope: false } when s.AutoVersion is not null => RejectUnapproved(s),
        StartCommand start => Start(s, start, ctx),
        StepCompletedCommand c => StepCompleted(s, c, ctx),
        ConfirmAcCommand => ConfirmAc(s),
        RetryCommand when IsPaused(s) => Resume(s, new ResumeCommand(CodeChanged: true), ctx),
        RetryCommand => Retry(s, ctx),
        ResumeCommand resume => Resume(s, resume, ctx),
        RunStepCommand run => RunStep(s, ctx, run.HandBack),
        CancelCommand => Cancel(s),
        ReworkCommand r => Rework(s, r, ctx),
        DragCommand d => Drag(s, d, ctx),
        RunTestsCommand => RunTests(s),
        ManualChangesCommand => ManualChanges(s),
        TicketChangedCommand t => TicketChanged(s, t.Version, ctx),
        ContinueCommand => Continue(s, ctx),
        ManualRevertCommand revert => ManualRevert(s, revert.Proof, ctx),
        PlanEditedCommand => PlanEdited(s, ctx),
        AnswerCommand a => Answer(s, a, ctx),
        FormalSettledCommand cmd => FormalSettled(s, cmd.Outcome, ctx),
        ApproveTestChangesCommand => s is { Column: Column.Testing, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.TestProtection }
            ? Run(s with { InvalidRetries = 0 }, Column.Testing)
            : Decision.Reject(s, "not_awaiting_test_changes", "This ticket is not waiting for a decision about changed tests."),
        FixTestsCommand fix => FixTests(s, fix, ctx),
        TestCauseChangedCommand changed => CauseChanged(s, changed.Outcome),
        _ => Decision.Reject(s, "unknown_command", "Unknown workflow command."),
    };

    /// <summary>Actions the UI may offer in this state (the decider still re-checks each one).</summary>
    public static IReadOnlyList<string> AllowedActions(WorkflowState s, bool hasConfirmedAc = false, bool hasApprovedPlan = false, bool hasPassedExplain = false,
        bool requirePlanApproval = false, bool planApprovedByUser = false)
    {
        hasConfirmedAc |= s.Skipped.Has(SkippedSteps.Explain);
        hasApprovedPlan |= s.Skipped.Has(SkippedSteps.Plan);
        requirePlanApproval &= !s.Skipped.Has(SkippedSteps.Plan);
        var actions = new List<string>();
        if (s.Column == Column.Backlog)
        {
            actions.Add("start");
            return actions;
        }

        if (s.Substate == Substate.Running)
        {
            actions.Add("cancel");
        }

        if (HasUpdate(s))
        {
            actions.Add("continue");
            return actions;
        }

        // Offer only what Decide accepts: a step without its criteria or plan would be refused.
        var open = StepGate(s, hasConfirmedAc, hasApprovedPlan) is null;
        if (open && s.Substate == Substate.Idle && s.Column is not (Column.Done or Column.Testing))
        {
            actions.Add("runStep");
        }

        if (s is { Column: Column.Explain, Substate: Substate.Idle } && hasConfirmedAc && hasPassedExplain)
        {
            actions.Add("startPlan");
        }

        if (open && IsPaused(s))
        {
            actions.Add("resume");
        }
        else if (open && s.Substate is Substate.Blocked or Substate.Interrupted && s.Reason != WorkflowReasons.RetryBudgetExhausted && s.Column != Column.Done)
        {
            actions.Add("retry");
        }

        if (s is { Column: Column.Explain, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.ConfirmAc })
        {
            actions.Add("confirmAc");
        }

        if (open && s is { Column: Column.Plan or Column.CodeReview, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.ReviewQuestion })
        {
            actions.Add("answer");
        }

        if (s.Column == Column.Done || (s.Column is Column.Testing or Column.CodeReview && s.Substate != Substate.Running))
        {
            actions.Add("runTests");
        }

        if (s is { Column: Column.Testing, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.TestProtection })
        {
            actions.Add("approveTestChanges");
        }

        if (WaitsForProof(s))
        {
            actions.Add("waiveFormal");
        }

        if (AwaitsTestDecision(s) && hasConfirmedAc && hasApprovedPlan)
        {
            actions.Add("fixTests");
        }

        if (IsAwaitingApproval(s))
        {
            if (hasConfirmedAc && hasApprovedPlan)
            {
                actions.Add("approveImplementation");
            }
        }
        else if (s.AutoVersion is null && !NeedsUserApproval(s, requirePlanApproval, planApprovedByUser)
            && hasConfirmedAc && hasApprovedPlan && (s.Column != Column.Explain || hasPassedExplain))
        {
            actions.Add("changeCode");
        }

        if (hasConfirmedAc && s.Column != Column.Explain)
        {
            actions.Add("changeScope");
        }

        return actions;
    }

    private static Decision Start(WorkflowState s, StartCommand cmd, DecideContext ctx)
    {
        if (s.Column != Column.Backlog)
        {
            return Decision.Reject(s, "already_started", "This ticket is already in the workflow.");
        }

        if (cmd is { Skip: true, TargetColumn: { } target0 } && target0 is not (Column.Backlog or Column.Explain))
        {
            var skipped = MoveForward(s, target0, null, skip: true, ctx);

            // The user works in the terminal first, so no step starts by itself.
            return cmd.OpenTerminal && skipped.Error is null && target0 != Column.Done
                ? new Decision(skipped.State.To(target0, Substate.Idle), [])
                : skipped;
        }

        if (cmd.OpenTerminal)
        {
            if (cmd.TargetColumn is { } col && col is not (Column.Backlog or Column.Done) && col != Column.Explain)
            {
                if (!ctx.HasPassedExplain)
                {
                    return Decision.Reject(s, "explain_required",
                        "A successful Explain for the current ticket version and revision is required before starting at a later column.");
                }

                if (StepGate(s.To(col, Substate.Idle), ctx.HasScope, ctx.HasApprovedPlan) is { } gated)
                {
                    return gated;
                }

                if (Index(col) >= Index(Column.Implement) && NeedsUserApproval(s, ctx.RequirePlanApproval, ctx.PlanApprovedByUser))
                {
                    return RejectUnapproved(s);
                }
            }

            var target = cmd.TargetColumn is { } validCol && validCol is not (Column.Backlog or Column.Done)
                ? validCol
                : Column.Explain;
            return new Decision(s.To(target, Substate.Idle) with { InvalidRetries = 0 }, []);
        }

        return new Decision(s.To(Column.Explain, Substate.Running) with { InvalidRetries = 0 }, [new StartStepEffect(Column.Explain)]);
    }

    private static Decision StepCompleted(WorkflowState s, StepCompletedCommand c, DecideContext ctx)
    {
        // D27: a completion from an older revision, a cancelled/superseded attempt, or a step that is no longer running changes nothing.
        if (c.Revision != s.Revision || c.Step != s.Column || s.Substate != Substate.Running)
        {
            return Decision.Ignore(s);
        }

        if (c.RunId is not null && !string.Equals(c.RunId, ctx.ActiveRunId, StringComparison.Ordinal))
        {
            return Decision.Ignore(s);
        }

        if (c.RunId is null && ctx.ActiveRunId is not null)
        {
            return Decision.Ignore(s);
        }

        var o = c.Outcome;

        // D23: a newer ticket version stops outdated work at the step boundary, unless this work already started from that version.
        if (s.PendingTicketVersion > (ctx.WorkVersion ?? 0))
        {
            // An automatic update builds on tested code, so what the agent just wrote is still tested before the ticket stops.
            return ctx.AutoWrite && s.Column == Column.Implement && o.Kind == OutcomeKind.Passed
                ? Run(s with { InvalidRetries = 0 }, Column.Testing)
                : Hold(s);
        }

        s = s with { PendingTicketVersion = null };
        switch (o.Kind)
        {
            case OutcomeKind.Failed:
                return new Decision(s.To(s.Column, Substate.Blocked, o.Code ?? WorkflowReasons.StepFailed, o.Detail), []);
            case OutcomeKind.Blocked:
                return new Decision(s.To(s.Column, Substate.Blocked, o.Code ?? WorkflowReasons.StepFailed, o.Detail), []);
            case OutcomeKind.Interrupted:
                return new Decision(s.To(s.Column, Substate.Interrupted, o.Code ?? WorkflowReasons.Cancelled, o.Detail), []);
            case OutcomeKind.Invalid:
                return s.InvalidRetries < 1
                    ? new Decision(s with { InvalidRetries = s.InvalidRetries + 1 },
                        [new StartStepEffect(s.Column, StepContracts.InvalidAnswerNote(o.Detail ?? "it did not match the required JSON schema."))])
                    : new Decision(s.To(s.Column, Substate.Blocked, WorkflowReasons.InvalidStructuredOutput, o.Detail), []);
            case OutcomeKind.AuthRetry:
                return new Decision(s, [new StartStepEffect(s.Column)]);
            default:
                break;
        }

        var next = s with { InvalidRetries = 0 };
        return (s.Column, o.Kind) switch
        {
            (Column.Explain, OutcomeKind.Passed) when ctx.HasScope =>
                new Decision(next.To(Column.Explain, Substate.Idle), []),
            (Column.Explain, OutcomeKind.Passed or OutcomeKind.NeedsAcConfirmation) =>
                new Decision(next.To(Column.Explain, Substate.AwaitingUser, WorkflowReasons.ConfirmAc, o.Detail), []),
            (Column.Plan, OutcomeKind.Passed) when !ctx.HasScope =>
                new Decision(next.To(Column.Plan, Substate.Blocked, WorkflowReasons.StepFailed,
                    "Confirmed acceptance criteria are required before implementing."), []),
            (Column.Plan, OutcomeKind.Passed) when !ctx.HasApprovedPlan =>
                new Decision(next.To(Column.Plan, Substate.Blocked, WorkflowReasons.StepFailed,
                    "A plan for the current ticket version is required before implementing."), []),
            (Column.Plan, OutcomeKind.Passed) when MayImplement(s, ctx) => Run(next with { AutoVersion = null }, Column.Implement),
            (Column.Plan, OutcomeKind.Passed) when s.AutoVersion is not null || ctx.RequirePlanApproval =>
                new Decision(next.To(Column.Plan, Substate.AwaitingUser, WorkflowReasons.ApproveImplementation,
                    s.AutoVersion is not null
                        ? ctx.AutoWriteProblem ?? "Review the plan for this Jira version before allowing any code changes."
                        : "Read the plan, then approve it or request changes. No code changes until you approve."), []),
            (Column.Plan, OutcomeKind.Passed) => Run(next, Column.Implement),
            (Column.Plan or Column.CodeReview, OutcomeKind.NeedsAnswer) =>
                new Decision(next.To(s.Column, Substate.AwaitingUser, WorkflowReasons.ReviewQuestion, o.Detail), []),
            (Column.Implement, OutcomeKind.Passed) => Run(next, Column.Testing),
            (Column.Testing, OutcomeKind.Passed) => Run(next, Column.CodeReview),

            // Also from Code Review: the last check before Done found test changes nobody approved.
            (Column.Testing or Column.CodeReview, OutcomeKind.NeedsDecision) =>
                new Decision(next.To(Column.Testing, Substate.AwaitingUser, o.Code ?? WorkflowReasons.TestCauseUnknown, o.Detail), []),
            (Column.Testing, OutcomeKind.Rejected) when !ctx.HasScope || !ctx.HasApprovedPlan =>
                new Decision(next.To(Column.Testing, Substate.Blocked, WorkflowReasons.StepFailed,
                    "Confirmed acceptance criteria and an approved plan are required before implementing."), []),
            (Column.Testing, OutcomeKind.Rejected) => Loop(next, ctx, b => b with { Testing = b.Testing + 1, Implementation = b.Implementation + 1 },
                b => b.Testing > ctx.Limits.Testing || b.Implementation > ctx.Limits.Implementation, Column.Implement, o.Detail),
            (Column.CodeReview, OutcomeKind.Passed) when !ctx.HasScope =>
                new Decision(next.To(Column.CodeReview, Substate.Blocked, WorkflowReasons.ReviewInvalid,
                    "Confirmed acceptance criteria are required before Done."), []),
            (Column.CodeReview, OutcomeKind.Passed) when !ctx.HasApprovedPlan =>
                new Decision(next.To(Column.CodeReview, Substate.Blocked, WorkflowReasons.ReviewInvalid,
                    "An approved plan is required before Done."), []),
            (Column.CodeReview, OutcomeKind.Passed) => new Decision(next.To(Column.Done, Substate.Idle), []),
            (Column.CodeReview, OutcomeKind.NeedsProof) => Waiting(next, o),
            (Column.CodeReview, OutcomeKind.Rejected) when !ctx.HasScope || !ctx.HasApprovedPlan =>
                new Decision(next.To(Column.CodeReview, Substate.Blocked, WorkflowReasons.ReviewInvalid,
                    "Confirmed acceptance criteria and an approved plan are required before implementing."), []),
            (Column.CodeReview, OutcomeKind.Rejected) => Loop(next, ctx,
                b => b with { CodeReview = b.CodeReview + 1, Implementation = b.Implementation + 1 },
                b => b.CodeReview > ctx.Limits.CodeReview || b.Implementation > ctx.Limits.Implementation, Column.Implement, o.Detail),
            _ => Decision.Reject(s, "invalid_outcome", $"A {o.Kind} outcome is not valid for {s.Column}."),
        };
    }

    public static bool WaitsForProof(WorkflowState s) => s is
    {
        Column: Column.CodeReview, Substate: Substate.Idle or Substate.AwaitingUser,
        Reason: WorkflowReasons.FormalRunning or WorkflowReasons.FormalDecision,
    };

    private static Decision Waiting(WorkflowState s, StepOutcome o) =>
        new(s.To(Column.CodeReview, o.Code == WorkflowReasons.FormalRunning ? Substate.Idle : Substate.AwaitingUser, o.Code, o.Detail), []);

    private static Decision FormalSettled(WorkflowState s, StepOutcome o, DecideContext ctx)
    {
        if (!WaitsForProof(s) || s.PendingTicketVersion is not null)
        {
            return Decision.Ignore(s);
        }

        return o.Kind switch
        {
            OutcomeKind.Passed when ctx is { HasScope: true, HasApprovedPlan: true } => new Decision(s.To(Column.Done, Substate.Idle), []),
            OutcomeKind.Passed => new Decision(s.To(Column.CodeReview, Substate.Blocked, WorkflowReasons.ReviewInvalid,
                "Confirmed acceptance criteria and an approved plan are required before Done."), []),
            OutcomeKind.NeedsProof when s.Reason == o.Code && s.Detail == o.Detail => Decision.Ignore(s),
            OutcomeKind.NeedsProof => Waiting(s, o),
            _ => new Decision(s.To(Column.CodeReview, Substate.Blocked, o.Code, o.Detail), []),
        };
    }

    private static Decision Run(WorkflowState s, Column column, string? note = null) =>
        new(s.To(column, Substate.Running), [new StartStepEffect(column, note)]);

    /// <summary>Consumes the permission: leaving Plan for Implement ends it, so it starts one Implement at most.</summary>
    private static bool MayImplement(WorkflowState s, DecideContext ctx) =>
        s.Implement is { } p && p.Revision == s.Revision && p.TicketVersion == ctx.TicketVersion
        && (p.Source != ImplementPermission.AutoUpdate || (ctx.AutoWrite && ctx.AutoWriteProblem is null));

    /// <summary>A rejection loop (no revision bump, D27): spend budget, go back to the producing step or block when exhausted.</summary>
    private static Decision Loop(WorkflowState s, DecideContext ctx, Func<Budget, Budget> spend, Func<Budget, bool> exhausted, Column back, string? note)
    {
        _ = ctx;
        var used = spend(s.Used);
        if (exhausted(used))
        {
            return new Decision(s.To(s.Column, Substate.Blocked, WorkflowReasons.RetryBudgetExhausted,
                "The retry limit for this revision is reached. Change code or scope to start a new revision.") with
            { Used = used }, []);
        }

        return Run(s with { Used = used, Implement = null }, back, note);
    }

    private static Decision ConfirmAc(WorkflowState s)
    {
        if (s is not { Column: Column.Explain, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.ConfirmAc })
        {
            return Decision.Reject(s, "not_awaiting_ac", "This ticket is not waiting for acceptance criteria.");
        }

        return new Decision(s.To(Column.Explain, Substate.Idle) with { InvalidRetries = 0 }, []);
    }

    private static Decision RunStep(WorkflowState s, DecideContext ctx, bool handBack)
    {
        // Hand-back may just be releasing a lease for an already queued step.
        if (s.Substate != Substate.Idle || s.Column is Column.Backlog or Column.Done)
        {
            return handBack ? Decision.Ignore(s) : Decision.Reject(s, "not_idle", "Only an idle workflow step can be started.");
        }

        // D16: once Explain has already passed for the current ticket version and revision, handing back a terminal
        // must release the lease and stay idle for user reading — never re-run Explain automatically.
        if (handBack && s.Column == Column.Explain && ctx.HasPassedExplain)
        {
            return Decision.Ignore(s);
        }

        if (s.Column == Column.Testing)
        {
            return RunTests(s);
        }

        if (StepGate(s, ctx.HasScope, ctx.HasApprovedPlan) is { } rejected)
        {
            return handBack ? Decision.Ignore(s) : rejected;
        }

        return Run(s with { InvalidRetries = 0 }, s.Column);
    }

    private static Decision? StepGate(WorkflowState s, bool hasConfirmedAc, bool hasApprovedPlan) => s.Column switch
    {
        Column.Plan when !hasConfirmedAc => Decision.Reject(s, "ac_required", "Confirm the acceptance criteria first."),
        Column.Implement or Column.CodeReview => RequirePlanForImplement(s, hasConfirmedAc, hasApprovedPlan),
        _ => null,
    };

    private static Decision Retry(WorkflowState s, DecideContext ctx)
    {
        if (s.Column is Column.Backlog or Column.Done || s.Substate is not (Substate.Blocked or Substate.Interrupted))
        {
            return Decision.Reject(s, "not_retryable", "Only a blocked or interrupted step can be retried.");
        }

        if (s.Reason == WorkflowReasons.RetryBudgetExhausted)
        {
            return Decision.Reject(s, "budget_exhausted", "The retry limit is reached. Change code or scope to start a new revision.");
        }

        return StepGate(s, ctx.HasScope, ctx.HasApprovedPlan) ?? Run(s with { InvalidRetries = 0 }, s.Column);
    }

    internal static bool IsPaused(WorkflowState s) => s is { Substate: Substate.Interrupted, Reason: WorkflowReasons.PausedForChat };

    private static Decision Resume(WorkflowState s, ResumeCommand resume, DecideContext ctx)
    {
        if (!IsPaused(s))
        {
            return Decision.Reject(s, "not_paused", "This workflow is not paused.");
        }

        var next = s with { InvalidRetries = 0 };
        if (resume.CodeChanged && s.Column is Column.Testing or Column.CodeReview)
        {
            return new Decision(next.To(Column.Testing, Substate.Running), [new InvalidateResultsEffect(), new StartStepEffect(Column.Testing)]);
        }

        return StepGate(s, ctx.HasScope, ctx.HasApprovedPlan) ?? Run(next, s.Column, resume.Note);
    }

    private static Decision Cancel(WorkflowState s)
    {
        if (s.Substate != Substate.Running)
        {
            return Decision.Reject(s, "not_running", "Nothing is running for this ticket.");
        }

        return HasUpdate(s)
            ? Hold(s, "cancelled")
            : new Decision(s.To(s.Column, Substate.Interrupted, WorkflowReasons.Cancelled), [new StopStepEffect("cancelled")]);
    }

    private static Decision Rework(WorkflowState s, ReworkCommand r, DecideContext ctx)
    {
        if (s.Column == Column.Backlog)
        {
            return Decision.Reject(s, "not_started", "Start the ticket first.");
        }

        if (r.Scope && RequireConfirmedAcForPlan(s, ctx) is { } noAc)
        {
            return noAc;
        }

        if (r.Scope && s.Column == Column.Explain)
        {
            return Decision.Reject(s, "explain_required", "Finish Explain and move the ticket to Plan first.");
        }

        if (!r.Scope && RequirePlanForImplement(s, ctx) is { } rejected)
        {
            return rejected;
        }

        if (!r.Scope && s.Column == Column.Explain && !ctx.HasPassedExplain)
        {
            return Decision.Reject(s, "explain_required",
                "A successful Explain for the current ticket version and revision is required before implementing.");
        }

        if (!r.Scope && NeedsUserApproval(s, ctx.RequirePlanApproval, ctx.PlanApprovedByUser))
        {
            return RejectUnapproved(s);
        }

        var target = r.Scope ? Column.Plan : Column.Implement;
        var effects = new List<WorkflowEffect>();
        if (s.Substate == Substate.Running)
        {
            effects.Add(new StopStepEffect("superseded"));
        }

        if (!r.Scope && s.Column > Column.Implement)
        {
            effects.Add(new InvalidateResultsEffect());
        }

        var next = NewRevision(s).To(target, Substate.Running);
        effects.Add(new StartStepEffect(target, r.Note));
        return new Decision(next, effects);
    }

    /// <summary>
    /// D26: the user moves a ticket forward past steps that did not pass. It needs an explicit confirmation, and the ticket remembers
    /// what was skipped, so Done never looks verified when it is not.
    /// </summary>
    private static Decision MoveForward(WorkflowState s, Column target, string? note, bool skip, DecideContext ctx)
    {
        if (IsAwaitingApproval(s) && target == Column.Implement)
        {
            return Decision.Reject(s, "forward_drag", "Approve the plan to start Implement.");
        }

        var planPassed = ctx.HasApprovedPlan && !NeedsUserApproval(s, ctx.RequirePlanApproval, ctx.PlanApprovedByUser);
        var skipped = SkippedSteps.None;
        for (var i = Math.Max(Index(s.Column), Index(Column.Explain)); i < Index(target); i++)
        {
            var passed = Order[i] == s.Column
                && ((s.Column == Column.Explain && ctx.HasPassedExplain) || (s.Column == Column.Plan && planPassed));
            skipped |= passed ? SkippedSteps.None : Order[i].Flag();
        }

        if (!skip)
        {
            return Decision.Reject(s, "forward_drag", skipped == SkippedSteps.None
                ? "This ticket moves on when its step passes."
                : $"This skips {skipped.Names()}. Confirm to continue.");
        }

        var next = s with { InvalidRetries = 0, AutoVersion = null, Implement = null, Skipped = s.Skipped | skipped };
        ctx = ctx.Without(next.Skipped);
        if (target == Column.Plan && RequireConfirmedAcForPlan(s, ctx) is { } noAc)
        {
            return noAc;
        }

        var effects = new List<WorkflowEffect>();
        if (s.Substate == Substate.Running)
        {
            effects.Add(new StopStepEffect("superseded"));
        }

        if (target == Column.Done)
        {
            return new Decision(next.To(Column.Done, Substate.Idle), effects);
        }

        effects.Add(new StartStepEffect(target, note));
        return new Decision(next.To(target, Substate.Running), effects);
    }

    private static Decision Drag(WorkflowState s, DragCommand drag, DecideContext ctx)
    {
        var target = drag.Target;

        // D7: moving to Testing confirms "I finished my manual changes".
        if (target == Column.Testing && s is { Column: Column.Testing or Column.CodeReview or Column.Done } && s.Substate != Substate.Running)
        {
            return RunTests(s);
        }

        if (target == s.Column)
        {
            return Decision.Ignore(s);
        }

        if (s.Column == Column.Backlog && ctx.IsConfigured && (target == Column.Explain || drag.Skip))
        {
            if (s.Substate != Substate.Idle)
            {
                return Decision.Reject(s, "not_idle", "Only an idle Backlog ticket can re-enter Explain.");
            }

            var reenter = NewRevision(s);
            if (target != Column.Explain)
            {
                return MoveForward(reenter, target, drag.Note, skip: true, ctx with { HasPassedExplain = false });
            }

            return new Decision(reenter.To(Column.Explain, Substate.Running), [new StartStepEffect(Column.Explain)]);
        }

        if (s.Column == Column.Explain && target == Column.Plan && !(drag.Skip && (s.Substate != Substate.Idle || !ctx.HasPassedExplain)))
        {
            if (s.Substate != Substate.Idle)
            {
                return Decision.Reject(s, "forward_drag", "Wait for Explain to finish successfully before moving to Plan.");
            }

            if (!ctx.HasPassedExplain)
            {
                return Decision.Reject(s, "explain_required", "A successful Explain for the current ticket version and revision is required before moving to Plan.");
            }

            if (RequireConfirmedAcForPlan(s, ctx) is { } planNoAc)
            {
                return planNoAc;
            }

            return Run(s with { InvalidRetries = 0 }, Column.Plan, drag.Note);
        }

        if (Index(target) > Index(s.Column))
        {
            // A Backlog ticket without a workspace is started first.
            return MoveForward(s, target, drag.Note, drag.Skip && s.Column != Column.Backlog, ctx);
        }

        if (target == Column.Plan && RequireConfirmedAcForPlan(s, ctx) is { } noAc)
        {
            return noAc;
        }

        if (target == Column.Implement && RequirePlanForImplement(s, ctx) is { } rejected)
        {
            return rejected;
        }

        var effects = new List<WorkflowEffect>();
        if (s.Substate == Substate.Running)
        {
            effects.Add(new StopStepEffect("superseded"));
        }

        if (Index(target) < Index(Column.Testing) && Index(s.Column) >= Index(Column.Testing))
        {
            effects.Add(new InvalidateResultsEffect());
        }

        var next = NewRevision(s);
        if (target == Column.Backlog)
        {
            return new Decision(next.To(Column.Backlog, Substate.Idle) with { AutoVersion = null }, effects);
        }

        effects.Add(new StartStepEffect(target));
        return new Decision(next.To(target, Substate.Running), effects);
    }

    private static Decision RunTests(WorkflowState s)
    {
        if (!(s.Column == Column.Done || (s.Column is Column.Testing or Column.CodeReview && s.Substate != Substate.Running)))
        {
            return Decision.Reject(s, "not_testable", "Tests run from Testing, after manual changes, or to re-check a Done ticket.");
        }

        return new Decision(s.To(Column.Testing, Substate.Running) with { InvalidRetries = 0 }, [new StartStepEffect(Column.Testing)]);
    }

    /// <summary>Failed tests, or changed test files, that wait for the user. An environment error counts: the user may see it differently.</summary>
    internal static bool AwaitsTestDecision(WorkflowState s) =>
        s is { Column: Column.Testing, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.TestProtection }
        || AwaitsCause(s);

    /// <summary>The latest run failed and its cause is still open to correction.</summary>
    internal static bool AwaitsCause(WorkflowState s) =>
        s.Column == Column.Testing
        && ((s.Substate == Substate.AwaitingUser
             && s.Reason is WorkflowReasons.TestOutdated or WorkflowReasons.TestCauseUnknown or WorkflowReasons.TestsFailed)
            || s is { Substate: Substate.Blocked, Reason: WorkflowReasons.TestEnvironment });

    private static Decision FixTests(WorkflowState s, FixTestsCommand fix, DecideContext ctx)
    {
        if (!AwaitsTestDecision(s))
        {
            return Decision.Reject(s, "not_awaiting_test_decision", "This ticket is not waiting for a decision about its tests.");
        }

        // The user is in the loop, so this round costs no retry budget (as in Answer).
        return RequirePlanForImplement(s, ctx) ?? Run(s with { InvalidRetries = 0 }, Column.Implement, fix.Note);
    }

    private static Decision CauseChanged(WorkflowState s, StepOutcome outcome)
    {
        if (!AwaitsCause(s))
        {
            return Decision.Reject(s, "not_awaiting_test_decision", "The cause can be changed only while the failed run waits for you.");
        }

        return new Decision(s.To(Column.Testing, outcome.Kind == OutcomeKind.Blocked ? Substate.Blocked : Substate.AwaitingUser, outcome.Code, outcome.Detail), []);
    }

    private static Decision ManualChanges(WorkflowState s)
    {
        if (s.Column is not (Column.Testing or Column.CodeReview or Column.Done))
        {
            return Decision.Ignore(s);
        }

        // A running verification judges its own fingerprints (start ≠ end → stale); do not interrupt it.
        if (s is { Column: Column.Testing, Substate: Substate.Running })
        {
            return Decision.Ignore(s);
        }

        // D43: Resume compares the code itself, so the changes of the chat do not end the pause.
        if (s is { Column: Column.Testing, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.ManualChanges } || IsPaused(s))
        {
            return Decision.Ignore(s);
        }

        // The evidence is already stale, and the newer ticket version stays the one thing to decide.
        if (HasUpdate(s))
        {
            return s.Substate == Substate.Running ? Hold(s, "superseded") : Decision.Ignore(s);
        }

        var effects = new List<WorkflowEffect>();
        if (s.Substate == Substate.Running)
        {
            effects.Add(new StopStepEffect("superseded"));
        }

        effects.Add(new InvalidateResultsEffect());
        return new Decision(s.To(Column.Testing, Substate.AwaitingUser, WorkflowReasons.ManualChanges,
            "Files changed outside an agent step. Run the tests when you are done, or ask the agent to change code."), effects);
    }

    /// <summary>
    /// D23/D27: a newer ticket version waits next to the active work. The column, the files and a running step stay; old test and review
    /// results stop counting at once.
    /// </summary>
    private static Decision TicketChanged(WorkflowState s, int version, DecideContext ctx)
    {
        if (s.Column == Column.Backlog || version <= Math.Max(s.PendingTicketVersion ?? 0, ctx.WorkVersion ?? 0))
        {
            return Decision.Ignore(s);
        }

        var next = s with { PendingTicketVersion = version, Implement = null };

        // Never cut into a running step (D23 guardrail).
        return s.Substate == Substate.Running
            ? new Decision(next.To(s.Column, Substate.Running, s.Reason, s.Detail), StaleEvidence(s))
            : Hold(next);
    }

    /// <summary>Stops outdated work where it is and waits for the newer ticket version. Done means verified (D26), so a Done ticket goes back to Testing.</summary>
    internal static Decision Hold(WorkflowState s, string? stopStep = null)
    {
        List<WorkflowEffect> effects = stopStep is null ? [] : [new StopStepEffect(stopStep)];
        effects.AddRange(StaleEvidence(s));
        return new Decision(s.To(s.Column == Column.Done ? Column.Testing : s.Column, Substate.AwaitingUser, WorkflowReasons.TicketChanged,
            $"Jira has a newer version of this ticket (version {s.PendingTicketVersion}). Read the changes, then apply the update."), effects);
    }

    private static List<WorkflowEffect> StaleEvidence(WorkflowState s) =>
        Index(s.Column) >= Index(Column.Testing) ? [new InvalidateResultsEffect()] : [];

    /// <summary>A newer ticket version waits. Tickets held before 0.10 have only the reason, and their revision already counts the change.</summary>
    internal static bool HasUpdate(WorkflowState s) =>
        s.PendingTicketVersion is not null || s is { Substate: Substate.AwaitingUser, Reason: WorkflowReasons.TicketChanged };

    /// <summary>Commands that would go on with work for an older ticket version. Explain and Backlog start over, so they stay possible.</summary>
    private static bool BuildsOnActiveWork(WorkflowCommand command) =>
        command is ApproveImplementationCommand or AnswerCommand or RetryCommand or ResumeCommand or RunStepCommand or ReworkCommand or RunTestsCommand
            or ApproveTestChangesCommand or FixTestsCommand or TestCauseChangedCommand or PlanEditedCommand or ConfirmAcCommand or DragCommand { Target: not (Column.Backlog or Column.Explain) };

    /// <summary>D27: applying the newest ticket version is one new revision, however many versions arrived.</summary>
    private static WorkflowState TakeUpdate(WorkflowState s) =>
        (s.PendingTicketVersion is null ? s : NewRevision(s)) with { AutoVersion = null };

    private static Decision Continue(WorkflowState s, DecideContext ctx)
    {
        if (!HasUpdate(s))
        {
            return Decision.Reject(s, "not_awaiting_change", "This ticket is not waiting for a requirement change review.");
        }

        var next = TakeUpdate(s);
        var started = s.Column == Column.Explain
            ? Run(next, Column.Explain, "The requirement changed. Explain the updated ticket version.")
            : ctx.HasScope
                ? Run(next, Column.Plan, ReplanNote)
                : Run(next, Column.Explain);
        return s.Substate == Substate.Running ? started with { Effects = [new StopStepEffect("superseded"), .. started.Effects] } : started;
    }

    private const string ReplanNote = "The requirement changed since the last plan. Plan again for the current ticket version.";

    private static Decision AutoPlan(WorkflowState s, AutoPlanCommand command, DecideContext ctx)
    {
        if (s.Column == Column.Backlog || s.Substate == Substate.Running || !HasUpdate(s))
        {
            return Decision.Reject(s, "not_awaiting_change", "This ticket is not waiting for a requirement change.");
        }

        if (s.Column == Column.Explain)
        {
            return Decision.Reject(s, "explain_required", "A successful Explain for the current ticket version is required before planning.");
        }

        if (RequireConfirmedAcForPlan(s, ctx) is { } noAc)
        {
            return noAc;
        }

        var next = TakeUpdate(s);
        return Run(next with
        {
            AutoVersion = command.Version,
            Implement = command.Implement ? new ImplementPermission(ImplementPermission.AutoUpdate, command.Version, next.Revision) : null,
        }, Column.Plan, command.Implement ? ReplanNote : ReplanNote + " Do not implement without explicit approval.");
    }

    private static Decision PlanEdited(WorkflowState s, DecideContext ctx)
    {
        if (Index(s.Column) < Index(Column.Plan))
        {
            return Decision.Reject(s, "no_plan", "There is no plan to edit yet.");
        }

        if (RequireConfirmedAcForPlan(s, ctx) is { } noAc)
        {
            return noAc;
        }

        if (s.Substate == Substate.Running)
        {
            return Decision.Reject(s, "step_running", "Stop the running step before editing the plan.");
        }

        var effects = new List<WorkflowEffect>();
        if (Index(s.Column) >= Index(Column.Testing))
        {
            effects.Add(new InvalidateResultsEffect());
        }

        // The user wrote this version, so nothing has to be planned again. The approval stays a separate act.
        return new Decision(s.To(Column.Plan, Substate.AwaitingUser, WorkflowReasons.ApproveImplementation,
            "You changed the plan. Approve it to start the implementation.") with
        { InvalidRetries = 0, AutoVersion = null }, effects);
    }

    private static Decision Answer(WorkflowState s, AnswerCommand answer, DecideContext ctx)
    {
        if (s is not { Column: Column.Plan or Column.CodeReview, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.ReviewQuestion })
        {
            return Decision.Reject(s, "not_awaiting_answer", "This ticket is not waiting for your answers.");
        }

        var target = s.Column == Column.Plan ? Column.Plan : Column.Implement;
        if (answer.ImplementFor is { } version)
        {
            if (target != Column.Plan)
            {
                return Decision.Reject(s, "invalid_answer", "Only answers about the plan can allow the implementation to start.");
            }

            if (version != ctx.TicketVersion)
            {
                return Decision.Reject(s, "stale_answer", StaleAnswer);
            }
        }

        if (target == Column.Plan && RequireConfirmedAcForPlan(s, ctx) is { } noAc)
        {
            return noAc;
        }

        if (target == Column.Implement && RequirePlanForImplement(s, ctx) is { } rejected)
        {
            return rejected;
        }

        // The user is in the loop here, so the answered round costs no retry budget; the next review re-checks everything.
        return Run(s with
        {
            InvalidRetries = 0,
            Implement = answer.ImplementFor is { } allowed ? new ImplementPermission(ImplementPermission.Answer, allowed, s.Revision) : null,
        }, target, answer.Note);
    }

    private static Decision ManualRevert(WorkflowState s, StepOutcome? proof, DecideContext ctx)
    {
        if (s is not { Column: Column.Testing, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.ManualChanges })
        {
            return Decision.Ignore(s);
        }

        if (!ctx.HasScope || !ctx.HasApprovedPlan)
        {
            return Decision.Ignore(s);
        }

        return proof is null ? new Decision(s.To(Column.Done, Substate.Idle), []) : Waiting(s, proof);
    }

    private static bool IsAwaitingApproval(WorkflowState s) =>
        s is { Column: Column.Plan, Substate: Substate.AwaitingUser, Reason: WorkflowReasons.ApproveImplementation };

    /// <summary>D11: before Implement, code may change only from a plan version the user approved.</summary>
    private static bool NeedsUserApproval(WorkflowState s, bool required, bool approvedByUser) =>
        IsAwaitingApproval(s) || (required && !approvedByUser && Index(s.Column) < Index(Column.Implement));

    private static Decision RejectUnapproved(WorkflowState s) =>
        Decision.Reject(s, "approval_required", "Approve the plan before implementing.");

    private static Decision? RequireConfirmedAcForPlan(WorkflowState s, DecideContext ctx) =>
        ctx.HasScope
            ? null
            : Decision.Reject(s, "ac_required", "Confirm acceptance criteria before changing scope or planning.");

    private static Decision? RequirePlanForImplement(WorkflowState s, DecideContext ctx) =>
        RequirePlanForImplement(s, ctx.HasScope, ctx.HasApprovedPlan);

    private static Decision? RequirePlanForImplement(WorkflowState s, bool hasConfirmedAc, bool hasApprovedPlan)
    {
        if (!hasConfirmedAc)
        {
            return Decision.Reject(s, "ac_required", "Confirm acceptance criteria before implementing or changing code.");
        }

        if (!hasApprovedPlan)
        {
            return Decision.Reject(s, "plan_required", "An approved plan is required before implementing or changing code.");
        }

        return null;
    }

    /// <summary>D27: a human intent starts a new revision with a fresh retry budget. Its steps read the newest ticket version.</summary>
    private static WorkflowState NewRevision(WorkflowState s) => s with
    {
        Revision = s.Revision + 1,
        Used = Budget.Fresh,
        InvalidRetries = 0,
        Implement = null,
        PendingTicketVersion = null,
    };
}
