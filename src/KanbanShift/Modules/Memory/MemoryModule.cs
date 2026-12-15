using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Memory;

public sealed class MemoryModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<MemoryStore>();
        services.AddSingleton<IMemory>(sp => sp.GetRequiredService<MemoryStore>());
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<MemoryStore>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/projects/{projectId}/memory");
        group.MapGet("", async (string projectId, string? q, MemoryStore store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(projectId, q, false, ct).ConfigureAwait(false)));
        group.MapPost("", async (string projectId, MemoryChange change, MemoryStore store, IProjectsFacade projects, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            return await store.ChangeAsync(projectId, change, ct).ConfigureAwait(false)
                ? Results.NoContent()
                : Results.Json(new { error = "Check the text, duplicate entries or stale revision and try again." }, statusCode: 409);
        });
    }
}

internal sealed record MemoryChange(string Action, string? Id, int Revision, string? Body, string? TargetId);

internal sealed class MemoryItem
{
    public string Id { get; init; } = "";
    public string Body { get; init; } = "";
    public string Kind { get; init; } = "";
    public string State { get; init; } = "";
    public long Revision { get; init; }
    public long UpdatedAt { get; init; }
    public string Sources { get; init; } = "[]";
}
