using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Tests;

/// <summary>The pure state machine, rule by rule.</summary>
public sealed class WorkflowDeciderTests
{
    private static readonly DecideContext WithAc = new(true, new RetryLimits(), true);
    private static readonly DecideContext NoAc = new(false, new RetryLimits(), false);

    private static WorkflowState At(Column c, Substate s = Substate.Running, int revision = 1) => WorkflowState.New with
    {
        Column = c,
        Substate = s,
        Revision = revision,
    };

    private static Decision Done(WorkflowState s, OutcomeKind kind, DecideContext? ctx = null, string? code = null) =>
        WorkflowDecider.Decide(s, new StepCompletedCommand(s.Column, s.Revision, new StepOutcome(kind, code)), ctx ?? WithAc);

    private static Column? Started(Decision d) => d.Effects.OfType<StartStepEffect>().SingleOrDefault()?.Step;

    [Fact]
    public void Happy_path_walks_every_column_and_never_skips_testing_or_review()
    {
        var d = WorkflowDecider.Decide(WorkflowState.New, new StartCommand(), WithAc);
        Assert.Equal((Column.Explain, Substate.Running), (d.State.Column, d.State.Substate));
        Assert.Equal(Column.Explain, Started(d));

        d = Done(d.State, OutcomeKind.Passed);
        Assert.Equal((Column.Explain, Substate.Idle), (d.State.Column, d.State.Substate));
        Assert.Empty(d.Effects);
        Assert.Equal(1, d.State.Revision);

        var passedExplain = WithAc with { HasPassedExplain = true };
        var actions = WorkflowDecider.AllowedActions(d.State, hasConfirmedAc: true, hasApprovedPlan: false, hasPassedExplain: true);
        Assert.Contains("startPlan", actions);
        Assert.Contains("runStep", actions);

        d = WorkflowDecider.Decide(d.State, new DragCommand(Column.Plan), passedExplain);
        Assert.Equal((Column.Plan, Substate.Running, 1), (d.State.Column, d.State.Substate, d.State.Revision));
        Assert.Equal(Column.Plan, Started(d));

        var expected = new[] { Column.PlanReview, Column.Implement, Column.Testing, Column.CodeReview };
        var s = d.State;
        foreach (var next in expected)
        {
            d = Done(s, OutcomeKind.Passed);
            Assert.Equal(next, d.State.Column);
            Assert.Equal(Substate.Running, d.State.Substate);
            Assert.Equal(next, Started(d));
            s = d.State;
        }

        d = Done(s, OutcomeKind.Passed);
        Assert.Equal((Column.Done, Substate.Idle), (d.State.Column, d.State.Substate));
        Assert.Empty(d.Effects);
        Assert.Equal(1, d.State.Revision);
    }

    [Fact]
    public void Explain_without_confirmed_ac_waits_for_the_user_and_confirm_stays_in_explain()
    {
        var d = Done(At(Column.Explain), OutcomeKind.NeedsAcConfirmation, NoAc);
        Assert.Equal((Column.Explain, Substate.AwaitingUser, WorkflowReasons.ConfirmAc), (d.State.Column, d.State.Substate, d.State.Reason));
        Assert.Contains("confirmAc", WorkflowDecider.AllowedActions(d.State));

        var confirmed = WorkflowDecider.Decide(d.State, new ConfirmAcCommand(), WithAc);
        Assert.Equal((Column.Explain, Substate.Idle), (confirmed.State.Column, confirmed.State.Substate));
        Assert.Empty(confirmed.Effects);

        var withoutExplainActions = WorkflowDecider.AllowedActions(confirmed.State, hasConfirmedAc: true, hasApprovedPlan: false, hasPassedExplain: false);
        Assert.DoesNotContain("startPlan", withoutExplainActions);
        Assert.Contains("runStep", withoutExplainActions);
        Assert.Equal("explain_required", WorkflowDecider.Decide(confirmed.State, new DragCommand(Column.Plan), WithAc).Error);

        var withExplainActions = WorkflowDecider.AllowedActions(confirmed.State, hasConfirmedAc: true, hasApprovedPlan: false, hasPassedExplain: true);
        Assert.Contains("startPlan", withExplainActions);
        Assert.Contains("runStep", withExplainActions);
        var toPlan = WorkflowDecider.Decide(confirmed.State, new DragCommand(Column.Plan), WithAc with { HasPassedExplain = true });
        Assert.Equal((Column.Plan, Substate.Running, 1), (toPlan.State.Column, toPlan.State.Substate, toPlan.State.Revision));
        Assert.Equal(Column.Plan, Started(toPlan));

        Assert.Equal("not_awaiting_ac", WorkflowDecider.Decide(At(Column.Plan), new ConfirmAcCommand(), WithAc).Error);
    }

    [Fact]
    public void Explain_without_ac_stays_idle_and_allows_plan_drag_when_zero_ac_is_allowed()
    {
        var allowZero = new DecideContext(false, new RetryLimits(), false, AllowZeroAc: true);
        var d = Done(At(Column.Explain), OutcomeKind.Passed, allowZero);
        Assert.Equal((Column.Explain, Substate.Idle), (d.State.Column, d.State.Substate));
        Assert.Empty(d.Effects);

        Assert.Equal("explain_required", WorkflowDecider.Decide(d.State, new DragCommand(Column.Plan), allowZero).Error);
        var toPlan = WorkflowDecider.Decide(d.State, new DragCommand(Column.Plan), allowZero with { HasPassedExplain = true });
        Assert.Equal((Column.Plan, Substate.Running), (toPlan.State.Column, toPlan.State.Substate));
        Assert.Equal(Column.Plan, Started(toPlan));

        // Still requires an approved plan before implementing or Done.
        var planBlocked = Done(At(Column.PlanReview), OutcomeKind.Passed, allowZero);
        Assert.Equal((Column.PlanReview, Substate.Blocked), (planBlocked.State.Column, planBlocked.State.Substate));
        var implementRejected = WorkflowDecider.Decide(At(Column.Implement, Substate.Idle), new RunStepCommand(), allowZero);
        Assert.Equal("plan_required", implementRejected.Error);
        var codeReviewBlocked = Done(At(Column.CodeReview), OutcomeKind.Passed, allowZero);
        Assert.Equal((Column.CodeReview, Substate.Blocked), (codeReviewBlocked.State.Column, codeReviewBlocked.State.Substate));

        // Passes ReviewGate with zero explicit AC only when allowZeroAc is true, still checking verdict/findings.
        var approved = new StepContracts.ReviewOutput("approved", "Looks fine.", [], []);
        Assert.Empty(StepContracts.ReviewGate(approved, [], allowZeroAc: true));
        Assert.NotEmpty(StepContracts.ReviewGate(approved, [], allowZeroAc: false));
    }

