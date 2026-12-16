using System.Net;
using System.Text.Json;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

/// <summary>Regression tests for Codex Round 1 Batch A workflow integrity and lifecycle findings.</summary>
public sealed class CodexReviewWorkflowTests
{
    [Fact]
    public void F01_Decider_blocks_implement_and_done_without_confirmed_ac_and_approved_plan()
    {
        var noAc = new DecideContext(false, new RetryLimits(), false);
        var acOnly = new DecideContext(true, new RetryLimits(), false);
        var ready = new DecideContext(true, new RetryLimits(), true);

        var explainWaiting = WorkflowState.New with
        {
            Column = Column.Explain,
            Substate = Substate.AwaitingUser,
            Reason = WorkflowReasons.ConfirmAc,
        };
        Assert.DoesNotContain("changeCode", WorkflowDecider.AllowedActions(explainWaiting, false, false));
        var rejectNoAc = WorkflowDecider.Decide(explainWaiting, new ReworkCommand(false, "Skip ahead"), noAc);
        Assert.Equal("ac_required", rejectNoAc.Error);
        Assert.False(rejectNoAc.Changed);

        var planning = WorkflowState.New with
        {
            Column = Column.Plan,
            Substate = Substate.Running,
        };
        Assert.DoesNotContain("changeCode", WorkflowDecider.AllowedActions(planning, true, false));
        var rejectNoPlan = WorkflowDecider.Decide(planning, new ReworkCommand(false, "Skip plan"), acOnly);
        Assert.Equal("plan_required", rejectNoPlan.Error);
        Assert.False(rejectNoPlan.Changed);

        // Final Code Review / Done gate independently enforces confirmed AC and an approved plan.
        var reviewing = WorkflowState.New with
        {
            Column = Column.CodeReview,
            Substate = Substate.Running,
        };
        var blockedNoAc = WorkflowDecider.Decide(reviewing, new StepCompletedCommand(Column.CodeReview, 1, new StepOutcome(OutcomeKind.Passed)), noAc);
        Assert.Equal((Column.CodeReview, Substate.Blocked), (blockedNoAc.State.Column, blockedNoAc.State.Substate));
        var blockedNoPlan = WorkflowDecider.Decide(reviewing, new StepCompletedCommand(Column.CodeReview, 1, new StepOutcome(OutcomeKind.Passed)), acOnly);
        Assert.Equal((Column.CodeReview, Substate.Blocked), (blockedNoPlan.State.Column, blockedNoPlan.State.Substate));
        var done = WorkflowDecider.Decide(reviewing, new StepCompletedCommand(Column.CodeReview, 1, new StepOutcome(OutcomeKind.Passed)), ready);
        Assert.Equal((Column.Done, Substate.Idle), (done.State.Column, done.State.Substate));
        Assert.Contains("changeCode", WorkflowDecider.AllowedActions(done.State, true, true));

        // ReviewGate rejects empty acceptance criteria.
        var emptyReview = new StepContracts.ReviewOutput("approved", "Looks fine.", [], []);
        Assert.Contains(StepContracts.ReviewGate(emptyReview, []), p => p.Contains("acceptance criteria", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task F01_Change_code_is_rejected_during_confirm_ac_and_plan_until_plan_is_approved()
    {
        await using var env = await SessionsTests.SetupAsync();
        Script(env.Claude,
            new
            {
                match = "Current step: Explain.",
                structured = new
                {
                    summary = "Sign-in.",
                    acceptanceCriteria = new[] { "Sign in works", "Wrong password shows an error" },
                    questions = Array.Empty<string>(),
                },
            },
            new
            {
                match = "Current step: Plan.",
                delayMs = 30_000,
                structured = Plan,
            });

        await StartAsync(env);
        var explain = await WaitAsync(env, "explain/awaitingUser");
        Assert.Equal("confirmAc", explain.GetProperty("reason").GetString());
        Assert.DoesNotContain("changeCode", explain.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        var acRejected = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Implement without AC",
        }, HttpStatusCode.Conflict);
        Assert.Equal("ac_required", acRejected.GetProperty("code").GetString());
        Assert.Equal("explain/awaitingUser", State(await GetAsync(env)));

        await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/confirm-ac", new
        {
            items = new[] { "Sign in works", "Wrong password shows an error" },
        });
        var planning = await WaitAsync(env, "plan/running");
        Assert.DoesNotContain("changeCode", planning.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));

        var planRejected = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{env.Tickets[0]}/workflow/changeCode", new
        {
            text = "Implement without an approved plan",
        }, HttpStatusCode.Conflict);
        Assert.Equal("plan_required", planRejected.GetProperty("code").GetString());
        var after = await GetAsync(env);
        Assert.Equal("plan/running", State(after));
        Assert.DoesNotContain(after.GetProperty("steps").EnumerateArray(), s => s.GetProperty("step").GetString() == "implement");
    }
}
