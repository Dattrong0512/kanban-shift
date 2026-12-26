using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Workflow;

internal sealed record WriterMessageRequest(string? Text);

internal sealed record WriterDecisionRequest(string? RequestId, string? Choice);

/// <summary>D43: who writes in the workspace of a ticket.</summary>
internal static class WriterEndpoints
{
    public static void MapWriter(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/tickets/{ticketId}/writer");
        g.MapGet("", (string ticketId, WorkspaceWriter writer, CancellationToken ct) => WorkflowModule.Run(() => writer.GetAsync(ticketId, ct)));
        g.MapPost("/request", (string ticketId, WriterMessageRequest body, WorkspaceWriter writer, CancellationToken ct) => WorkflowModule.Run(async () => new
        {
            outcome = await writer.AskAsync(ticketId, body.Text ?? "", ct).ConfigureAwait(false) switch
            {
                TicketMessageOutcome.Sent => "sent",
                TicketMessageOutcome.Queued => "queued",
                _ => "needsDecision",
            },
        }));
        g.MapPost("/decide", (string ticketId, WriterDecisionRequest body, WorkspaceWriter writer, CancellationToken ct) =>
            WorkflowModule.Run(() => writer.DecideAsync(ticketId, body.RequestId ?? "", body.Choice ?? "", ct)));
        g.MapPost("/cancel-takeover", (string ticketId, WorkspaceWriter writer, CancellationToken ct) =>
            WorkflowModule.Run(() => writer.CancelTakeoverAsync(ticketId, ct)));
        g.MapPost("/resume", (string ticketId, WorkspaceWriter writer, CancellationToken ct) => WorkflowModule.Run(() => writer.ResumeAsync(ticketId, ct)));
        g.MapPost("/cancel-wait", (string ticketId, WorkspaceWriter writer, CancellationToken ct) =>
            WorkflowModule.Run(() => writer.CancelWaitAsync(ticketId, ct)));
        g.MapDelete("/queue/{id}", (string ticketId, string id, WorkspaceWriter writer, CancellationToken ct) =>
            WorkflowModule.Run(() => writer.RemoveQueuedAsync(ticketId, id, ct)));
    }
}
