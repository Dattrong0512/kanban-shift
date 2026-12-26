using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Git;

internal static class LocalWorkspaceEndpoints
{
    internal sealed record ApplyRequest(string? Mode, string? Token);

    public static void MapEndpoints(IEndpointRouteBuilder api)
    {
        var local = api.MapGroup("/tickets/{ticketId}/local");

        local.MapGet("", (string ticketId, ITickets tickets, IProjectsFacade projects, LocalWorkspace workspace, CancellationToken ct) =>
            WithTicketProjectAsync(ticketId, tickets, projects,
                async project => Results.Ok(await workspace.PreviewAsync(project, ticketId, ct).ConfigureAwait(false)), ct));

        local.MapPost("", (string ticketId, ApplyRequest body, ITickets tickets, IProjectsFacade projects, LocalWorkspace workspace,
            CancellationToken ct) =>
            WithTicketProjectAsync(ticketId, tickets, projects,
                async project => Results.Ok(await workspace.ApplyAsync(project, ticketId, body.Mode, body.Token, ct).ConfigureAwait(false)), ct));
    }

    private static async Task<IResult> WithTicketProjectAsync(string ticketId, ITickets tickets, IProjectsFacade projects,
        Func<ProjectDto, Task<IResult>> action, CancellationToken ct)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);

        if (ticket is null)
        {
            return Results.Json(new { error = "Ticket not found.", code = "ticket_not_found" }, statusCode: StatusCodes.Status404NotFound);
        }

        return await GitEndpoints.WithProjectAsync(ticket.ProjectId, projects, action, ct).ConfigureAwait(false);
    }
}
