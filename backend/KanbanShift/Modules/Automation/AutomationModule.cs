using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Automation;

internal sealed record Rule(string Kind, string Name, string Body, string Event, string Step, string Provider,
    int Order, int Timeout, bool Blocking, bool Global, bool RepoRoot, string? SourceHash = null, string? Description = null);

internal sealed record RuleDto(
    string Kind,
    string Name,
    string Body,
    string Event,
    string Step,
    IReadOnlyList<string> Steps,
    string Provider,
    IReadOnlyList<string> Providers,
    int Order,
    int Timeout,
    bool Blocking,
    bool Global,
    bool RepoRoot,
    string? SourceHash,
    string? Description);

internal sealed record SaveRuleRequest(
    string? Kind,
    string? Name,
    string? Body,
    string? Event = null,
    string? Step = null,
    IReadOnlyList<string>? Steps = null,
    string? Provider = null,
    IReadOnlyList<string>? Providers = null,
    int? Order = null,
    int? Timeout = null,
    bool? Blocking = null,
    bool? Global = null,
    bool? RepoRoot = null,
    string? SourceHash = null,
    string? Description = null);

internal sealed record RuleValidationProblem(string Code, string Error);

internal sealed record RuleRow(string Id, string Definition, long Version, string? TrustedHash, long Enabled);
internal sealed record RuleAction(string Action, long Version, string? Hash);
internal sealed record HookRun(string Name, string Event, string Status, string Output, long At);

public sealed class AutomationModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<RepositoryManifestReader>();
        services.AddSingleton<IRepositoryManifestReader>(sp => sp.GetRequiredService<RepositoryManifestReader>());
        services.AddSingleton<AutomationStore>();
        services.AddSingleton<IAutomation>(sp => sp.GetRequiredService<AutomationStore>());
        services.AddSingleton<AgentConfigPreviewService>();
        services.AddSingleton<GlobalAgentConfigService>();
        services.AddSingleton<RepositoryManifestService>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/projects/{projectId}/automation");
        g.MapGet("", (string projectId, AutomationStore store, CancellationToken ct) => store.ViewAsync(projectId, ct));
        g.MapPut("", async (string projectId, HttpRequest request, IProjectsFacade projects, AutomationStore store, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            SaveRuleRequest? body = null;
            if (request.HasJsonContentType())
            {
                try
                {
                    body = await request.ReadFromJsonAsync<SaveRuleRequest>(ct).ConfigureAwait(false);
                }
                catch (System.Text.Json.JsonException)
                {
                    return Results.Json(new
                    {
                        error = "Invalid JSON payload.",
                        code = "invalid_request",
                    }, statusCode: StatusCodes.Status400BadRequest);
                }
            }

            var problem = await store.SaveAsync(projectId, body, ct).ConfigureAwait(false);
            return problem is null
                ? Results.NoContent()
                : Results.Json(new
                {
                    error = problem.Error,
                    code = problem.Code,
                }, statusCode: StatusCodes.Status400BadRequest);
        });
        g.MapPost("/{id}", async (string projectId, string id, RuleAction body, AutomationStore store, CancellationToken ct) =>
            await store.ActAsync(projectId, id, body, ct).ConfigureAwait(false) ? Results.NoContent() : Results.Conflict());

        api.MapGet("/projects/{projectId}/agent-config/preview", async (
            string projectId,
            string? step,
            string? provider,
            IProjectsFacade projects,
            AgentConfigPreviewService preview,
            CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.Json(new
                {
                    error = "Project not found.",
                    code = "not_found",
                }, statusCode: StatusCodes.Status404NotFound);
            }

            if (!WorkflowStepCatalog.TryParse(step, out var stepMetadata))
            {
                return Results.Json(new
                {
                    error = "Invalid or missing workflow step.",
                    code = "invalid_step",
                }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (!ProviderWireNames.TryParse(provider, out var providerKind))
            {
                return Results.Json(new
                {
                    error = "Invalid or missing provider.",
                    code = "invalid_provider",
                }, statusCode: StatusCodes.Status400BadRequest);
            }

            var result = await preview.PreviewAsync(projectId, stepMetadata, providerKind, ct).ConfigureAwait(false);
            return Results.Ok(result);
        });

        api.MapGet("/projects/{projectId}/agent-config/suggestions", async (
            string projectId,
            RepositoryManifestService manifests,
            CancellationToken ct) =>
        {
            var result = await manifests.GetSuggestionsAsync(projectId, ct).ConfigureAwait(false);
            return result is null
                ? Results.Json(new
                {
                    error = "Project not found.",
                    code = "not_found",
                }, statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(result);
        });

        api.MapPost("/projects/{projectId}/agent-config/suggestions/trust", async (
            string projectId,
            TrustSuggestionRequest body,
            RepositoryManifestService manifests,
            CancellationToken ct) =>
        {
            var outcome = await manifests.TrustSuggestionAsync(projectId, body, ct).ConfigureAwait(false);
            return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
        });

        api.MapPost("/projects/{projectId}/agent-config/export", async (
            string projectId,
            HttpRequest request,
            RepositoryManifestService manifests,
            CancellationToken ct) =>
        {
            ExportAgentConfigRequest? body = null;
            if (request.HasJsonContentType())
            {
                body = await request.ReadFromJsonAsync<ExportAgentConfigRequest>(ct).ConfigureAwait(false);
            }

            var outcome = await manifests.ExportAsync(projectId, body ?? new ExportAgentConfigRequest(), ct).ConfigureAwait(false);
            return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
        });

        api.MapGet("/agent-config/schema", () => Results.Text(ManifestSchema.Json, "application/json; charset=utf-8"));

        api.MapGet("/agent-config/global", async (GlobalAgentConfigService globalConfig, CancellationToken ct) =>
            Results.Ok(await globalConfig.GetGlobalAsync(ct).ConfigureAwait(false)));

        api.MapPut("/agent-config/global", async (
            HttpRequest request,
            GlobalAgentConfigService globalConfig,
            CancellationToken ct) =>
        {
            SaveRuleRequest? body = null;
            if (request.HasJsonContentType())
            {
                try
                {
                    body = await request.ReadFromJsonAsync<SaveRuleRequest>(ct).ConfigureAwait(false);
                }
                catch (System.Text.Json.JsonException)
                {
                    return Results.Json(new
                    {
                        error = "Invalid JSON payload.",
                        code = "invalid_request",
                    }, statusCode: StatusCodes.Status400BadRequest);
                }
            }

            var outcome = await globalConfig.SaveGlobalAsync(body, ct).ConfigureAwait(false);
            return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
        });

        api.MapPost("/agent-config/global/{id}", async (
            string id,
            RuleAction body,
            GlobalAgentConfigService globalConfig,
            CancellationToken ct) =>
        {
            var outcome = await globalConfig.ActGlobalAsync(id, body, ct).ConfigureAwait(false);
            return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
        });

        api.MapPost("/agent-config/{id}/copy", async (
            string id,
            CopyRuleRequest body,
            GlobalAgentConfigService globalConfig,
            CancellationToken ct) =>
        {
            var outcome = await globalConfig.CopyRuleAsync(id, body, ct).ConfigureAwait(false);
            return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
        });

        api.MapPost("/agent-config/{id}/promote", async (
            string id,
            GlobalAgentConfigService globalConfig,
            CancellationToken ct) =>
        {
            var outcome = await globalConfig.PromoteRuleAsync(id, ct).ConfigureAwait(false);
            return Results.Json(outcome.Body, statusCode: outcome.StatusCode);
        });
    }
}
