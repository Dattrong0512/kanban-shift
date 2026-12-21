using System.Text.Json.Nodes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.AgentSummaries;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Tests;

/// <summary>Terminal summary pause reporting and structured live token-usage propagation.</summary>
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

    [Fact]
    public void BuildFromStructured_populates_live_token_usage_for_claude_and_codex()
    {
        var tracker = new StructuredSessionTracker(new SecretRedactor(), TimeProvider.System);
        var claudeUsage = JsonNode.Parse(
            """{"usage":{"input_tokens":1200,"cache_read_input_tokens":8000,"cache_creation_input_tokens":500,"output_tokens":350},"costUsd":0.42}""");

        tracker.OnStatusChanged("s-live-1", "p-1", "t-1", ProviderKind.ClaudeCode, "claude-sonnet-4-6", "medium", AgentMode.Write, null, SessionStatus.Running, null, null);
        tracker.OnUsage("s-live-1", "p-1", "t-1", ProviderKind.ClaudeCode, "claude-sonnet-4-6", "medium", AgentMode.Write, null, claudeUsage);

        var snap = tracker.SnapshotForTicket("t-1");
        Assert.NotNull(snap);
        Assert.NotNull(snap!.TokenUsage);

        var dto = AgentSummaryService.BuildFromStructured(snap, Card(Column.Implement, Substate.Running), hasTerminalLease: false);
        Assert.NotNull(dto.TokenUsage);
        Assert.Equal(1200, dto.TokenUsage!.InputTokens);
        Assert.Equal(350, dto.TokenUsage.OutputTokens);
        Assert.Equal(8000, dto.TokenUsage.CacheReadInputTokens);
        Assert.Equal(500, dto.TokenUsage.CacheCreationInputTokens);
        Assert.Equal(10050, dto.TokenUsage.TotalTokens);
        Assert.Equal(200_000, dto.TokenUsage.ContextWindow);
        Assert.Equal(0.42m, dto.TokenUsage.ReportedCostUsd);

        // Switching to a new session on the same ticket clears prior token usage before new usage arrives.
        tracker.OnStatusChanged("s-live-2", "p-1", "t-1", ProviderKind.Codex, "gpt-5.2-codex", "high", AgentMode.Write, null, SessionStatus.Running, null, null);
        var resetSnap = tracker.SnapshotForTicket("t-1");
        Assert.Null(resetSnap!.TokenUsage);

        var codexUsage = JsonNode.Parse(
            """{"last":{"inputTokens":6000,"cachedInputTokens":3000,"outputTokens":400,"totalTokens":6400},"modelContextWindow":200000}""");
        tracker.OnUsage("s-live-2", "p-1", "t-1", ProviderKind.Codex, "gpt-5.2-codex", "high", AgentMode.Write, null, codexUsage);

        var codexDto = AgentSummaryService.BuildFromStructured(tracker.SnapshotForTicket("t-1")!, null, hasTerminalLease: false);
        Assert.NotNull(codexDto.TokenUsage);
        Assert.Equal(6000, codexDto.TokenUsage!.InputTokens);
        Assert.Equal(400, codexDto.TokenUsage.OutputTokens);
        Assert.Equal(3000, codexDto.TokenUsage.CacheReadInputTokens);
        Assert.Equal(6400, codexDto.TokenUsage.TotalTokens);
        Assert.Equal(200_000, codexDto.TokenUsage.ContextWindow);
        Assert.Null(codexDto.TokenUsage.ReportedCostUsd);
    }
}
