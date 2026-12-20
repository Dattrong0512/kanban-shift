using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Tests;

/// <summary>D26: commit message and PR description come from a fixed template (no LLM), the same every time.</summary>
public sealed class WorkflowDeliveryTest
{
    private static readonly TicketDetailDto Ticket = new("t1", "p1", "PROJ-102", " Sign in with SSO ", "Story", null, [], "In Progress",
        "https://example.atlassian.net/browse/PROJ-102", "done", "idle", 1, "", true, [], [], null, 0);

    private static PlanDto Plan(string markdown) => new("pl1", 2, 1, markdown, [], "h", "approved", "agent", 0, 1);

    [Fact]
    public void Commit_message_is_key_title_and_the_plans_first_paragraph()
    {
        var plan = Plan("# Plan\n\nAdd an SSO button to the login page\nand call the identity provider.\n\n## Steps\n- one\n");

        Assert.Equal("PROJ-102: Sign in with SSO\n\nAdd an SSO button to the login page and call the identity provider.",
            WorkflowEngine.CommitMessage(Ticket, plan));
        Assert.Equal("PROJ-102: Sign in with SSO", WorkflowEngine.CommitMessage(Ticket, null));
    }

    [Theory]
    [InlineData("## Steps\n- a\n- b\n1. c\n")]
    [InlineData("```\ncode only\n```\n")]
    [InlineData("   \n")]
    public void Plans_without_prose_add_no_summary(string markdown)
    {
        Assert.Null(WorkflowEngine.PlanSummary(markdown));
    }

    [Fact]
    public void Long_summaries_are_cut_at_a_word()
    {
        var summary = WorkflowEngine.PlanSummary(string.Join(' ', Enumerable.Repeat("word", 200)))!;

        Assert.True(summary.Length <= 300);
        Assert.EndsWith("word…", summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Pr_description_has_ticket_ac_plan_tests_and_review()
    {
        var review = new ReviewResultDto("r1", "code", 1, 1, 2, "approved", "passed", "Looks good.",
            [new ReviewFindingDto("F-1", "minor", "src/login.ts", 12, "Rename variable", "")],
            [new ReviewAcResultDto("AC-1", "met", "test"), new ReviewAcResultDto("AC-2", "unclear", "")], [], 10)
        {
            Resolved = ["F-1"],
        };
        var test = new TestResultDto("x1", 1, "passed", null, "a", "a", 5, 6,
            [new TestCommandResultDto("unit", "npm test", true, 0, false, 1234, "")]);
        var workflow = new WorkflowDto("t1", "p1", Column.Done, Substate.Idle, null, null, 1, new RetryBudgetDto(0, 0, 0, 0, new RetryLimits()), "C:/wt",
            WorkspaceMode.Worktree, "PROJ-102-sign-in", null, null, [], new WorkflowAcDto(1, "jira", "confirmed",
                [new AcItemDto("AC-1", "SSO button"), new AcItemDto("AC-2", "Errors shown")]), Plan("Add SSO."), [review], [])
        {
            Tests = [test],
        };

        var md = WorkflowEngine.PrDescription(Ticket, workflow);

        Assert.StartsWith("## PROJ-102: Sign in with SSO\n\nJira: https://example.atlassian.net/browse/PROJ-102\n", md, StringComparison.Ordinal);
        Assert.Contains("- [x] **AC-1** SSO button\n", md, StringComparison.Ordinal);
        Assert.Contains("- [ ] **AC-2** Errors shown (unclear)\n", md, StringComparison.Ordinal);
        Assert.Contains("### Summary\n\nAdd SSO.\n", md, StringComparison.Ordinal);
        Assert.Contains("<details><summary>Plan (v2)</summary>", md, StringComparison.Ordinal);
        Assert.Contains("- `npm test`: passed, 1.2 s\n", md, StringComparison.Ordinal);
        Assert.Contains("Verdict: **passed**: Looks good.", md, StringComparison.Ordinal);
        Assert.Contains("- **minor** Rename variable (`src/login.ts:12`) (resolved)\n", md, StringComparison.Ordinal);
        Assert.Equal(md, WorkflowEngine.PrDescription(Ticket, workflow));

        var withBase = workflow with { BaseBranch = "origin/develop" };
        var mdWithBase = WorkflowEngine.PrDescription(Ticket, withBase);
        Assert.Contains("Branch: `PROJ-102-sign-in` → `origin/develop`\n", mdWithBase, StringComparison.Ordinal);

        var withFallbackBase = WorkflowEngine.PrDescription(Ticket, workflow, "origin/main");
        Assert.Contains("Branch: `PROJ-102-sign-in` → `origin/main`\n", withFallbackBase, StringComparison.Ordinal);
    }
}