    [Fact]
    public void Explain_to_plan_drag_requires_idle_passed_explain_and_scope_and_blocks_skips()
    {
        var passedWithScope = WithAc with { HasPassedExplain = true };
        var idleExplain = At(Column.Explain, Substate.Idle);

        Assert.Equal("forward_drag", WorkflowDecider.Decide(At(Column.Explain, Substate.Running), new DragCommand(Column.Plan), passedWithScope).Error);
        Assert.Equal("forward_drag", WorkflowDecider.Decide(At(Column.Explain, Substate.Blocked), new DragCommand(Column.Plan), passedWithScope).Error);
        Assert.Equal("forward_drag", WorkflowDecider.Decide(At(Column.Explain, Substate.Interrupted), new DragCommand(Column.Plan), passedWithScope).Error);
        Assert.Equal("forward_drag", WorkflowDecider.Decide(At(Column.Explain, Substate.AwaitingUser), new DragCommand(Column.Plan), passedWithScope).Error);

        Assert.Equal("explain_required", WorkflowDecider.Decide(idleExplain, new DragCommand(Column.Plan), WithAc).Error);
        Assert.Equal("ac_required", WorkflowDecider.Decide(idleExplain, new DragCommand(Column.Plan), NoAc with { HasPassedExplain = true }).Error);

        Assert.DoesNotContain("startPlan", WorkflowDecider.AllowedActions(At(Column.Explain, Substate.Running), hasConfirmedAc: true, hasPassedExplain: true));
        Assert.DoesNotContain("startPlan", WorkflowDecider.AllowedActions(idleExplain, hasConfirmedAc: true, hasPassedExplain: false));
        Assert.DoesNotContain("startPlan", WorkflowDecider.AllowedActions(idleExplain, hasConfirmedAc: false, hasPassedExplain: true));
        Assert.DoesNotContain("startPlan", WorkflowDecider.AllowedActions(At(Column.Plan, Substate.Idle), hasConfirmedAc: true, hasPassedExplain: true));

        var skipTargets = new[] { Column.PlanReview, Column.Implement, Column.Testing, Column.CodeReview, Column.Done };
        foreach (var target in skipTargets)
        {
            Assert.Equal("forward_drag", WorkflowDecider.Decide(idleExplain, new DragCommand(target), passedWithScope).Error);
        }
    }

    [Fact]
    public void Plan_review_rejections_loop_back_until_the_budget_is_spent()
    {
        var s = At(Column.PlanReview);
        for (var i = 1; i <= 3; i++)
        {
            var d = Done(s, OutcomeKind.Rejected);
            Assert.Equal(Column.Plan, d.State.Column);
            Assert.Equal(i, d.State.Used.PlanReview);
            s = d.State with { Column = Column.PlanReview };
        }

        var blocked = Done(s, OutcomeKind.Rejected);
        Assert.Equal((Column.PlanReview, Substate.Blocked, WorkflowReasons.RetryBudgetExhausted), (blocked.State.Column, blocked.State.Substate, blocked.State.Reason));
        Assert.Equal("budget_exhausted", WorkflowDecider.Decide(blocked.State, new RetryCommand(), WithAc).Error);
        Assert.DoesNotContain("retry", WorkflowDecider.AllowedActions(blocked.State));

        // A human revision (Change scope) starts over with a fresh budget.
        var rework = WorkflowDecider.Decide(blocked.State, new ReworkCommand(true, "Split the migration"), WithAc);
        Assert.Equal((Column.Plan, 2), (rework.State.Column, rework.State.Revision));
        Assert.Equal(Budget.Fresh, rework.State.Used);
        Assert.Equal("Split the migration", rework.Effects.OfType<StartStepEffect>().Single().Note);
    }

    [Fact]
    public void Reviewed_plan_waits_for_the_user_and_cannot_be_bypassed()
    {
        var gated = WithAc with { RequirePlanApproval = true };
        var waiting = Done(At(Column.PlanReview), OutcomeKind.Passed, gated);
        Assert.Equal((Column.PlanReview, Substate.AwaitingUser, WorkflowReasons.ApproveImplementation),
            (waiting.State.Column, waiting.State.Substate, waiting.State.Reason));
        Assert.Null(Started(waiting));

        var actions = WorkflowDecider.AllowedActions(waiting.State, true, true, requirePlanApproval: true);
        Assert.Contains("approveImplementation", actions);
        Assert.Contains("changeScope", actions);
        Assert.DoesNotContain("changeCode", actions);

        Assert.Equal("approval_required", WorkflowDecider.Decide(waiting.State, new ReworkCommand(false, "Just do it"), gated).Error);
        Assert.Equal("forward_drag", WorkflowDecider.Decide(waiting.State, new DragCommand(Column.Implement), gated).Error);

        // Going back to Plan and stopping there must not open a way around the approval.
        var stopped = At(Column.Plan, Substate.Interrupted);
        Assert.Equal("approval_required", WorkflowDecider.Decide(stopped, new ReworkCommand(false, "Skip"), gated).Error);
        Assert.DoesNotContain("changeCode", WorkflowDecider.AllowedActions(stopped, true, true, requirePlanApproval: true));
        Assert.Contains("changeCode", WorkflowDecider.AllowedActions(stopped, true, true, requirePlanApproval: true, planApprovedByUser: true));

        var approved = WorkflowDecider.Decide(waiting.State, new ApproveImplementationCommand(), gated);
        Assert.Equal((Column.Implement, Substate.Running, 1), (approved.State.Column, approved.State.Substate, approved.State.Revision));
        Assert.Equal("not_awaiting_approval", WorkflowDecider.Decide(approved.State, new ApproveImplementationCommand(), gated).Error);

        // Tickets that are already past the gate keep working.
        Assert.Null(WorkflowDecider.Decide(At(Column.Done, Substate.Idle), new ReworkCommand(false, "Rename"), gated).Error);
    }

