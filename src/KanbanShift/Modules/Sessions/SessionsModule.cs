using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.Sessions;

public sealed record StartTicketSessionRequest(ProviderKind Provider, AgentMode? Mode, string Text, string? ProfileId, string? Model);

public sealed record SendSessionMessageRequest(string Text, MessageDelivery? Delivery);

public sealed record ResolveApprovalRequest(ApprovalDecision Decision, ApprovalScope? Scope);

/// <summary>Agent sessions (M4): REST surface for the ticket chat (plan §11) and the <see cref="ISessions"/> facade.</summary>
public sealed class SessionsModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new SessionOptions());
        services.AddSingleton<IHookPolicy, HookPolicy>();
        services.AddSingleton<PermissionRules>();
        services.AddSingleton<WorkspaceLeases>();
        services.AddSingleton<IWorkspaceLeases>(sp => sp.GetRequiredService<WorkspaceLeases>());
        services.AddSingleton<SessionManager>();
        services.AddSingleton<ISessions>(sp => sp.GetRequiredService<SessionManager>());
        services.AddHostedService(sp => sp.GetRequiredService<SessionManager>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var ticket = api.MapGroup("/tickets/{ticketId}/sessions");
        ticket.MapGet("", async (string ticketId, SessionManager sessions, CancellationToken ct) =>
            Results.Ok(await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false)));
        ticket.MapPost("", (string ticketId, StartTicketSessionRequest body, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.StartAsync(new StartSessionRequest(ticketId, body.Provider, body.Mode ?? AgentMode.Ask, body.Text, body.ProfileId,
                body.Model), ct)));

        var session = api.MapGroup("/sessions/{sessionId}");
        session.MapGet("", async (string sessionId, SessionManager sessions, CancellationToken ct) =>
            await sessions.GetDetailAsync(sessionId, ct).ConfigureAwait(false) is { } detail ? Results.Ok(detail) : NotFound());
        session.MapGet("/events", async (string sessionId, long? afterSeq, SessionManager sessions, CancellationToken ct) =>
            await sessions.ReplayAsync(sessionId, afterSeq ?? 0, ct).ConfigureAwait(false) is { } replay ? Results.Ok(replay) : NotFound());
        session.MapPost("/messages", (string sessionId, SendSessionMessageRequest body, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.SendAsync(sessionId, body.Text, body.Delivery ?? MessageDelivery.Queue, ct)));
        session.MapPost("/interrupt", async (string sessionId, SessionManager sessions, CancellationToken ct) =>
        {
            try
            {
                await sessions.InterruptAsync(sessionId, ct).ConfigureAwait(false);
                return Results.NoContent();
            }
            catch (SessionException ex)
            {
                return Error(ex);
            }
        });
        session.MapPost("/stop", (string sessionId, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.StopAsync(sessionId, ct)));
        session.MapPost("/run-next", (string sessionId, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.RunNextAsync(sessionId, ct)));
        session.MapPost("/approvals/{requestId}", (string sessionId, string requestId, ResolveApprovalRequest body, SessionManager sessions,
            CancellationToken ct) => Run(() => sessions.ResolveApprovalAsync(sessionId, requestId, body.Decision, body.Scope ?? ApprovalScope.Once, ct)));

        // D15 user rules (built-in tiers are in code and listed for the settings screen).
        var rules = api.MapGroup("/projects/{projectId}/permission-rules");
        rules.MapGet("", async (string projectId, PermissionRules store, CancellationToken ct) => Results.Ok(new
        {
            rules = await store.ListAsync(projectId, ct).ConfigureAwait(false),
            builtIn = PermissionPolicy.BuiltInSummary,
        }));
        rules.MapPost("", (string projectId, AddPermissionRuleRequest body, PermissionRules store, CancellationToken ct) =>
            Run(() => store.AddAsync(projectId, null, body.Kind, body.Pattern, body.Decision, "settings", ct)));
        rules.MapDelete("/{ruleId}", async (string projectId, string ruleId, PermissionRules store, CancellationToken ct) =>
            await store.DeleteAsync(projectId, ruleId, ct).ConfigureAwait(false)
                ? Results.NoContent()
                : Results.Json(new
                {
                    error = "Rule not found.",
                    code = "not_found",
                }, statusCode: StatusCodes.Status404NotFound));
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (SessionException ex)
        {
            return Error(ex);
        }
    }

    internal static IResult Error(SessionException ex)
    {
        var status = ex.Code switch
        {
            "not_found" => StatusCodes.Status404NotFound,
            "ticket_busy" or "busy" or "not_running" or "unknown_approval" or "not_queued" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        };
        return Results.Json(new
        {
            error = ex.Message,
            code = ex.Code,
        }, statusCode: status);
    }

    private static IResult NotFound() => Results.Json(new
    {
        error = "Session not found.",
        code = "not_found",
    }, statusCode: StatusCodes.Status404NotFound);
}
