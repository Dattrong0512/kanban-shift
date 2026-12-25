using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Tests;

/// <summary>Rules that hold in every state of the workflow. Formal verification (D37) found the first cases that broke them.</summary>
public sealed class WorkflowRulesTests
{
    private static readonly RetryLimits Limits = new(3, 3, 3, 5);

    private static readonly string?[] Reasons =
    [
        null, WorkflowReasons.ConfirmAc, WorkflowReasons.ReviewQuestion, WorkflowReasons.ApproveImplementation, WorkflowReasons.TestProtection,
        WorkflowReasons.TestCauseUnknown, WorkflowReasons.TestEnvironment, WorkflowReasons.RetryBudgetExhausted, WorkflowReasons.ReviewInvalid, WorkflowReasons.ManualChanges,
        WorkflowReasons.TicketChanged, WorkflowReasons.ReviewerFailed,
    ];

    private static readonly Dictionary<string, WorkflowCommand> Commands = new(StringComparer.Ordinal)
    {
        ["start"] = new StartCommand(),
        ["cancel"] = new CancelCommand(),
        ["continue"] = new ContinueCommand(),
        ["runStep"] = new RunStepCommand(),
        ["startPlan"] = new DragCommand(Column.Plan),
        ["retry"] = new RetryCommand(),
        ["confirmAc"] = new ConfirmAcCommand(),
        ["answer"] = new AnswerCommand("Yes."),
        ["runTests"] = new RunTestsCommand(),
        ["approveTestChanges"] = new ApproveTestChangesCommand(),
        ["fixTests"] = new FixTestsCommand("Fix it."),
        ["approveImplementation"] = new ApproveImplementationCommand(),
        ["changeCode"] = new ReworkCommand(Scope: false, "Change it."),
        ["changeScope"] = new ReworkCommand(Scope: true, "Change it."),
    };

    private static IEnumerable<(WorkflowState State, DecideContext Context)> All()
    {
        bool[] both = [false, true];
        SkippedSteps[] skips = [SkippedSteps.None, SkippedSteps.Explain, SkippedSteps.PlanReview, SkippedSteps.Explain | SkippedSteps.Plan | SkippedSteps.PlanReview];
        return from column in Enum.GetValues<Column>()
               from substate in Enum.GetValues<Substate>()
               from reason in Reasons
               from skipped in skips
               from hasAc in both
               from hasPlan in both
               from passedExplain in both
               from requireApproval in both
               from userApproved in both
               where column != Column.Backlog || substate == Substate.Idle
               select (WorkflowState.New with
               {
                   Column = column,
                   Substate = substate,
                   Reason = reason,
                   Skipped = skipped.Before(column),
               }, new DecideContext(hasAc, Limits, hasPlan, HasPassedExplain: passedExplain)
               {
                   RequirePlanApproval = requireApproval,
                   PlanApprovedByUser = userApproved,
               });
    }

    [Fact]
    public void Every_action_that_a_ticket_offers_is_accepted()
    {
        var refused = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (s, ctx) in All())
        {
            foreach (var action in WorkflowDecider.AllowedActions(s, ctx.HasConfirmedAc, ctx.HasApprovedPlan, ctx.HasPassedExplain, ctx.RequirePlanApproval, ctx.PlanApprovedByUser))
            {
                if (WorkflowDecider.Decide(s, Commands[action], ctx).Error is { } error)
                {
                    refused.Add($"{action} in {s.Column}/{s.Substate}/{s.Reason}: {error}");
                }
            }
        }

        Assert.Empty(refused);
    }

    [Fact]
    public void Code_that_starts_without_the_wanted_approval_always_shows_the_skipped_plan_review()
    {
        var silent = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (s, ctx) in All().Where(x => x.Context is { RequirePlanApproval: true, PlanApprovedByUser: false } && WorkflowDecider.Index(x.State.Column) < WorkflowDecider.Index(Column.Implement)))
        {
            foreach (var (name, command) in Commands.Append(new("skip", new DragCommand(Column.Implement, Skip: true))).Where(c => c.Key != "approveImplementation"))
            {
                var next = WorkflowDecider.Decide(s, command, ctx).State;
                if (next.Column == Column.Implement && !next.Skipped.Has(SkippedSteps.PlanReview))
                {
                    silent.Add($"{name} in {s.Column}/{s.Substate}/{s.Reason}");
                }
            }
        }

        Assert.Empty(silent);
    }
}
