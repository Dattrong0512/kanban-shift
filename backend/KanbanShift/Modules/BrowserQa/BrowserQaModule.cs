using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>Exploratory tests in a real browser that the user starts by hand (D36).</summary>
public sealed class BrowserQaModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<BrowserQaOptions>();
        services.AddSingleton<PlaywrightLocator>();
        services.AddSingleton<PlaywrightInstaller>();
        services.AddSingleton<ITool>(sp => sp.GetRequiredService<PlaywrightInstaller>());
        services.AddSingleton<QaBrowserInstaller>();
        services.AddSingleton<ITool>(sp => sp.GetRequiredService<QaBrowserInstaller>());
        services.AddSingleton<QaApplications>();
        services.AddSingleton<QaDetector>();
        services.AddSingleton<QaConnectionTest>();
        services.AddSingleton<QaRunRegistry>();
        services.AddSingleton<QaStore>();
        services.AddSingleton<IBusyWork>(sp => ActivatorUtilities.CreateInstance<BusyTickets>(sp,
            "SELECT ticket_id AS TicketId, 'Browser QA' AS What FROM qa_runs WHERE status = 'running'"));
        services.AddSingleton<IEvidenceSource>(sp => sp.GetRequiredService<QaStore>());
        services.AddSingleton<QaEvidence>();
        services.AddSingleton<IAgentStepTools, QaTools>();
        services.AddSingleton<QaRemoval>();
        services.AddSingleton<BrowserQaService>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<BrowserQaService>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<QaRemoval>());
        services.AddSingleton<IProjectRemovalHook>(sp => sp.GetRequiredService<QaRemoval>());
        services.AddHostedService(sp => sp.GetRequiredService<BrowserQaService>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var ticket = api.MapGroup("/tickets/{ticketId}/qa");
        ticket.MapGet("", (string ticketId, BrowserQaService qa, CancellationToken ct) => Run(() => qa.GetAsync(ticketId, ct)));
        ticket.MapPost("/run", (string ticketId, StartBrowserQaRequest body, BrowserQaService qa, CancellationToken ct) => Run(() => qa.StartAsync(ticketId, body, ct)));
        ticket.MapPost("/cancel", (string ticketId, BrowserQaService qa, CancellationToken ct) => Run(() => qa.CancelAsync(ticketId, ct)));
        var project = api.MapGroup("/projects/{projectId}/qa");
        project.MapGet("", (string projectId, BrowserQaService qa, CancellationToken ct) => Run(() => qa.GetProjectAsync(projectId, ct)));
        project.MapPost("/applications", (string projectId, SaveQaApplicationRequest body, QaApplications applications, CancellationToken ct) =>
            Run(() => applications.AddAsync(projectId, body, ct)));
        project.MapPost("/detect", (string projectId, QaDetector detector, CancellationToken ct) => Run(() => detector.DetectAsync(projectId, ct)));
        var application = api.MapGroup("/qa/applications/{id}");
        application.MapPut("", (string id, SaveQaApplicationRequest body, QaApplications applications, CancellationToken ct) => Run(() => applications.UpdateAsync(id, body, ct)));
        application.MapDelete("", (string id, QaApplications applications, CancellationToken ct) => Run(async () =>
        {
            await applications.DeleteAsync(id, ct).ConfigureAwait(false);
            return new
            {
                deleted = true,
            };
        }));
        application.MapPost("/test", (string id, QaConnectionTest test, CancellationToken ct) => Run(() => test.RunAsync(id, ct)));
        api.MapPost("/qa/setup", (BrowserQaService qa, CancellationToken ct) => Run(() => qa.InstallAsync(ct)));
        api.MapGet("/qa/files/{fileId}", FileAsync);
    }

    /// <summary>Screenshots as PNG, logs as plain text: never a type that a browser would run.</summary>
    private static async Task<IResult> FileAsync(string fileId, QaStore store, IEvidenceStore evidence, HttpContext context, CancellationToken ct)
    {
        if (await store.FileAsync(fileId, ct).ConfigureAwait(false) is not { } file
            || !PathContainment.TryResolveInsideRoot(evidence.Root, file.Path, out var full, allowRoot: false)
            || !File.Exists(full))
        {
            return Problem("not_found", "This file was deleted.");
        }

        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File(full, file.Kind == "screenshot" ? "image/png" : "text/plain; charset=utf-8");
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (BrowserQaException ex)
        {
            return Problem(ex.Code, ex.Message);
        }
    }

    private static IResult Problem(string code, string message) => Results.Json(new
    {
        error = message,
        code,
    }, statusCode: code switch
    {
        "not_found" => StatusCodes.Status404NotFound,
        "invalid" or "own_port" or "not_approved" or "forbidden_command" or "nothing_selected" or "too_many" or "same_port" => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status409Conflict,
    });
}