    [Fact]
    public void Plan_approval_can_still_be_given_after_the_setting_is_turned_off()
    {
        var waiting = Done(At(Column.PlanReview), OutcomeKind.Passed, WithAc with { RequirePlanApproval = true }).State;
        Assert.Equal(Column.Implement, Started(WorkflowDecider.Decide(waiting, new ApproveImplementationCommand(), WithAc)));
        Assert.Contains("approveImplementation", WorkflowDecider.AllowedActions(waiting, true, true));
    }

    // ------------------------------------------------------------------ D11: "Answer & implement" and automatic updates

    private static readonly DecideContext Gated = WithAc with { RequirePlanApproval = true, AutoWrite = true, TicketVersion = 4 };

    /// <summary>The planner is running after the user's answer or a watched ticket update, with permission to go on to code.</summary>
    private static WorkflowState Allowed(string source)
    {
        var d = source == ImplementPermission.Answer
            ? WorkflowDecider.Decide(At(Column.PlanReview, Substate.AwaitingUser) with { Reason = WorkflowReasons.ReviewQuestion }, new AnswerCommand("Decided", 4), Gated)
            : WorkflowDecider.Decide(At(Column.Plan, Substate.AwaitingUser) with { Reason = WorkflowReasons.TicketChanged }, new AutoPlanCommand(4, Implement: true), Gated);
        Assert.Null(d.Error);
        Assert.Equal(Column.Plan, Started(d));
        Assert.Equal(new ImplementPermission(source, 4, 1), d.State.Implement);
        return d.State;
    }

    [Theory]
    [InlineData(ImplementPermission.Answer)]
    [InlineData(ImplementPermission.AutoUpdate)]
    public void Permission_to_implement_starts_one_implementation_when_the_next_review_passes(string source)
    {
        var review = Done(Allowed(source), OutcomeKind.Passed, Gated);
        Assert.Equal(Column.PlanReview, Started(review));
        Assert.NotNull(review.State.Implement);

        var code = Done(review.State, OutcomeKind.Passed, Gated);
        Assert.Equal((Column.Implement, Substate.Running, 1), (code.State.Column, code.State.Substate, code.State.Revision));
        Assert.Equal(Column.Implement, Started(code));
        Assert.Null(code.State.Implement);
        Assert.Null(code.State.AutoVersion);

        // It was for this one run: the next reviewed plan waits for the user again.
        var again = WorkflowDecider.Decide(code.State, new ReworkCommand(true, "More"), Gated);
        Assert.Equal(Substate.AwaitingUser, Done(Done(again.State, OutcomeKind.Passed, Gated).State, OutcomeKind.Passed, Gated).State.Substate);
    }

    [Theory]
    [InlineData(ImplementPermission.Answer)]
    [InlineData(ImplementPermission.AutoUpdate)]
    public void Permission_to_implement_ends_when_anything_else_happens_first(string source)
    {
        var planning = Allowed(source);
        var reviewing = Done(planning, OutcomeKind.Passed, Gated).State;
        var ended = new Dictionary<string, WorkflowState>
        {
            ["rejected"] = Done(reviewing, OutcomeKind.Rejected, Gated).State,
            ["question"] = Done(reviewing, OutcomeKind.NeedsAnswer, Gated).State,
            ["blocked"] = Done(reviewing, OutcomeKind.Blocked, Gated).State,
            ["failed"] = Done(planning, OutcomeKind.Failed, Gated).State,
            ["interrupted"] = Done(planning, OutcomeKind.Interrupted, Gated).State,
            ["cancelled"] = WorkflowDecider.Decide(planning, new CancelCommand(), Gated).State,
            ["scope"] = WorkflowDecider.Decide(reviewing, new ReworkCommand(true, "Also export"), Gated).State,
            ["dragged"] = WorkflowDecider.Decide(reviewing, new DragCommand(Column.Plan), Gated).State,
            ["ticket"] = WorkflowDecider.Decide(planning, new TicketChangedCommand(5), Gated).State,
        };
        Assert.All(ended, e => Assert.True(e.Value.Implement is null, e.Key));

        // Taking the plan up again does not bring the permission back.
        var retried = WorkflowDecider.Decide(ended["cancelled"], new RetryCommand(), Gated).State;
        Assert.Equal(Substate.AwaitingUser, Done(Done(retried, OutcomeKind.Passed, Gated).State, OutcomeKind.Passed, Gated).State.Substate);
        var edited = WorkflowDecider.Decide(ended["question"], new PlanEditedCommand(), Gated).State;
        Assert.Equal((Column.PlanReview, Substate.AwaitingUser), (Done(edited, OutcomeKind.Passed, Gated).State.Column, Done(edited, OutcomeKind.Passed, Gated).State.Substate));
    }

