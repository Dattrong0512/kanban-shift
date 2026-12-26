using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Git;

internal static class PullRequestOperationEndpoints
{
    internal sealed record Reply(string? Body);

    internal sealed record ResolveThread(bool Resolved);

    internal sealed record Merge(string? Method, string? ExpectedHead);

    private sealed record PullRequestContext(
        TicketDetailDto Ticket,
        ProjectDto Project,
        GitCheckout Checkout,
        RemoteTarget Remote,
        int Number,
        IPullRequestOperations Operations);

    public static void Map(IEndpointRouteBuilder api)
    {
        var routes = api.MapGroup("/tickets/{ticketId}/pull-request");
        routes.AddEndpointFilter(ReviewEndpoints.HandleErrorsAsync);
        routes.AddEndpointFilter(ResolveAsync);

        routes.MapPost("/edit", async (
            PullRequestEdit request, HttpContext http, PullRequestTracker tracker, CancellationToken ct) =>
        {
            if (request.State is not (null or "open" or "closed"))
            {
                return ReviewEndpoints.Error("invalid_state", "The pull request state must be open or closed.");
            }

            var pull = GetContext(http);
            await pull.Operations.EditAsync(pull.Remote, pull.Number, request, ct).ConfigureAwait(false);
            await RefreshAsync(pull, tracker, ct).ConfigureAwait(false);
            return Results.NoContent();
        });

        routes.MapGet("/threads", async (HttpContext http, ReviewComments review, CancellationToken ct) =>
        {
            var pull = GetContext(http);
            var threads = await pull.Operations.ThreadsAsync(pull.Remote, pull.Number, ct).ConfigureAwait(false);
            await review.ImportThreadsAsync(pull.Ticket.Id, threads, ct).ConfigureAwait(false);
            return Results.Ok(new { threads });
        });

        routes.MapPost("/threads/{id}/reply", async (string id, Reply request, HttpContext http, CancellationToken ct) =>
        {
            var body = request.Body;
            if (string.IsNullOrWhiteSpace(body) || body.Length > 60_000)
            {
                return ReviewEndpoints.Error("invalid_body", "A reply must contain one to 60,000 characters.");
            }

            var pull = GetContext(http);
            await pull.Operations.ReplyAsync(pull.Remote, pull.Number, id, body, ct).ConfigureAwait(false);
            return Results.NoContent();
        });

        routes.MapPost("/threads/{id}/resolve", async (
            string id, ResolveThread request, HttpContext http, CancellationToken ct) =>
        {
            var pull = GetContext(http);
            await pull.Operations.ResolveAsync(pull.Remote, pull.Number, id, request.Resolved, ct).ConfigureAwait(false);
            return Results.NoContent();
        });

        routes.MapGet("/checks/{checkId}/log", async (string checkId, HttpContext http, CancellationToken ct) =>
        {
            var pull = GetContext(http);
            var log = await pull.Operations.CheckLogAsync(pull.Remote, pull.Number, checkId, ct).ConfigureAwait(false);
            return Results.Ok(log);
        });

        routes.MapPost("/checks/rerun", async (HttpContext http, PullRequestTracker tracker, CancellationToken ct) =>
        {
            var pull = GetContext(http);
            await pull.Operations.RerunFailedAsync(pull.Remote, pull.Number, ct).ConfigureAwait(false);
            await RefreshAsync(pull, tracker, ct).ConfigureAwait(false);
            return Results.NoContent();
        });

        routes.MapGet("/merge", async (HttpContext http, GitService git, CancellationToken ct) =>
        {
            var pull = GetContext(http);
            var branches = await git.GetBranchesAsync(pull.Checkout.Path, pull.Project.DefaultBaseBranch, ct)
                .ConfigureAwait(false);
            var ahead = GitService.FindLocal(branches, pull.Checkout.Branch!)?.Ahead ?? 0;
            var state = await pull.Operations.MergeStateAsync(pull.Remote, pull.Number, ahead, ct).ConfigureAwait(false);
            return Results.Ok(state);
        });

        routes.MapPost("/merge", async (
            Merge request, HttpContext http, PullRequestTracker tracker, CancellationToken ct) =>
        {
            var method = request.Method;
            var expectedHead = request.ExpectedHead;
            if (method is not ("merge" or "squash" or "rebase") || string.IsNullOrWhiteSpace(expectedHead))
            {
                return ReviewEndpoints.Error("invalid_merge", "A merge method and expected head are required.");
            }

            var pull = GetContext(http);
            await pull.Operations.MergeAsync(pull.Remote, pull.Number, method, expectedHead, ct).ConfigureAwait(false);
            await RefreshAsync(pull, tracker, ct).ConfigureAwait(false);
            return Results.Ok(new { merged = true });
        });
    }

    private static async ValueTask<object?> ResolveAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var ticketId = (string)http.Request.RouteValues["ticketId"]!;
        var checkoutIds = http.Request.Query["checkoutId"];
        var checkoutId = checkoutIds.Count == 1 ? checkoutIds[0] : null;
        if (string.IsNullOrWhiteSpace(checkoutId))
        {
            return ReviewEndpoints.Error("invalid_checkout", "A checkout id is required.");
        }

        var services = http.RequestServices;
        var ct = http.RequestAborted;
        var resolved = await PullRequestEndpoints.ResolveCheckoutAsync(
            ticketId,
            checkoutId,
            services.GetRequiredService<ITickets>(),
            services.GetRequiredService<IProjectsFacade>(),
            services.GetRequiredService<CheckoutService>(),
            ct).ConfigureAwait(false);

        if (resolved.Error is IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound })
        {
            return ReviewEndpoints.NotFound("The ticket or its project was not found.");
        }

        if (resolved.Error is not null)
        {
            return ReviewEndpoints.Error("checkout_changed", "The ticket checkout changed. Refresh the checkout list.");
        }

        var checkout = resolved.Checkout!;
        var project = resolved.Project!;
        var flow = services.GetRequiredService<PullRequestFlowService>();
        var remote = await flow.ResolveCheckoutRemoteAsync(project, checkout, ct).ConfigureAwait(false);
        var tracker = services.GetRequiredService<PullRequestTracker>();
        var number = (await tracker.CachedAsync(ticketId, checkout.Branch!, ct).ConfigureAwait(false))?.Number;
        if (number is null or <= 0)
        {
            return ReviewEndpoints.Error("no_pull_request", "The checkout has no pull request.");
        }

        var operations = services.GetServices<IPullRequestOperations>().FirstOrDefault(item => item.Kind == remote.Provider);
        if (operations is null)
        {
            return ReviewEndpoints.Error("unsupported_provider", "This provider does not support pull request operations.");
        }

        http.Items[typeof(PullRequestContext)] = new PullRequestContext(
            resolved.Ticket!, project, checkout, remote, number.Value, operations);
        return await next(context).ConfigureAwait(false);
    }

    private static PullRequestContext GetContext(HttpContext http) =>
        (PullRequestContext)http.Items[typeof(PullRequestContext)]!;

    private static async Task RefreshAsync(PullRequestContext pull, PullRequestTracker tracker, CancellationToken ct)
    {
        try
        {
            await tracker.RefreshAsync(
                pull.Ticket.Id,
                pull.Project.Id,
                pull.Checkout.Branch!,
                pull.Remote,
                false,
                pull.Ticket.IssueKey + ": " + pull.Ticket.Title,
                pull.Project.DefaultBaseBranch,
                false,
                ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The provider already applied the operation.
        }
    }
}
