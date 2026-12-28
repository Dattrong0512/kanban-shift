using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Workflow;

internal sealed record LeadMessageRequest(string? Text, string? RequestId = null);

internal sealed record LeadProposalDecisionRequest(string? ContentHash = null);

/// <summary>D45: the side chat with the Lead of a ticket. Only the signed-in user reaches these; an agent has no tool for them.</summary>
internal static class LeadChatEndpoints
{
    public static void MapLeadChat(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/tickets/{ticketId}/lead-chat");
        g.MapGet("", (string ticketId, LeadChat chat, CancellationToken ct) => WorkflowModule.Run(() => chat.GetAsync(ticketId, ct)));
        g.MapPost("/messages", (string ticketId, LeadMessageRequest body, LeadChat chat, CancellationToken ct) =>
            WorkflowModule.Run(() => chat.AskAsync(ticketId, body.Text ?? "", body.RequestId, ct)));
        g.MapPost("/messages/{id}/retry", (string ticketId, string id, LeadChat chat, CancellationToken ct) =>
            WorkflowModule.Run(() => chat.RetryMessageAsync(ticketId, id, ct)));
        g.MapPost("/proposals/{id}/{action}", (string ticketId, string id, string action, LeadProposalDecisionRequest body, LeadChat chat, CancellationToken ct) =>
            WorkflowModule.Run(() => chat.DecideProposalAsync(ticketId, id, action, body.ContentHash, ct)));
    }
}
