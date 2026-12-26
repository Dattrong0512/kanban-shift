using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Git;

internal static class ReviewEndpoints
{
    internal sealed record AddComment(string? Path, string? Side, int Line, int? EndLine, string? Body);

    internal sealed record UpdateComment(string? Body, string? State);

    internal sealed record SendComments(string[]? Ids, string? Note);

    internal sealed record SaveCheckpoint(string? Label);

    public static void Map(IEndpointRouteBuilder api)
    {
        var comments = api.MapGroup("/tickets/{ticketId}/review-comments");
        comments.AddEndpointFilter(HandleErrorsAsync);
        comments.AddEndpointFilter(RequireCommentTicketAsync);

        comments.MapGet("", async (string ticketId, ReviewComments review, CancellationToken ct) =>
            Results.Ok(new { comments = await review.ListAsync(ticketId, ct).ConfigureAwait(false) }));

        comments.MapPost("", async (string ticketId, AddComment request, ReviewComments review, CancellationToken ct) =>
        {
            var comment = await review.AddAsync(
                ticketId, request.Path, request.Side, request.Line, request.EndLine, request.Body, ct)
                .ConfigureAwait(false);
            return Results.Ok(comment);
        });

        comments.MapPatch("/{id}", async (
            string ticketId, string id, UpdateComment request, ReviewComments review, CancellationToken ct) =>
        {
            var comment = await review.UpdateAsync(ticketId, id, request.Body, request.State, ct).ConfigureAwait(false);
            return comment is null ? NotFound("The review comment was not found.") : Results.Ok(comment);
        });

        comments.MapDelete("/{id}", async (string ticketId, string id, ReviewComments review, CancellationToken ct) =>
        {
            var deleted = await review.DeleteAsync(ticketId, id, ct).ConfigureAwait(false);
            return deleted ? Results.NoContent() : NotFound("The review comment was not found.");
        });

        comments.MapPost("/send", async (
            string ticketId, SendComments? request, ReviewComments review, CancellationToken ct) =>
        {
            var outcome = await review.SendAsync(ticketId, request?.Ids, request?.Note, ct).ConfigureAwait(false);
            var status = outcome switch
            {
                TicketMessageOutcome.Sent => "sent",
                TicketMessageOutcome.Queued => "queued",
                TicketMessageOutcome.NeedsDecision => "needsDecision",
                _ => throw new InvalidOperationException("Unrecognized ticket message outcome."),
            };

            return Results.Ok(new { outcome = status });
        });

        var routes = api.MapGroup("/tickets/{ticketId}/checkpoints");
        routes.AddEndpointFilter(HandleErrorsAsync);

        routes.MapGet("", async (string ticketId, ITickets tickets, ICheckpoints checkpoints, CancellationToken ct) =>
        {
            if (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is null)
            {
                return NotFound("The ticket was not found.");
            }

            return Results.Ok(new { checkpoints = await checkpoints.ListAsync(ticketId, ct).ConfigureAwait(false) });
        });

        routes.MapPost("", async (
            string ticketId,
            SaveCheckpoint? request,
            ITickets tickets,
            ITicketWorkspaceLookup workspaces,
            ICheckpoints checkpoints,
            CancellationToken ct) =>
        {
            if (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is null)
            {
                return NotFound("The ticket was not found.");
            }

            var workspace = await RequireWorkspaceAsync(ticketId, workspaces, ct).ConfigureAwait(false);
            var checkpoint = await checkpoints.SaveAsync(ticketId, workspace, CheckpointReason.Manual, request?.Label, ct)
                .ConfigureAwait(false);
            return Results.Ok(checkpoint);
        });

        routes.MapGet("/{id}/changes", async (
            string ticketId, string id, ITickets tickets, ICheckpointChanges changes, CancellationToken ct) =>
        {
            if (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is null)
            {
                return NotFound("The ticket was not found.");
            }

            return Results.Ok(await changes.ChangesAsync(ticketId, id, ct).ConfigureAwait(false));
        });

        routes.MapPost("/{id}/restore", async (
            string ticketId,
            string id,
            ITickets tickets,
            ITicketWorkspaceLookup workspaces,
            ICheckpoints checkpoints,
            ICheckoutTickets use,
            CancellationToken ct) =>
        {
            var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false);
            if (ticket is null)
            {
                return NotFound("The ticket was not found.");
            }

            var workspace = await RequireWorkspaceAsync(ticketId, workspaces, ct).ConfigureAwait(false);
            await using (await use.HoldAsync(ticket.ProjectId, [new(workspace, CheckoutWork.ChangeFiles)], ct)
                             .ConfigureAwait(false))
            {
                var saved = await checkpoints.RestoreAsync(ticketId, id, ct).ConfigureAwait(false);
                return Results.Ok(new { savedAs = saved.Id });
            }
        });
    }

    internal static async ValueTask<object?> HandleErrorsAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            return Error(ex.Code, ex.Message);
        }
        catch (WorkspaceException ex)
        {
            return Error(ex.Code, ex.Message);
        }
    }

    internal static IResult Error(string code, string error)
    {
        var response = new { error, code };
        return code.StartsWith("invalid_", StringComparison.Ordinal) || code == "nothing_selected"
            ? Results.BadRequest(response)
            : Results.Conflict(response);
    }

    internal static IResult NotFound(string error) => Results.NotFound(new { error, code = "not_found" });

    private static async ValueTask<object?> RequireCommentTicketAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var ticketId = (string)http.Request.RouteValues["ticketId"]!;
        var review = http.RequestServices.GetRequiredService<ReviewComments>();

        if (!await review.TicketExistsAsync(ticketId, http.RequestAborted).ConfigureAwait(false))
        {
            return NotFound("The ticket was not found.");
        }

        return await next(context).ConfigureAwait(false);
    }

    private static async Task<string> RequireWorkspaceAsync(
        string ticketId, ITicketWorkspaceLookup workspaces, CancellationToken ct)
    {
        return await workspaces.FindWorkspacePathAsync(ticketId, ct).ConfigureAwait(false)
            ?? throw new GitOperationException("workspace_missing", "The ticket has no workspace.");
    }
}
