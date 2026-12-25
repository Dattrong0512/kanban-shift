using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Git;

internal static class PullRequestEndpoints
{
    internal sealed record Refresh(string CheckoutId, bool CreateDraft);

    public static void Map(IEndpointRouteBuilder api)
    {
        var routes = api.MapGroup("/tickets/{ticketId}/pull-request");
        routes.MapGet("", async (string ticketId, string branch, PullRequestTracker tracker, CancellationToken ct) =>
            Results.Ok(new { snapshot = await tracker.CachedAsync(ticketId, branch, ct).ConfigureAwait(false) }));
        routes.MapPost("", async (string ticketId, Refresh request, ITickets tickets, IProjectsFacade projects,
            CheckoutService checkouts, PullRequestTracker tracker, CancellationToken ct) =>
        {
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
            if (ticket is null || await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false) is not { } project)
            {
                return Results.NotFound();
            }

            try
            {
                var checkout = (await checkouts.ListAsync(project, ct).ConfigureAwait(false))
                    .Find(c => c.Id == request.CheckoutId && c.TicketId == ticketId && !c.Missing && c.Branch is not null);
                if (checkout is null)
                {
                    return Results.Conflict(new { error = "The ticket checkout changed. Refresh the checkout list." });
                }

                var origin = await GitRunner.RunAsync(checkout.Path, ["remote", "get-url", "origin"], readOnly: true, ct: ct).ConfigureAwait(false);
                var repo = GitHubCli.Repository(origin.Ok ? origin.Stdout : "");
                var snapshot = await tracker.RefreshAsync(ticket.Id, project.Id, checkout.Branch!, repo, request.CreateDraft,
                    ticket.IssueKey + ": " + ticket.Title, false, ct).ConfigureAwait(false);
                return Results.Ok(new { snapshot });
            }
            catch (GitOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = ex.Code });
            }
        });
    }
}
