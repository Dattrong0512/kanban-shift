using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.FormalVerification.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.FormalVerification;

/// <summary>Checks the rules of a ticket with the Z3 solver (D37).</summary>
public sealed class FormalVerificationModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton<FormalVerificationOptions>();
        services.AddSingleton<Z3>();
        services.AddSingleton<ITool>(sp => sp.GetRequiredService<Z3>());
        services.AddSingleton<FormalStore>();
        services.AddSingleton<IBusyWork>(sp => ActivatorUtilities.CreateInstance<BusyTickets>(sp,
            "SELECT ticket_id AS TicketId, 'Formal verification' AS What FROM formal_runs WHERE status = 'running'"));
        services.AddSingleton<FormalVerificationService>();
        services.AddSingleton<IFormalVerification>(sp => sp.GetRequiredService<FormalVerificationService>());
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<FormalVerificationService>());
        services.AddSingleton<FormalRemoval>();
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<FormalRemoval>());
        services.AddSingleton<IProjectRemovalHook>(sp => sp.GetRequiredService<FormalRemoval>());
        services.AddHostedService(sp => sp.GetRequiredService<FormalVerificationService>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var ticket = api.MapGroup("/tickets/{ticketId}/formal");
        ticket.MapGet("", (string ticketId, FormalVerificationService formal, CancellationToken ct) => Run(() => formal.GetAsync(ticketId, ct)));
        ticket.MapPost("/run", (string ticketId, FormalVerificationService formal, CancellationToken ct) => Run(() => formal.StartAsync(ticketId, ct)));
        ticket.MapPost("/cancel", (string ticketId, FormalVerificationService formal, CancellationToken ct) => Run(() => formal.CancelAsync(ticketId, ct)));
        api.MapPut("/projects/{projectId}/formal/settings", (string projectId, SaveFormalSettingsRequest body, FormalVerificationService formal, CancellationToken ct) =>
            Run(async () =>
            {
                await formal.SaveSettingsAsync(projectId, body, ct).ConfigureAwait(false);
                return body;
            }));
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (FormalVerificationException ex)
        {
            return Results.Json(new
            {
                error = ex.Message,
                code = ex.Code,
            }, statusCode: ex.Code == "not_found" ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict);
        }
    }
}
