using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;
using static KanbanShift.Tests.WorkflowTests;

namespace KanbanShift.Tests;

public sealed class WorkflowRunStepTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hand_back_runs_the_idle_step_but_stop_waits_for_an_explicit_run(bool handBack)
    {
        await using var env = await SessionsTests.SetupAsync(description: WithAc);
        Script(env.Claude,
            new { match = "Current step: Explain.", structured = new { summary = "Login.", acceptanceCriteria = Array.Empty<string>(), questions = Array.Empty<string>() } },
            new { match = "Current step: Plan.", delayMs = 30_000, structured = Plan });

        var ticket = $"/api/tickets/{env.Tickets[0]}";
        await env.Ctx.JsonAsync(HttpMethod.Post, $"{ticket}/workflow/start", new
        {
            workspaceMode = "worktree",
            codeProvider = "claudeCode",
            openTerminal = true,
        });
        var terminal = await env.Ctx.JsonAsync(HttpMethod.Post, $"{ticket}/terminals", new { provider = "claudeCode" });
        var id = terminal.GetProperty("terminalId").GetString();
        Assert.True(terminal.GetProperty("holdsWorkspaceLease").GetBoolean());
        var stopped = await env.Ctx.JsonAsync(HttpMethod.Post, $"/api/terminals/{id}/{(handBack ? "hand-back" : "stop")}");
        Assert.False(stopped.GetProperty("holdsWorkspaceLease").GetBoolean());
        if (!handBack)
        {
            var idle = await GetAsync(env);
            Assert.Equal("explain/idle", State(idle));
            Assert.Empty(idle.GetProperty("steps").EnumerateArray());
            Assert.Contains("runStep", idle.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
            await env.Ctx.JsonAsync(HttpMethod.Post, $"{ticket}/workflow/runStep");
        }

        await MoveToPlanAfterExplainAsync(env);
        var plan = await WaitAsync(env, "plan/running");
        Assert.Single(plan.GetProperty("steps").EnumerateArray(), step => step.GetProperty("step").GetString() == "explain");
        await env.Ctx.JsonAsync(HttpMethod.Post, $"{ticket}/workflow/cancel");
    }

    [Theory]
    [InlineData(Column.Plan, false, "ac_required")]
    [InlineData(Column.PlanReview, false, "ac_required")]
    [InlineData(Column.Implement, false, "ac_required")]
    [InlineData(Column.Implement, true, "plan_required")]
    public void Manual_run_and_hand_back_respect_the_same_gates(Column column, bool confirmed, string code)
    {
        var idle = WorkflowState.New.To(column, Substate.Idle);
        var ctx = new DecideContext(confirmed, new RetryLimits());
        Assert.DoesNotContain("runStep", WorkflowDecider.AllowedActions(idle, confirmed));
        Assert.Equal(code, WorkflowDecider.Decide(idle, new RunStepCommand(), ctx).Error);
        Assert.False(WorkflowDecider.Decide(idle, new RunStepCommand(HandBack: true), ctx).Changed);
        Assert.Contains("runStep", WorkflowDecider.AllowedActions(idle, true, true));
    }

    [Fact]
    public void Only_idle_steps_can_run_and_testing_keeps_its_existing_action()
    {
        var ctx = new DecideContext(true, new RetryLimits(), true);
        foreach (var column in Enum.GetValues<Column>())
        {
            foreach (var substate in Enum.GetValues<Substate>())
            {
                var state = WorkflowState.New.To(column, substate);
                var decision = WorkflowDecider.Decide(state, new RunStepCommand(), ctx);
                var eligible = substate == Substate.Idle && column is not (Column.Done or Column.Backlog);
                Assert.Equal(eligible, decision.Changed);
                Assert.Equal(eligible && column != Column.Testing, WorkflowDecider.AllowedActions(state, true, true).Contains("runStep"));
                if (eligible)
                {
                    Assert.Equal(column, Assert.IsType<StartStepEffect>(Assert.Single(decision.Effects)).Step);
                }
            }
        }
    }
}