    [Fact]
    public void Permission_to_implement_does_not_count_for_another_ticket_version_or_a_changed_workspace()
    {
        var answered = Done(Allowed(ImplementPermission.Answer), OutcomeKind.Passed, Gated).State;
        Assert.Equal(WorkflowReasons.ApproveImplementation, Done(answered, OutcomeKind.Passed, Gated with { TicketVersion = 5 }).State.Reason);
        Assert.Equal(WorkflowReasons.ApproveImplementation, Done(answered with { Revision = 2 }, OutcomeKind.Passed, Gated).State.Reason);

        var watched = Done(Allowed(ImplementPermission.AutoUpdate), OutcomeKind.Passed, Gated).State;
        Assert.Equal(WorkflowReasons.ApproveImplementation, Done(watched, OutcomeKind.Passed, Gated with { AutoWriteProblem = "Dirty" }).State.Reason);
    }

    [Fact]
    public void Repeated_answer_format_errors_keep_the_permission_until_the_step_is_blocked()
    {
        var retried = Done(Allowed(ImplementPermission.Answer), OutcomeKind.Invalid, Gated);
        Assert.NotNull(retried.State.Implement);
        Assert.NotNull(Done(retried.State, OutcomeKind.AuthRetry, Gated).State.Implement);
        Assert.Null(Done(retried.State, OutcomeKind.Invalid, Gated).State.Implement);
    }

    [Fact]
    public void Only_a_current_plan_answer_can_allow_the_implementation()
    {
        var question = At(Column.PlanReview, Substate.AwaitingUser) with { Reason = WorkflowReasons.ReviewQuestion };
        Assert.Equal("stale_answer", WorkflowDecider.Decide(question, new AnswerCommand("Decided", 3), Gated).Error);
        Assert.Equal("invalid_answer", WorkflowDecider.Decide(question with { Column = Column.CodeReview }, new AnswerCommand("Decided", 4), Gated).Error);

        var plain = WorkflowDecider.Decide(question, new AnswerCommand("Decided"), Gated).State;
        Assert.Null(plain.Implement);
        Assert.Equal(WorkflowReasons.ApproveImplementation, Done(Done(plain, OutcomeKind.Passed, Gated).State, OutcomeKind.Passed, Gated).State.Reason);
    }

    [Fact]
    public void Test_and_code_review_failures_share_the_implementation_budget()
    {
        var s = At(Column.Testing);
        for (var i = 1; i <= 3; i++)
        {
            var d = Done(s, OutcomeKind.Rejected);
            Assert.Equal(Column.Implement, d.State.Column);
            s = d.State with { Column = i % 2 == 0 ? Column.Testing : Column.CodeReview };
        }

        Assert.Equal(3, s.Used.Implementation);
        s = Done(s with { Column = Column.CodeReview }, OutcomeKind.Rejected).State with { Column = Column.Testing };
        s = Done(s, OutcomeKind.Rejected).State with { Column = Column.Testing };
        Assert.Equal(5, s.Used.Implementation);
        var blocked = Done(s, OutcomeKind.Rejected);
        Assert.Equal((Substate.Blocked, WorkflowReasons.RetryBudgetExhausted), (blocked.State.Substate, blocked.State.Reason));
    }

    [Fact]
    public void Completions_of_an_old_revision_or_a_stopped_step_change_nothing()
    {
        var s = At(Column.Implement, revision: 2);
        var old = WorkflowDecider.Decide(s, new StepCompletedCommand(Column.Implement, 1, new StepOutcome(OutcomeKind.Passed)), WithAc);
        Assert.False(old.Changed);
        Assert.Same(s, old.State);

        var wrongStep = WorkflowDecider.Decide(s, new StepCompletedCommand(Column.Plan, 2, new StepOutcome(OutcomeKind.Passed)), WithAc);
        Assert.False(wrongStep.Changed);

        var interrupted = s with { Substate = Substate.Interrupted };
        Assert.False(WorkflowDecider.Decide(interrupted, new StepCompletedCommand(Column.Implement, 2, new StepOutcome(OutcomeKind.Passed)), WithAc).Changed);
    }

    [Fact]
    public void Invalid_structured_output_is_retried_once_then_blocks()
    {
        var first = Done(At(Column.Plan), OutcomeKind.Invalid);
        Assert.Equal((Column.Plan, Substate.Running, 1), (first.State.Column, first.State.Substate, first.State.InvalidRetries));
        Assert.Equal(Column.Plan, Started(first));

        var second = Done(first.State, OutcomeKind.Invalid);
        Assert.Equal((Substate.Blocked, WorkflowReasons.InvalidStructuredOutput), (second.State.Substate, second.State.Reason));

        var retry = WorkflowDecider.Decide(second.State, new RetryCommand(), WithAc);
        Assert.Equal((Substate.Running, 0), (retry.State.Substate, retry.State.InvalidRetries));
    }

    [Fact]
    public void Auth_retry_keeps_step_running_and_starts_again_in_place_without_flashing_blocked()
    {
        var running = At(Column.Explain, Substate.Running);
        var decision = Done(running, OutcomeKind.AuthRetry, code: WorkflowReasons.AuthExpired);
        Assert.Equal((Column.Explain, Substate.Running, (string?)null), (decision.State.Column, decision.State.Substate, decision.State.Reason));
        Assert.Equal(Column.Explain, Started(decision));

        // D23 still wins at the step boundary if a ticket version arrived while the step ran.
        var withPending = WorkflowDecider.Decide(running, new TicketChangedCommand(2), WithAc).State;
        var pendingDecision = Done(withPending, OutcomeKind.AuthRetry, code: WorkflowReasons.AuthExpired);
        Assert.Equal((Column.Explain, Substate.AwaitingUser, WorkflowReasons.TicketChanged),
            (pendingDecision.State.Column, pendingDecision.State.Substate, pendingDecision.State.Reason));
        Assert.Null(Started(pendingDecision));
    }

