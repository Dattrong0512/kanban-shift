using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Git;

internal static class WorkspaceFileEndpoints
{
    internal sealed record SaveRequest(string? Path, string? Content, string? ExpectedHash);

    internal sealed record CreateRequest(string? Path, bool Folder);

    internal sealed record RenameRequest(string? Path, string? To);

    internal sealed record PathsRequest(IReadOnlyList<string>? Paths);

    public static void Map(IEndpointRouteBuilder api)
    {
        var files = api.MapGroup("/projects/{projectId}/git/checkouts/{checkoutId}/files");

        files.MapGet("", (string projectId, string checkoutId, string? path, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects, async project =>
            {
                var folder = await checkouts.FolderAsync(project, checkoutId, ct).ConfigureAwait(false);
                return Results.Ok(await workspace.ListAsync(folder, path, ct).ConfigureAwait(false));
            }, ct));

        files.MapGet("/find", (string projectId, string checkoutId, string? q, int? limit, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects, async project =>
            {
                var folder = await checkouts.FolderAsync(project, checkoutId, ct).ConfigureAwait(false);
                return Results.Ok(await workspace.FindAsync(folder, q, limit, ct).ConfigureAwait(false));
            }, ct));

        files.MapGet("/content", (string projectId, string checkoutId, string? path, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects, async project =>
            {
                var folder = await checkouts.FolderAsync(project, checkoutId, ct).ConfigureAwait(false);
                return Results.Ok(await workspace.ReadAsync(folder, path, ct).ConfigureAwait(false));
            }, ct));

        files.MapPost("/save", (string projectId, string checkoutId, SaveRequest body, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects, async project =>
            {
                try
                {
                    var result = await checkouts.EditFilesAsync(project, checkoutId,
                        folder => workspace.SaveAsync(folder, body.Path, body.Content, body.ExpectedHash, ct), ct).ConfigureAwait(false);
                    return Results.Ok(result);
                }
                catch (WorkspaceFileChangedException ex)
                {
                    return Results.Json(new { error = ex.Message, code = ex.Code, currentHash = ex.CurrentHash },
                        statusCode: StatusCodes.Status409Conflict);
                }
            }, ct));

        files.MapPost("/create", (string projectId, string checkoutId, CreateRequest body, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects,
                project => checkouts.EditFilesAsync(project, checkoutId, async folder =>
                {
                    await workspace.CreateAsync(folder, body.Path, body.Folder, ct).ConfigureAwait(false);
                    return Results.NoContent();
                }, ct), ct));

        files.MapPost("/rename", (string projectId, string checkoutId, RenameRequest body, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects,
                project => checkouts.EditFilesAsync(project, checkoutId, async folder =>
                {
                    await workspace.RenameAsync(folder, body.Path, body.To, ct).ConfigureAwait(false);
                    return Results.NoContent();
                }, ct), ct));

        files.MapPost("/delete", (string projectId, string checkoutId, PathsRequest body, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects,
                project => checkouts.EditFilesAsync(project, checkoutId, async folder =>
                {
                    await workspace.DeleteAsync(folder, body.Paths, ct).ConfigureAwait(false);
                    return Results.NoContent();
                }, ct), ct));

        files.MapPost("/hashes", (string projectId, string checkoutId, PathsRequest body, IProjectsFacade projects, CheckoutService checkouts,
            WorkspaceFiles workspace, CancellationToken ct) =>
            GitEndpoints.WithProjectAsync(projectId, projects, async project =>
            {
                var folder = await checkouts.FolderAsync(project, checkoutId, ct).ConfigureAwait(false);
                return Results.Ok(await workspace.HashesAsync(folder, body.Paths, ct).ConfigureAwait(false));
            }, ct));
    }
}
