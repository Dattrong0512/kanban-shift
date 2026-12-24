using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Workflow;

/// <summary>D35: decisions about failed tests, changed tests and acceptance criteria.</summary>
internal static class TestTriageEndpoints
{
    public static void MapTestTriage(this IEndpointRouteBuilder workflow)
    {
        workflow.MapGet("/test-changes", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            WorkflowModule.Run(() => engine.GetTestChangesAsync(ticketId, ct)));
        workflow.MapPost("/test-changes/approve", (string ticketId, TestChangesRequestDto body, WorkflowEngine engine, CancellationToken ct) =>
            WorkflowModule.Run(() => engine.ApproveTestChangesAsync(ticketId, body.Hash, ct)));
        workflow.MapPost("/test-changes/reject", (string ticketId, TestChangesRequestDto body, WorkflowEngine engine, CancellationToken ct) =>
            WorkflowModule.Run(() => engine.RejectTestChangesAsync(ticketId, body.Hash, ct)));
        workflow.MapPost("/test-decision", (string ticketId, TestDecisionRequest body, WorkflowEngine engine, CancellationToken ct) =>
            WorkflowModule.Run(() => engine.DecideTestsAsync(ticketId, body.Action, body.ResultId, ct)));
        workflow.MapPut("/test-cause", (string ticketId, TestCauseRequest body, WorkflowEngine engine, CancellationToken ct) =>
            WorkflowModule.Run(() => engine.SetTestCauseAsync(ticketId, body, ct)));
        workflow.MapGet("/acceptance", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            WorkflowModule.Run(() => engine.GetAcceptanceAsync(ticketId, ct)));
        workflow.MapPut("/acceptance/{criterionId}", (string ticketId, string criterionId, ConfirmCriterionRequest body, WorkflowEngine engine, CancellationToken ct) =>
            WorkflowModule.Run(() => engine.ConfirmCriterionAsync(ticketId, criterionId, body, ct)));
    }
}