    [Fact]
    public void Failures_block_and_cancel_interrupts_with_a_stop_effect()
    {
        var failed = Done(At(Column.Implement), OutcomeKind.Failed, code: WorkflowReasons.ProviderUnavailable);
        Assert.Equal((Substate.Blocked, WorkflowReasons.ProviderUnavailable), (failed.State.Substate, failed.State.Reason));

        var cancel = WorkflowDecider.Decide(At(Column.Implement), new CancelCommand(), WithAc);
        Assert.Equal((Substate.Interrupted, WorkflowReasons.Cancelled), (cancel.State.Substate, cancel.State.Reason));
        Assert.IsType<StopStepEffect>(Assert.Single(cancel.Effects));
        Assert.Equal("not_running", WorkflowDecider.Decide(cancel.State, new CancelCommand(), WithAc).Error);
        Assert.Equal(Column.Implement, Started(WorkflowDecider.Decide(cancel.State, new RetryCommand(), WithAc)));
    }

    [Fact]
    public void Dragging_back_bumps_the_revision_and_stops_the_running_step_but_forward_drags_are_refused()
    {
        var back = WorkflowDecider.Decide(At(Column.CodeReview), new DragCommand(Column.Plan), WithAc);
        Assert.Equal((Column.Plan, Substate.Running, 2), (back.State.Column, back.State.Substate, back.State.Revision));
        Assert.Contains(back.Effects, e => e is StopStepEffect);
        Assert.Contains(back.Effects, e => e is InvalidateResultsEffect);
        Assert.Equal(Column.Plan, Started(back));

        var toBacklog = WorkflowDecider.Decide(At(Column.Implement, Substate.Blocked), new DragCommand(Column.Backlog), WithAc);
        Assert.Equal((Column.Backlog, Substate.Idle), (toBacklog.State.Column, toBacklog.State.Substate));
        Assert.Null(Started(toBacklog));

        Assert.Equal("forward_drag", WorkflowDecider.Decide(At(Column.Implement), new DragCommand(Column.CodeReview), WithAc).Error);
        Assert.Equal("forward_drag", WorkflowDecider.Decide(At(Column.Plan, Substate.Blocked), new DragCommand(Column.Done), WithAc).Error);
    }

    [Fact]
    public void Confirmed_forward_drag_skips_steps_and_the_ticket_remembers_them()
    {
        // Without a plan and confirmed criteria, as when the user goes straight to code.
        var d = WorkflowDecider.Decide(At(Column.Explain), new DragCommand(Column.Implement, Skip: true), NoAc);
        Assert.Equal((Column.Implement, Substate.Running, 1), (d.State.Column, d.State.Substate, d.State.Revision));
        Assert.Contains(d.Effects, e => e is StopStepEffect);
        Assert.Equal(Column.Implement, Started(d));
        Assert.Equal([Column.Explain, Column.Plan, Column.PlanReview], d.State.Skipped.Columns());

        // The missing plan does not stop the loops that follow.
        var retried = WorkflowDecider.Decide(d.State with { Substate = Substate.Blocked }, new RetryCommand(), NoAc);
        Assert.Equal(Column.Implement, Started(retried));
        var testing = Done(d.State, OutcomeKind.Passed, NoAc);
        Assert.Equal(Column.Testing, testing.State.Column);
        Assert.Equal(Column.Implement, Done(testing.State, OutcomeKind.Rejected, NoAc).State.Column);

        // Skipping Testing after a failed run, then a passing review.
        var review = WorkflowDecider.Decide(testing.State with { Substate = Substate.AwaitingUser, Reason = WorkflowReasons.TestsFailed },
            new DragCommand(Column.CodeReview, Skip: true), NoAc);
        Assert.Equal(Column.CodeReview, Started(review));
        var done = Done(review.State, OutcomeKind.Passed, NoAc);
        Assert.Equal((Column.Done, Substate.Idle), (done.State.Column, done.State.Substate));
        Assert.Contains(Column.Testing, done.State.Skipped.Columns());

        // Running the tests later clears the mark of Testing, not the earlier ones.
        var retested = WorkflowDecider.Decide(done.State, new RunTestsCommand(), NoAc);
        Assert.Equal([Column.Explain, Column.Plan, Column.PlanReview], retested.State.Skipped.Columns());
        Assert.Equal(SkippedSteps.None, WorkflowDecider.Decide(done.State, new DragCommand(Column.Explain), NoAc).State.Skipped);
    }

    [Fact]
    public void Skipping_works_from_backlog_and_to_done_but_not_past_a_plan_that_waits_for_approval()
    {
        var configured = NoAc with { IsConfigured = true };
        var started = WorkflowDecider.Decide(At(Column.Backlog, Substate.Idle, revision: 2), new DragCommand(Column.Testing, Skip: true), configured);
        Assert.Equal((Column.Testing, Substate.Running, 3), (started.State.Column, started.State.Substate, started.State.Revision));
        Assert.Equal([Column.Explain, Column.Plan, Column.PlanReview, Column.Implement], started.State.Skipped.Columns());

        var fromSetup = WorkflowDecider.Decide(WorkflowState.New, new StartCommand(TargetColumn: Column.Plan, Skip: true), NoAc);
        Assert.Equal(Column.Plan, Started(fromSetup));
        var inTerminal = WorkflowDecider.Decide(WorkflowState.New, new StartCommand(true, Column.Implement, true), NoAc);
        Assert.Equal((Column.Implement, Substate.Idle), (inTerminal.State.Column, inTerminal.State.Substate));
        Assert.Empty(inTerminal.Effects);

        var done = WorkflowDecider.Decide(At(Column.CodeReview, Substate.Blocked), new DragCommand(Column.Done, Skip: true), WithAc);
        Assert.Equal((Column.Done, Substate.Idle), (done.State.Column, done.State.Substate));
        Assert.Equal([Column.CodeReview], done.State.Skipped.Columns());

        var waiting = At(Column.PlanReview, Substate.AwaitingUser) with { Reason = WorkflowReasons.ApproveImplementation };
        Assert.Equal("forward_drag", WorkflowDecider.Decide(waiting, new DragCommand(Column.Implement, Skip: true), WithAc).Error);
        Assert.Equal("no_plan", WorkflowDecider.Decide(At(Column.Explain, Substate.Idle), new DragCommand(Column.PlanReview, Skip: true), WithAc).Error);
    }

