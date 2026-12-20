using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Tickets;

public sealed record ImportTicketsRequest(IReadOnlyList<string>? IssueKeys);

public sealed class TicketsModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<ITickets, TicketsService>();
        services.AddSingleton<KanbanShift.Infrastructure.Events.IEventHandler, WorkflowMirror>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var project = api.MapGroup("/projects/{projectId}/tickets");
        project.MapGet("", async (string projectId, IProjectsFacade projects, ITickets tickets, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            return Results.Ok(await tickets.ListAsync(projectId, ct).ConfigureAwait(false));
        });
        project.MapPost("/import", async (string projectId, ImportTicketsRequest body, IProjectsFacade projects, ITickets tickets,
            CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            try
            {
                return Results.Ok(await tickets.ImportAsync(projectId, body.IssueKeys ?? [], ct).ConfigureAwait(false));
            }
            catch (JiraException ex)
            {
                return IssueTracking.IssueTrackingModule.Error(ex);
            }
        });

        var ticket = api.MapGroup("/tickets/{ticketId}");
        ticket.MapGet("", async (string ticketId, ITickets tickets, CancellationToken ct) =>
            await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is { } detail ? Results.Ok(detail) : UnknownTicket());
        ticket.MapPost("/refresh", async (string ticketId, ITickets tickets, CancellationToken ct) =>
        {
            try
            {
                return await tickets.RefreshAsync(ticketId, ct).ConfigureAwait(false) is { } result ? Results.Ok(result) : UnknownTicket();
            }
            catch (JiraException ex)
            {
                return IssueTracking.IssueTrackingModule.Error(ex);
            }
        });
        ticket.MapGet("/comments", async (string ticketId, int? startAt, ITickets tickets, IIssueTracker tracker, CancellationToken ct) =>
        {
            var detail = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
            if (detail is null)
            {
                return UnknownTicket();
            }

            return await IssueTracking.IssueTrackingModule.Run(async () =>
            {
                var connection = await tracker.GetConnectionAsync(ct).ConfigureAwait(false);
                if (connection.Status is JiraConnectionStatus.Connected or JiraConnectionStatus.Error
                    && !string.IsNullOrEmpty(connection.CloudId)
                    && !JiraSiteIdentity.Matches(detail.JiraCloudId, detail.JiraUrl, connection.CloudId, connection.SiteUrl))
                {
                    throw JiraSiteIdentity.Mismatch(detail.IssueKey, detail.JiraUrl, detail.JiraCloudId);
                }

                return await tracker.GetCommentsAsync(detail.IssueKey, startAt ?? 0, 50, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        });
        ticket.MapDelete("", async (string ticketId, ITickets tickets, IEnumerable<ITicketRemovalHook> removalHooks, CancellationToken ct) =>
        {
            if (!await tickets.RemoveAsync(ticketId, ct).ConfigureAwait(false))
            {
                return UnknownTicket();
            }

            foreach (var hook in removalHooks)
            {
                await hook.OnTicketRemovedAsync(ticketId, ct).ConfigureAwait(false);
            }

            return Results.NoContent();
        });
    }

    private static IResult UnknownProject() => Results.Json(new
    {
        error = "Project not found.",
        code = "unknown_project",
    }, statusCode: StatusCodes.Status404NotFound);

    private static IResult UnknownTicket() => Results.Json(new
    {
        error = "Ticket not found.",
        code = "unknown_ticket",
    }, statusCode: StatusCodes.Status404NotFound);
}
