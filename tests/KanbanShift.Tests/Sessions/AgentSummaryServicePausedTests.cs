using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.AgentSummaries;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Tests;

/// <summary>Terminal summary pause reporting must reflect actual workspace-lease waits, not terminal presence alone.</summary>
public sealed class AgentSummaryServicePausedTests
{
    private static WorkflowCardDto Card(Column column, Substate substate, string? waiting = null) =>
        new("t-1", column, substate, null, 1, "PROJ-1", ProviderKind.ClaudeCode, null, null, 1000)
        {
            Waiting = waiting,
        };

    private static StructuredSessionTracker.StructuredSummarySnapshot Structured(SessionStatus status, string? statusCode) =>
        new("s-1", "p-1", "t-1", ProviderKind.ClaudeCode, null, null, "code", status, statusCode, null, null, false, null, 1000);

    [Fact]
    public void Terminal_lease_alone_does_not_report_paused_while_workflow_runs_or_awaits_user()
    {
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(true, Card(Column.Plan, Substate.Running), null));
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(true, Card(Column.Implement, Substate.AwaitingUser), null));
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(true, Card(Column.Testing, Substate.Idle), null));
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(true, Card(Column.CodeReview, Substate.Running), null));
    }

    [Fact]
    public void Real_queue_waits_are_not_masked_as_terminal_pause()
    {
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(
            true,
            Card(Column.Implement, Substate.Running, WorkflowWaiting.AgentSlot),
            Structured(SessionStatus.Queued, SessionQueueCodes.ConcurrencyLimit)));
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(
            true,
            Card(Column.Implement, Substate.Running, WorkflowWaiting.SubscriptionLimit),
            Structured(SessionStatus.Queued, SessionQueueCodes.SubscriptionLimit)));
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(
            true,
            Card(Column.Implement, Substate.Running),
            Structured(SessionStatus.Running, SessionQueueCodes.WorkspaceBusy)));
    }

    [Fact]
    public void Actual_workspace_busy_with_terminal_lease_reports_paused()
    {
        Assert.True(AgentSummaryService.IsWorkflowPausedForTerminal(
            true,
            Card(Column.Implement, Substate.Running, WorkflowWaiting.WorkspaceBusy),
            null));
        Assert.True(AgentSummaryService.IsWorkflowPausedForTerminal(
            true,
            Card(Column.Explain, Substate.Idle),
            Structured(SessionStatus.Queued, SessionQueueCodes.WorkspaceBusy)));
        Assert.False(AgentSummaryService.IsWorkflowPausedForTerminal(
            false,
            Card(Column.Implement, Substate.Running, WorkflowWaiting.WorkspaceBusy),
            Structured(SessionStatus.Queued, SessionQueueCodes.WorkspaceBusy)));
    }
}