    [Fact]
    public void Configured_backlog_ticket_can_reenter_explain_without_repeating_setup()
    {
        var configured = WithAc with { IsConfigured = true };
        var backlog = At(Column.Backlog, Substate.Idle, revision: 2);

        var reenter = WorkflowDecider.Decide(backlog, new DragCommand(Column.Explain), configured);
        Assert.Equal((Column.Explain, Substate.Running, 3), (reenter.State.Column, reenter.State.Substate, reenter.State.Revision));
        Assert.Equal(Column.Explain, Started(reenter));

        Assert.Equal("forward_drag", WorkflowDecider.Decide(backlog, new DragCommand(Column.Explain), WithAc).Error);
        Assert.Equal("forward_drag", WorkflowDecider.Decide(backlog, new DragCommand(Column.Plan), configured).Error);
        Assert.Equal("not_idle", WorkflowDecider.Decide(At(Column.Backlog, Substate.Blocked), new DragCommand(Column.Explain), configured).Error);
    }

    [Fact]
    public void Manual_changes_reopen_testing_and_dragging_to_testing_runs_the_tests()
    {
        var done = At(Column.Done, Substate.Idle);
        var changed = WorkflowDecider.Decide(done, new ManualChangesCommand(), WithAc);
        Assert.Equal((Column.Testing, Substate.AwaitingUser, WorkflowReasons.ManualChanges), (changed.State.Column, changed.State.Substate, changed.State.Reason));
        Assert.Contains(changed.Effects, e => e is InvalidateResultsEffect);
        Assert.Equal(1, changed.State.Revision);

        var again = WorkflowDecider.Decide(changed.State, new ManualChangesCommand(), WithAc);
        Assert.False(again.Changed);

        var run = WorkflowDecider.Decide(changed.State, new DragCommand(Column.Testing), WithAc);
        Assert.Equal((Column.Testing, Substate.Running), (run.State.Column, run.State.Substate));
        Assert.Equal(Column.Testing, Started(run));

        // A running verification judges its own fingerprints; earlier columns only update the diff.
        Assert.False(WorkflowDecider.Decide(At(Column.Testing), new ManualChangesCommand(), WithAc).Changed);
        Assert.False(WorkflowDecider.Decide(At(Column.Plan, Substate.Idle), new ManualChangesCommand(), WithAc).Changed);

        var reviewing = WorkflowDecider.Decide(At(Column.CodeReview), new ManualChangesCommand(), WithAc);
        Assert.Contains(reviewing.Effects, e => e is StopStepEffect);
        Assert.Equal(Column.Testing, reviewing.State.Column);
    }

    [Fact]
    public void Change_code_goes_to_implement_with_the_note_and_a_new_revision()
    {
        var d = WorkflowDecider.Decide(At(Column.Done, Substate.Idle), new ReworkCommand(false, "Rename the button"), WithAc);
        Assert.Equal((Column.Implement, Substate.Running, 2), (d.State.Column, d.State.Substate, d.State.Revision));
        Assert.Contains(d.Effects, e => e is InvalidateResultsEffect);
        Assert.Equal("Rename the button", d.Effects.OfType<StartStepEffect>().Single().Note);
        Assert.Equal("not_started", WorkflowDecider.Decide(WorkflowState.New, new ReworkCommand(false, "x"), WithAc).Error);
        Assert.Equal("already_started", WorkflowDecider.Decide(At(Column.Plan), new StartCommand(), WithAc).Error);
    }

    [Fact]
    public void Ticket_change_waits_for_the_running_step_then_starts_a_new_revision_that_runs_only_after_continue()
    {
        // Manual updates invalidate evidence. Applying the update starts the new revision.
        var idle = WorkflowDecider.Decide(At(Column.Done, Substate.Idle), new TicketChangedCommand(2), WithAc);
        Assert.Equal((Column.Testing, Substate.AwaitingUser, WorkflowReasons.TicketChanged, 1), (idle.State.Column, idle.State.Substate, idle.State.Reason, idle.State.Revision));
        Assert.Contains(idle.Effects, e => e is InvalidateResultsEffect);
        Assert.DoesNotContain(idle.Effects, e => e is StartStepEffect);
        Assert.Contains("continue", WorkflowDecider.AllowedActions(idle.State));
        Assert.True(WorkflowDecider.Decide(WorkflowState.New, new TicketChangedCommand(2), WithAc) is { Changed: false });

        // Running: remembered, the step is not interrupted; its completion applies the change instead of advancing.
        var running = WorkflowDecider.Decide(At(Column.Implement), new TicketChangedCommand(3), WithAc);
        Assert.Equal((Column.Implement, Substate.Running, 3), (running.State.Column, running.State.Substate, running.State.PendingTicketVersion));
        Assert.Empty(running.Effects);
        var completed = Done(running.State, OutcomeKind.Passed);
        Assert.Equal((Column.Implement, Substate.AwaitingUser, 1, (int?)3),
            (completed.State.Column, completed.State.Substate, completed.State.Revision, completed.State.PendingTicketVersion));
        Assert.Null(Started(completed));

        // Cancel with a pending change applies it too.
        var cancelled = WorkflowDecider.Decide(running.State, new CancelCommand(), WithAc);
        Assert.Equal(WorkflowReasons.TicketChanged, cancelled.State.Reason);
        Assert.Contains(cancelled.Effects, e => e is StopStepEffect);

        // Continue: Plan when AC are confirmed, Explain otherwise.
        var applied = WorkflowDecider.Decide(idle.State, new ContinueCommand(), WithAc);
        Assert.Equal(Column.Plan, Started(applied));
        Assert.Equal(2, applied.State.Revision);
        Assert.Null(applied.State.PendingTicketVersion);
        Assert.Equal(Column.Explain, Started(WorkflowDecider.Decide(idle.State, new ContinueCommand(), NoAc)));
        Assert.Equal("not_awaiting_change", WorkflowDecider.Decide(At(Column.Plan, Substate.Blocked), new ContinueCommand(), WithAc).Error);
    }

