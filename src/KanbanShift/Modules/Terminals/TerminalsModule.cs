using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.Terminals;

/// <summary>Interactive ConPTY terminals (D33): REST endpoints and <see cref="ITerminalsModule"/> facade.</summary>
public sealed class TerminalsModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new TerminalOptions());
        services.AddSingleton<TerminalManager>();
        services.AddSingleton<ITerminalsModule>(sp => sp.GetRequiredService<TerminalManager>());
        services.AddSingleton<ITerminalSessionSource, TerminalSessionSourceAdapter>();
        services.AddSingleton<ITerminalHubHandler>(sp => sp.GetRequiredService<TerminalManager>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<TerminalManager>());
        services.AddHostedService(sp => sp.GetRequiredService<TerminalManager>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{projectId}/terminals", (string projectId, bool? includeEnded, ITerminalsModule terminals) =>
            Results.Ok(terminals.ListForProject(projectId, includeEnded ?? true)));

        var ticketTerminals = api.MapGroup("/tickets/{ticketId}/terminals");
        ticketTerminals.MapGet("", (string ticketId, bool? includeEnded, ITerminalsModule terminals) =>
            Results.Ok(terminals.ListForTicket(ticketId, includeEnded ?? true)));
        ticketTerminals.MapPost("", (string ticketId, HttpContext ctx, ITerminalsModule terminals, CancellationToken ct) =>
            Run(async () =>
            {
                var body = await ReadOptionalJsonAsync<StartTerminalRequest>(ctx, ct).ConfigureAwait(false);
                return await terminals.StartAsync(ticketId, body ?? new StartTerminalRequest(), ct).ConfigureAwait(false);
            }));

        var terminal = api.MapGroup("/terminals/{terminalId}");
        terminal.MapGet("", (string terminalId, long? afterOffset, int? tailBytes, ITerminalsModule terminals) =>
            terminals.GetSnapshot(terminalId, afterOffset, tailBytes) is { } snapshot ? Results.Ok(snapshot) : NotFound());
        terminal.MapPost("/input", async (string terminalId, TerminalInputRequest body, ITerminalsModule terminals, CancellationToken ct) =>
        {
            try
            {
                await terminals.SendInputAsync(terminalId, body.Data, ct).ConfigureAwait(false);
                return Results.NoContent();
            }
            catch (TerminalException ex)
            {
                return Error(ex);
            }
        });
        terminal.MapPost("/resize", async (string terminalId, TerminalResizeRequest body, ITerminalsModule terminals, CancellationToken ct) =>
        {
            try
            {
                await terminals.ResizeAsync(terminalId, body.Cols, body.Rows, ct).ConfigureAwait(false);
                return Results.NoContent();
            }
            catch (TerminalException ex)
            {
                return Error(ex);
            }
        });
        terminal.MapPost("/stop", (string terminalId, HttpContext ctx, ITerminalsModule terminals, CancellationToken ct) =>
            Run(async () =>
            {
                var body = await ReadOptionalJsonAsync<StopTerminalRequest>(ctx, ct).ConfigureAwait(false);
                return await terminals.StopAsync(terminalId, body?.Reason, ct).ConfigureAwait(false);
            }));
        terminal.MapPost("/hand-back", (string terminalId, ITerminalsModule terminals, CancellationToken ct) =>
            Run(() => terminals.StopAsync(terminalId, "hand_back", ct)));
        terminal.MapDelete("", async (string terminalId, ITerminalsModule terminals, CancellationToken ct) =>
        {
            try
            {
                var dismissed = await terminals.DismissAsync(terminalId, ct).ConfigureAwait(false);
                return dismissed is null ? NotFound() : Results.NoContent();
            }
            catch (TerminalException ex)
            {
                return Error(ex);
            }
        });
    }

    private static async Task<T?> ReadOptionalJsonAsync<T>(HttpContext ctx, CancellationToken ct)
        where T : class
    {
        if (!ctx.Request.HasJsonContentType())
        {
            return null;
        }

        if (ctx.Request.ContentLength is 0)
        {
            return null;
        }

        try
        {
            return await ctx.Request.ReadFromJsonAsync<T>(ct).ConfigureAwait(false);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new TerminalException("invalid_request", "Invalid JSON payload: " + ex.Message);
        }
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (TerminalException ex)
        {
            return Error(ex);
        }
    }

    private static IResult Error(TerminalException ex)
    {
        var status = ex.Code switch
        {
            "not_found" or "session_not_found" => StatusCodes.Status404NotFound,
            "terminal_already_open" or "session_active" or "not_running" or "rate_limited" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        };
        if (ex.ActiveTerminalId is not null)
        {
            return Results.Json(new
            {
                error = ex.Message,
                code = ex.Code,
                activeTerminalId = ex.ActiveTerminalId,
            }, statusCode: status);
        }

        return Results.Json(new
        {
            error = ex.Message,
            code = ex.Code,
        }, statusCode: status);
    }

    private static IResult NotFound() => Results.Json(new
    {
        error = "Terminal not found.",
        code = "not_found",
    }, statusCode: StatusCodes.Status404NotFound);
}
