using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Projects;

public sealed record AddProjectRequest(string? Path, string? Name);

public sealed record UpdateDefaultBaseBranchRequest(string? DefaultBaseBranch);

public sealed class ProjectsModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services) => services.AddSingleton<IProjectsFacade, ProjectsService>();

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/projects");
        g.MapGet("", async (IProjectsFacade p, CancellationToken ct) => Results.Ok(await p.ListAsync(ct).ConfigureAwait(false)));
        g.MapPost("", async (AddProjectRequest body, IProjectsFacade p, LaunchContext launch, CancellationToken ct) =>
        {
            var r = await p.AddAsync(body.Path ?? "", body.Name, ct).ConfigureAwait(false);
            if (r.Project is null)
            {
                return Results.Json(new
                {
                    error = r.Error,
                    code = r.ErrorCode
                }, statusCode: r.ErrorCode == "duplicate" ? 409 : 400);
            }

            launch.ClearSuggestion();
            return Results.Created($"/api/projects/{r.Project.Id}", r.Project);
        });
        g.MapDelete("/{id}", async (string id, IProjectsFacade p, CancellationToken ct) =>
            await p.RemoveAsync(id, ct).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound());
        g.MapPost("/{id}/open", async (string id, IProjectsFacade p, CancellationToken ct) =>
            await p.MarkOpenedAsync(id, ct).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound());
        g.MapPut("/{id}/default-base-branch", async (string id, UpdateDefaultBaseBranchRequest body, IProjectsFacade p, CancellationToken ct) =>
        {
            var r = await p.UpdateDefaultBaseBranchAsync(id, body.DefaultBaseBranch, ct).ConfigureAwait(false);
            if (r.Project is null)
            {
                return Results.Json(new
                {
                    error = r.Error,
                    code = r.ErrorCode,
                }, statusCode: r.ErrorCode == "not_found" ? StatusCodes.Status404NotFound : StatusCodes.Status400BadRequest);
            }

            return Results.Ok(r.Project);
        });
    }
}
