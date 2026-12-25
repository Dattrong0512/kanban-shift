using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Git;

internal static class PullRequestEndpoints
{
    private const long MaxUploadRequestBytes = 160_000_000;

    internal sealed record Refresh(string CheckoutId, bool CreateDraft);

    internal sealed record StepExecutionRequest(string Step, PullRequestFlowRequest Flow);

    public static void Map(IEndpointRouteBuilder api)
    {
        var routes = api.MapGroup("/tickets/{ticketId}/pull-request");

        routes.MapGet("", async (string ticketId, string branch, PullRequestTracker tracker, CancellationToken ct) =>
            Results.Ok(new { snapshot = await tracker.CachedAsync(ticketId, branch, ct).ConfigureAwait(false) }));

        routes.MapGet("/prepare", async (
            string ticketId,
            string checkoutId,
            ITickets tickets,
            IProjectsFacade projects,
            IWorkflow workflows,
            CheckoutService checkouts,
            PullRequestFlowService flow,
            CancellationToken ct) =>
        {
            var resolved = await ResolveCheckoutAsync(ticketId, checkoutId, tickets, projects, checkouts, ct).ConfigureAwait(false);
            if (resolved.Error is not null)
            {
                return resolved.Error;
            }

            try
            {
                var workflow = await workflows.GetAsync(ticketId, ct).ConfigureAwait(false);
                var data = await flow.PrepareAsync(resolved.Project!, resolved.Checkout!, resolved.Ticket!, workflow, ct).ConfigureAwait(false);
                return Results.Ok(data);
            }
            catch (GitOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = ex.Code });
            }
        });

        routes.MapGet("/evidence/{evidenceId}", async (
            string ticketId,
            string evidenceId,
            HttpContext http,
            PullRequestEvidence evidence,
            CancellationToken ct) =>
        {
            var image = await evidence.ReadImageAsync(ticketId, evidenceId, ct).ConfigureAwait(false);
            if (image is null)
            {
                return Results.NotFound(new { error = "Evidence image was not found or was deleted.", code = "not_found" });
            }

            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.File(image.Value.Data, image.Value.ContentType);
        });

        routes.MapPost("", async (
            string ticketId,
            Refresh request,
            ITickets tickets,
            IProjectsFacade projects,
            CheckoutService checkouts,
            PullRequestFlowService flow,
            PullRequestTracker tracker,
            CancellationToken ct) =>
        {
            var resolved = await ResolveCheckoutAsync(ticketId, request.CheckoutId, tickets, projects, checkouts, ct).ConfigureAwait(false);
            if (resolved.Error is not null)
            {
                return resolved.Error;
            }

            try
            {
                var remote = await flow.ResolveCheckoutRemoteAsync(resolved.Project!, resolved.Checkout!, ct).ConfigureAwait(false);
                var snapshot = await tracker.RefreshAsync(
                    resolved.Ticket!.Id,
                    resolved.Project!.Id,
                    resolved.Checkout!.Branch!,
                    remote,
                    request.CreateDraft,
                    resolved.Ticket.IssueKey + ": " + resolved.Ticket.Title,
                    resolved.Project.DefaultBaseBranch,
                    false,
                    ct).ConfigureAwait(false);
                return Results.Ok(new { snapshot });
            }
            catch (GitOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = ex.Code });
            }
        });

        routes.MapPost("/step", async (
            string ticketId,
            StepExecutionRequest request,
            ITickets tickets,
            IProjectsFacade projects,
            CheckoutService checkouts,
            PullRequestFlowService flow,
            CancellationToken ct) =>
        {
            var resolved = await ResolveCheckoutAsync(ticketId, request.Flow.CheckoutId, tickets, projects, checkouts, ct).ConfigureAwait(false);
            if (resolved.Error is not null)
            {
                return resolved.Error;
            }

            try
            {
                var result = await flow.ExecuteStepAsync(
                    resolved.Project!,
                    resolved.Checkout!,
                    resolved.Ticket!,
                    request.Step,
                    request.Flow,
                    ct).ConfigureAwait(false);
                return Results.Ok(result);
            }
            catch (GitOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = ex.Code });
            }
        }).WithMetadata(new RequestSizeLimitAttribute(MaxUploadRequestBytes));

        routes.MapPost("/flow", async (
            string ticketId,
            PullRequestFlowRequest request,
            ITickets tickets,
            IProjectsFacade projects,
            CheckoutService checkouts,
            PullRequestFlowService flow,
            CancellationToken ct) =>
        {
            var resolved = await ResolveCheckoutAsync(ticketId, request.CheckoutId, tickets, projects, checkouts, ct).ConfigureAwait(false);
            if (resolved.Error is not null)
            {
                return resolved.Error;
            }

            try
            {
                var result = await flow.RunFlowAsync(
                    resolved.Project!,
                    resolved.Checkout!,
                    resolved.Ticket!,
                    request,
                    ct).ConfigureAwait(false);
                return Results.Ok(result);
            }
            catch (GitOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message, code = ex.Code });
            }
        }).WithMetadata(new RequestSizeLimitAttribute(MaxUploadRequestBytes));
    }

    private static async Task<(TicketDetailDto? Ticket, ProjectDto? Project, GitCheckout? Checkout, IResult? Error)> ResolveCheckoutAsync(
        string ticketId,
        string checkoutId,
        ITickets tickets,
        IProjectsFacade projects,
        CheckoutService checkouts,
        CancellationToken ct)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
        if (ticket is null || await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false) is not { } project)
        {
            return (null, null, null, Results.NotFound());
        }

        var checkout = (await checkouts.ListAsync(project, ct).ConfigureAwait(false))
            .Find(c => c.Id == checkoutId && c.TicketId == ticketId && !c.Missing && c.Branch is not null);
        if (checkout is null)
        {
            return (null, null, null, Results.Conflict(new { error = "The ticket checkout changed. Refresh the checkout list." }));
        }

        return (ticket, project, checkout, null);
    }
}