    [Fact]
    public void Explain_gate_blocks_open_terminal_skip_ticket_change_jump_change_code_and_hand_back_rerun()
    {
        // Loophole A: Start(OpenTerminal=true) with TargetColumn in Plan..CodeReview must NOT bypass Explain.
        foreach (var target in new[] { Column.Plan, Column.PlanReview, Column.Implement, Column.Testing, Column.CodeReview })
        {
            var rejected = WorkflowDecider.Decide(WorkflowState.New, new StartCommand(OpenTerminal: true, TargetColumn: target), WithAc);
            Assert.Equal("explain_required", rejected.Error);
            Assert.False(rejected.Changed);
        }

        var explainIdle = WorkflowDecider.Decide(WorkflowState.New, new StartCommand(OpenTerminal: true, TargetColumn: Column.Explain), WithAc);
        Assert.Null(explainIdle.Error);
        Assert.Equal((Column.Explain, Substate.Idle), (explainIdle.State.Column, explainIdle.State.Substate));

        // Loophole B: TicketChanged from Explain stays in Explain/AwaitingUser and Continue runs a fresh Explain.
        var changedFromExplainIdle = WorkflowDecider.Decide(At(Column.Explain, Substate.Idle), new TicketChangedCommand(2), WithAc);
        Assert.Equal((Column.Explain, Substate.AwaitingUser, WorkflowReasons.TicketChanged, 1),
            (changedFromExplainIdle.State.Column, changedFromExplainIdle.State.Substate, changedFromExplainIdle.State.Reason, changedFromExplainIdle.State.Revision));
        Assert.Empty(changedFromExplainIdle.Effects);

        var continuedExplain = WorkflowDecider.Decide(changedFromExplainIdle.State, new ContinueCommand(), WithAc);
        Assert.Equal((Column.Explain, Substate.Running), (continuedExplain.State.Column, continuedExplain.State.Substate));
        Assert.Equal(Column.Explain, Started(continuedExplain));

        var autoPlanBlocked = WorkflowDecider.Decide(changedFromExplainIdle.State, new AutoPlanCommand(2), WithAc);
        Assert.Equal("explain_required", autoPlanBlocked.Error);

        var pendingDuringExplain = WorkflowDecider.Decide(At(Column.Explain, Substate.Running), new TicketChangedCommand(3), WithAc);
        var explainCompletedWithPending = Done(pendingDuringExplain.State, OutcomeKind.Passed);
        Assert.Equal((Column.Explain, Substate.AwaitingUser, WorkflowReasons.TicketChanged, 1),
            (explainCompletedWithPending.State.Column, explainCompletedWithPending.State.Substate, explainCompletedWithPending.State.Reason, explainCompletedWithPending.State.Revision));

        // Loophole C: Rework(changeCode) from Explain requires HasPassedExplain even if an approved plan already exists.
        var changeCodeBlocked = WorkflowDecider.Decide(At(Column.Explain, Substate.Idle), new ReworkCommand(Scope: false, "Jump to code"), WithAc);
        Assert.Equal("explain_required", changeCodeBlocked.Error);
        Assert.DoesNotContain("changeCode", WorkflowDecider.AllowedActions(At(Column.Explain, Substate.Idle), hasConfirmedAc: true, hasApprovedPlan: true, hasPassedExplain: false));
        Assert.Contains("changeCode", WorkflowDecider.AllowedActions(At(Column.Explain, Substate.Idle), hasConfirmedAc: true, hasApprovedPlan: true, hasPassedExplain: true));
        var changeCodeAllowed = WorkflowDecider.Decide(At(Column.Explain, Substate.Idle), new ReworkCommand(Scope: false, "Adjust code"), WithAc with { HasPassedExplain = true });
        Assert.Null(changeCodeAllowed.Error);
        Assert.Equal(Column.Implement, Started(changeCodeAllowed));

        // HandBack in completed Explain/Idle (HasPassedExplain = true) must stay idle and never re-run Explain.
        var handBackAfterExplain = WorkflowDecider.Decide(At(Column.Explain, Substate.Idle), new RunStepCommand(HandBack: true), WithAc with { HasPassedExplain = true });
        Assert.Null(handBackAfterExplain.Error);
        Assert.False(handBackAfterExplain.Changed);
        Assert.Empty(handBackAfterExplain.Effects);

        // HandBack when Explain has NOT passed yet still runs Explain, and explicit RunStep still allows deliberate re-run.
        var handBackBeforeExplain = WorkflowDecider.Decide(At(Column.Explain, Substate.Idle), new RunStepCommand(HandBack: true), WithAc);
        Assert.True(handBackBeforeExplain.Changed);
        Assert.Equal(Column.Explain, Started(handBackBeforeExplain));

        var manualRerun = WorkflowDecider.Decide(At(Column.Explain, Substate.Idle), new RunStepCommand(HandBack: false), WithAc with { HasPassedExplain = true });
        Assert.True(manualRerun.Changed);
        Assert.Equal(Column.Explain, Started(manualRerun));
    }

    [Fact]
    public void Manual_revert_returns_to_done_only_from_manual_changes()
    {
        var manual = WorkflowDecider.Decide(At(Column.Done, Substate.Idle), new ManualChangesCommand(), WithAc).State;
        var reverted = WorkflowDecider.Decide(manual, new ManualRevertCommand(), WithAc);
        Assert.Equal((Column.Done, Substate.Idle, 1), (reverted.State.Column, reverted.State.Substate, reverted.State.Revision));
        Assert.False(WorkflowDecider.Decide(At(Column.Testing, Substate.Blocked), new ManualRevertCommand(), WithAc).Changed);
    }

