using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Workflow.Evidence;

/// <summary>Settings → Storage → Evidence.</summary>
internal static class EvidenceEndpoints
{
    public static void AddEvidence(this IServiceCollection services)
    {
        services.AddSingleton<IEvidenceStore>(sp => sp.GetRequiredService<EvidencePaths>());
        services.AddSingleton<IEvidenceSource, TestEvidenceSource>();
        services.AddSingleton<EvidenceManager>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<EvidenceManager>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<EvidenceManager>());
        services.AddHostedService(sp => sp.GetRequiredService<EvidenceManager>());
    }

    public static void MapEvidence(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/evidence");
        g.MapGet("", async (EvidenceManager manager, CancellationToken ct) => Results.Ok(await manager.GetAsync(ct).ConfigureAwait(false)));
        g.MapPost("/delete", (DeleteEvidenceRequest body, EvidenceManager manager, CancellationToken ct) =>
            Run(() => manager.DeleteAsync(body, ct)));
        g.MapGet("/retention-preview", (int keepRuns, EvidenceManager manager, CancellationToken ct) =>
            Run(() => manager.PreviewRetentionAsync(keepRuns, ct)));
        g.MapPut("/settings", (UpdateEvidenceSettingsRequest body, EvidenceManager manager, CancellationToken ct) =>
            Run(() => manager.SaveSettingsAsync(body, ct)));
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (WorkflowException ex)
        {
            return Results.Json(new
            {
                error = ex.Message,
                code = ex.Code,
            }, statusCode: ex.Code is "invalid" or "nothing_selected" ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict);
        }
    }
}
