using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Automation;

internal sealed record Rule(string Kind, string Name, string Body, string Event, string Step, string Provider,
    int Order, int Timeout, bool Blocking, bool Global, bool RepoRoot, string? SourceHash = null);
internal sealed record RuleRow(string Id, string Definition, long Version, string? TrustedHash, long Enabled);
internal sealed record RuleAction(string Action, long Version, string? Hash);
internal sealed record HookRun(string Name, string Event, string Status, string Output, long At);

public sealed class AutomationModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<AutomationStore>();
        services.AddSingleton<IAutomation>(sp => sp.GetRequiredService<AutomationStore>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/projects/{projectId}/automation");
        g.MapGet("", (string projectId, AutomationStore store, CancellationToken ct) => store.ViewAsync(projectId, ct));
        g.MapPut("", async (string projectId, Rule rule, IProjectsFacade projects, AutomationStore store, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            var problem = await store.SaveAsync(projectId, rule, ct).ConfigureAwait(false);
            return problem is null ? Results.NoContent() : Results.Json(new { error = problem }, statusCode: 400);
        });
        g.MapPost("/{id}", async (string projectId, string id, RuleAction body, AutomationStore store, CancellationToken ct) =>
            await store.ActAsync(projectId, id, body, ct).ConfigureAwait(false) ? Results.NoContent() : Results.Conflict());
    }
}