    [Theory]
    [InlineData(Column.Explain)]
    [InlineData(Column.Plan)]
    [InlineData(Column.PlanReview)]
    [InlineData(Column.Implement)]
    [InlineData(Column.CodeReview)]
    public void Step_output_schemas_satisfy_strict_object_required_rules(Column step)
    {
        var spec = StepContracts.Spec(step);
        var root = System.Text.Json.Nodes.JsonNode.Parse(spec.Schema!)!;

        static void AssertStrict(System.Text.Json.Nodes.JsonNode node)
        {
            if (node is not System.Text.Json.Nodes.JsonObject obj)
            {
                return;
            }

            if (obj["properties"] is System.Text.Json.Nodes.JsonObject props)
            {
                Assert.True(obj["additionalProperties"]?.GetValue<bool>() == false);
                var required = (obj["required"] as System.Text.Json.Nodes.JsonArray ?? [])
                    .Select(r => r?.GetValue<string>())
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var (key, child) in props)
                {
                    Assert.Contains(key, required);
                    if (child is not null)
                    {
                        AssertStrict(child);
                    }
                }
            }

            if (obj["items"] is { } items)
            {
                AssertStrict(items);
            }
        }

        AssertStrict(root);
    }

    [Theory]
    [InlineData(WorkflowReasons.TestProtection)]
    [InlineData(WorkflowReasons.TestOutdated)]
    [InlineData(WorkflowReasons.TestCauseUnknown)]
    [InlineData(WorkflowReasons.TestsFailed)]
    public void Test_decisions_wait_for_the_user_and_cost_no_retry(string reason)
    {
        var used = At(Column.Testing) with { Used = new Budget(0, 3, 0, 3) };
        var waiting = Done(used, OutcomeKind.NeedsDecision, code: reason);
        Assert.Equal((Column.Testing, Substate.AwaitingUser, reason), (waiting.State.Column, waiting.State.Substate, waiting.State.Reason));
        Assert.Empty(waiting.Effects);
        Assert.Equal(used.Used, waiting.State.Used);
        Assert.Contains("fixTests", WorkflowDecider.AllowedActions(waiting.State, hasConfirmedAc: true, hasApprovedPlan: true));

        var fix = WorkflowDecider.Decide(waiting.State, new FixTestsCommand("note"), WithAc);
        Assert.Equal((Column.Implement, Substate.Running, 1), (fix.State.Column, fix.State.Substate, fix.State.Revision));
        Assert.Equal(used.Used, fix.State.Used);
        Assert.Equal("note", Assert.Single(fix.Effects.OfType<StartStepEffect>()).Note);
        Assert.Equal("ac_required", WorkflowDecider.Decide(waiting.State, new FixTestsCommand("note"), NoAc).Error);
    }

    [Fact]
    public void Only_a_protected_change_can_be_approved_and_the_tests_run_next()
    {
        var waiting = Done(At(Column.Testing), OutcomeKind.NeedsDecision, code: WorkflowReasons.TestProtection).State;
        Assert.Contains("approveTestChanges", WorkflowDecider.AllowedActions(waiting, true, true));
        var approved = WorkflowDecider.Decide(waiting, new ApproveTestChangesCommand(), WithAc);
        Assert.Equal((Column.Testing, Substate.Running), (approved.State.Column, approved.State.Substate));
        Assert.Equal(Column.Testing, Started(approved));

        foreach (var other in new[] { At(Column.Testing), At(Column.Done, Substate.Idle), waiting with { Reason = WorkflowReasons.TestOutdated } })
        {
            Assert.Equal("not_awaiting_test_changes", WorkflowDecider.Decide(other, new ApproveTestChangesCommand(), WithAc).Error);
        }
    }

    [Fact]
    public void The_last_check_before_done_sends_unapproved_test_changes_back_to_testing()
    {
        var d = Done(At(Column.CodeReview), OutcomeKind.NeedsDecision, code: WorkflowReasons.TestProtection);
        Assert.Equal((Column.Testing, Substate.AwaitingUser, WorkflowReasons.TestProtection), (d.State.Column, d.State.Substate, d.State.Reason));
        Assert.Empty(d.Effects);
    }

    [Fact]
    public void A_corrected_cause_changes_the_reason_and_starts_nothing()
    {
        var waiting = Done(At(Column.Testing), OutcomeKind.NeedsDecision, code: WorkflowReasons.TestCauseUnknown).State;
        var outdated = WorkflowDecider.Decide(waiting, new TestCauseChangedCommand(new StepOutcome(OutcomeKind.NeedsDecision, WorkflowReasons.TestOutdated)), WithAc);
        Assert.Equal((Substate.AwaitingUser, WorkflowReasons.TestOutdated), (outdated.State.Substate, outdated.State.Reason));
        Assert.Empty(outdated.Effects);
        var environment = WorkflowDecider.Decide(waiting, new TestCauseChangedCommand(new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.TestEnvironment)), WithAc);
        Assert.Equal((Substate.Blocked, WorkflowReasons.TestEnvironment), (environment.State.Substate, environment.State.Reason));
        Assert.Null(WorkflowDecider.Decide(environment.State, new FixTestsCommand("no, it is the code"), WithAc).Error);
        Assert.NotNull(WorkflowDecider.Decide(At(Column.Testing), new TestCauseChangedCommand(new StepOutcome(OutcomeKind.NeedsDecision)), WithAc).Error);
    }

    [Fact]
    public void A_newer_ticket_version_comes_before_a_test_decision()
    {
        var waiting = At(Column.Testing, Substate.AwaitingUser) with { Reason = WorkflowReasons.TestProtection, PendingTicketVersion = 2 };
        Assert.Equal("ticket_changed", WorkflowDecider.Decide(waiting, new ApproveTestChangesCommand(), WithAc).Error);
        Assert.Equal("ticket_changed", WorkflowDecider.Decide(waiting, new FixTestsCommand("x"), WithAc).Error);
        Assert.DoesNotContain("fixTests", WorkflowDecider.AllowedActions(waiting, true, true));
    }
}
