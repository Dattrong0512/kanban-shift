using System.Text.Json;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.AgentSummaries;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Sessions.SessionLogs;
using KanbanShift.Modules.Sessions.SlashCommands;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.Sessions;

public sealed record StartTicketSessionRequest(
    ProviderKind? Provider,
    AgentMode? Mode,
    string Text,
    string? ProfileId,
    string? Model,
    ApprovalMode? ApprovalMode = null,
    bool ConfirmFullAccess = false,
    string? Effort = null,
    string? ResumeCliSessionId = null,
    string? ResumeTerminalId = null,
    bool ContinueConversation = false,
    bool IncludeSummary = false,
    long? AutoCompactedAt = null);

/// <summary>D44: a new chat of a project without a ticket. It always starts a new conversation; a message to an earlier chat continues that one.</summary>
public sealed record StartProjectSessionRequest(
    ProviderKind? Provider,
    AgentMode? Mode,
    string Text,
    string? ProfileId = null,
    string? Model = null,
    string? Effort = null,
    ApprovalMode? ApprovalMode = null,
    bool ConfirmFullAccess = false);

/// <summary>Why the user stopped a session; <c>switched_agent</c> marks a handover instead of a plain stop.</summary>
public sealed record StopSessionRequest(string? Reason);

public sealed record SendSessionMessageRequest(
    string Text,
    MessageDelivery? Delivery,
    ApprovalMode? ApprovalMode = null,
    bool ConfirmFullAccess = false);

public sealed record ResolveApprovalRequest(ApprovalDecision Decision, ApprovalScope? Scope);

/// <summary>Agent sessions (M4): REST surface for the ticket chat and the <see cref="ISessions"/> facade.</summary>
public sealed class SessionsModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new SessionOptions());
        services.AddSingleton<AppSettingsStore>();
        services.AddSingleton<IAppSettings>(sp => sp.GetRequiredService<AppSettingsStore>());
        services.AddSingleton<IAgentLimitsProvider>(sp => sp.GetRequiredService<AppSettingsStore>());
        services.AddSingleton<AgentSlotCoordinator>();
        services.AddSingleton<IAgentSlotCoordinator>(sp => sp.GetRequiredService<AgentSlotCoordinator>());
        services.TryAddSingleton(new AgentSummaryOptions());
        services.AddSingleton<ISessionLogReader, SessionLogReader>();
        services.AddSingleton<StructuredSessionTracker>();
        services.AddSingleton<BuiltInPermissionStore>();
        services.AddSingleton<IHookPolicy, HookPolicy>();
        services.AddSingleton<PermissionRules>();
        services.AddSingleton<IPermissionPolicyQuery>(sp => sp.GetRequiredService<PermissionRules>());
        services.AddSingleton<IPermissionManifestStore>(sp => sp.GetRequiredService<PermissionRules>());
        services.AddSingleton<ApprovalPreferences>();
        services.AddSingleton<IApprovalPreferences>(sp => sp.GetRequiredService<ApprovalPreferences>());
        services.AddSingleton<WorkspaceLeases>();
        services.AddSingleton<IWorkspaceLeases>(sp => sp.GetRequiredService<WorkspaceLeases>());
        services.AddSingleton<SessionManager>();
        services.AddSingleton<ISessions>(sp => sp.GetRequiredService<SessionManager>());
        services.AddSingleton<ISessionUsageQuery>(sp => sp.GetRequiredService<SessionManager>());
        services.AddHostedService(sp => sp.GetRequiredService<SessionManager>());
        services.AddSingleton<IBusyWork>(sp => sp.GetRequiredService<SessionManager>());
        services.AddSingleton<IProjectRemovalHook, ProjectChatRemoval>();
        services.AddSingleton<AgentActivityFeed>();
        services.AddSingleton<INewsSource, SessionNews>();
        services.AddSingleton<AgentNews>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<AgentNews>());
        services.AddSingleton<IAgentQuestions, AgentQuestions>();
        services.AddSingleton<IHelperAgents, HelperAgents>();
        services.AddSingleton<AgentSummaryService>();
        services.AddSingleton<IAgentSummaries>(sp => sp.GetRequiredService<AgentSummaryService>());
        services.AddHostedService(sp => sp.GetRequiredService<AgentSummaryService>());
        services.TryAddSingleton(new SlashCommandOptions());
        services.AddSingleton<ObservedSlashCommands>();
        services.AddSingleton<SlashCommandService>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var ticket = api.MapGroup("/tickets/{ticketId}/sessions");
        ticket.MapGet("", async (string ticketId, SessionManager sessions, CancellationToken ct) =>
            Results.Ok(await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false)));
        ticket.MapPost("", (string ticketId, StartTicketSessionRequest body, SessionManager sessions, CancellationToken ct) =>
            Run(() =>
            {
                if (body.Provider is null && string.IsNullOrWhiteSpace(body.ResumeTerminalId))
                {
                    throw new SessionException("invalid_request", "Provider is required.");
                }

                return sessions.StartAsync(new StartSessionRequest(ticketId, body.Provider ?? ProviderKind.ClaudeCode, body.Mode ?? AgentMode.Ask, body.Text,
                    body.ProfileId, body.Model)
                {
                    ApprovalMode = body.ApprovalMode,
                    ConfirmFullAccess = body.ConfirmFullAccess,
                    Effort = body.Effort,
                    ResumeCliSessionId = body.ResumeCliSessionId,
                    ResumeTerminalId = body.ResumeTerminalId,
                    InferProviderFromTerminal = body.Provider is null,
                    ContinueConversation = body.ContinueConversation,
                    IncludeSummary = body.IncludeSummary,
                    AutoCompactedAt = body.AutoCompactedAt,
                }, ct);
            }));

        ticket.MapGet("/step-messages", async (string ticketId, SessionManager sessions, CancellationToken ct) =>
            Results.Ok(await sessions.ListStepMessagesAsync(ticketId, ct).ConfigureAwait(false)));

        // D15: one level for the whole ticket, effective at once.
        var ticketApproval = api.MapGroup("/tickets/{ticketId}/approval-mode");
        ticketApproval.MapGet("", async (string ticketId, ApprovalPreferences store, CancellationToken ct) =>
            Results.Ok(new TicketApprovalModeDto(await store.FindForTicketAsync(ticketId, ct).ConfigureAwait(false))));
        ticketApproval.MapPut("", (string ticketId, UpdateTicketApprovalModeRequest body, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.SetTicketApprovalModeAsync(ticketId, body.Provider, body.ApprovalMode, body.ConfirmFullAccess, ct)));

        api.MapAgentNews();
        api.MapGet("/agent-activity/{id}", (string id, AgentActivityFeed activity) => Results.Ok(activity.Events(id)));

        MapSession(api.MapGroup("/sessions/{sessionId}"));

        // D44: chats without a ticket. Each route names the project, and a chat of another project does not exist there.
        var project = api.MapGroup("/projects/{projectId}/sessions");
        project.MapGet("", (string projectId, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.ListForProjectAsync(projectId, ct)));
        project.MapPost("", (string projectId, StartProjectSessionRequest body, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.StartForProjectAsync(projectId, body, ct)));
        MapSession(project.MapGroup("/{sessionId}").AddEndpointFilter(async (context, next) =>
        {
            var route = context.HttpContext.Request.RouteValues;
            var sessions = context.HttpContext.RequestServices.GetRequiredService<SessionManager>();
            return await sessions.IsProjectChatAsync((string)route["projectId"]!, (string)route["sessionId"]!, context.HttpContext.RequestAborted).ConfigureAwait(false)
                ? await next(context).ConfigureAwait(false)
                : NotFound();
        }));

        MapProjectSettings(api);
    }

    private static void MapSession(RouteGroupBuilder session)
    {
        session.MapGet("", async (string sessionId, SessionManager sessions, CancellationToken ct) =>
            await sessions.GetDetailAsync(sessionId, ct).ConfigureAwait(false) is { } detail ? Results.Ok(detail) : NotFound());
        session.MapGet("/events", async (string sessionId, long? afterSeq, SessionManager sessions, CancellationToken ct) =>
            await sessions.ReplayAsync(sessionId, afterSeq ?? 0, ct).ConfigureAwait(false) is { } replay ? Results.Ok(replay) : NotFound());
        session.MapGet("/queue", async (string sessionId, SessionManager sessions, CancellationToken ct) =>
            await sessions.ListQueuedMessagesAsync(sessionId, ct).ConfigureAwait(false) is { } queue ? Results.Ok(queue) : NotFound());
        session.MapDelete("/queue/{messageId}", (string sessionId, string messageId, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.CancelQueuedMessageAsync(sessionId, messageId, ct)));
        session.MapPost("/messages", (string sessionId, SendSessionMessageRequest body, SessionManager sessions, CancellationToken ct) =>
            Run(async () =>
            {
                if (body.ApprovalMode is { } nextApproval)
                {
                    await sessions.SetApprovalModeAsync(sessionId, nextApproval, body.ConfirmFullAccess, ct).ConfigureAwait(false);
                }

                return await sessions.SendAsync(sessionId, body.Text, body.Delivery ?? MessageDelivery.Queue, ct).ConfigureAwait(false);
            }));
        session.MapPatch("/approval-mode", (string sessionId, UpdateApprovalModeRequest body, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.SetApprovalModeAsync(sessionId, body.ApprovalMode, body.ConfirmFullAccess, ct)));
        session.MapPatch("/settings", (string sessionId, JsonElement body, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.UpdateSettingsAsync(sessionId, ParseSettingsRequest(body), ct)));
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
        session.MapPost("/stop", async (string sessionId, HttpRequest request, SessionManager sessions, CancellationToken ct) =>
        {
            var body = request.HasJsonContentType() && request.ContentLength != 0
                ? await request.ReadFromJsonAsync<StopSessionRequest>(ct).ConfigureAwait(false)
                : null;
            return await Run(() => body?.Reason == SessionManager.SwitchedAgentCode
                ? sessions.EndAsync(sessionId, SessionStatus.Completed, SessionManager.SwitchedAgentCode, ct)
                : sessions.StopAsync(sessionId, ct)).ConfigureAwait(false);
        });
        session.MapPost("/run-next", (string sessionId, SessionManager sessions, CancellationToken ct) =>
            Run(() => sessions.RunNextAsync(sessionId, ct)));
        session.MapPost("/approvals/{requestId}", (string sessionId, string requestId, ResolveApprovalRequest body, SessionManager sessions,
            CancellationToken ct) => Run(() => sessions.ResolveApprovalAsync(sessionId, requestId, body.Decision, body.Scope ?? ApprovalScope.Once, ct)));
    }

    private static void MapProjectSettings(IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{projectId}/agents", async (string projectId, IAgentSummaries summaries, CancellationToken ct) =>
            Results.Ok(await summaries.ListForProjectAsync(projectId, ct).ConfigureAwait(false)));

        api.MapGet("/projects/{projectId}/slash-commands", (string projectId, string? provider, string? ticketId, SlashCommandService slashCommands,
            CancellationToken ct) =>
        {
            if (!ProviderWireNames.TryParse(provider, out var kind))
            {
                return Task.FromResult(Results.Json(new
                {
                    error = "Provider must be claudeCode, codex or geminiCli.",
                    code = "invalid_provider",
                }, statusCode: StatusCodes.Status400BadRequest));
            }

            return Run(() => slashCommands.ListAsync(projectId, kind, ticketId, ct));
        });

        // D15 user rules and per-project switchable built-in rules (structured runs; all ON by default).
        var rules = api.MapGroup("/projects/{projectId}/permission-rules");
        rules.MapGet("", async (string projectId, PermissionRules store, CancellationToken ct) => Results.Ok(new
        {
            rules = await store.ListAsync(projectId, ct).ConfigureAwait(false),
            builtIn = await store.GetBuiltInTiersAsync(projectId, ct).ConfigureAwait(false),
        }));
        rules.MapPut("/built-in/{ruleId}", (string projectId, string ruleId, UpdateBuiltInPermissionRuleRequest body, PermissionRules store,
            CancellationToken ct) => Run(async () =>
        {
            var builtIn = await store.SetBuiltInRuleAsync(projectId, ruleId, body.Enabled, body.ConfirmDisableDenial, ct).ConfigureAwait(false);
            return new
            {
                rules = await store.ListAsync(projectId, ct).ConfigureAwait(false),
                builtIn,
            };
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

        // D15 per-project default approval levels per provider.
        var approvals = api.MapGroup("/projects/{projectId}/approval-modes");
        approvals.MapGet("", async (string projectId, ApprovalPreferences store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(projectId, ct).ConfigureAwait(false)));
        approvals.MapPut("/{provider}", (string projectId, string provider, UpdateApprovalModeRequest body, ApprovalPreferences store,
            CancellationToken ct) =>
        {
            if (!ApprovalPreferences.TryParseProvider(provider, out var kind))
            {
                return Task.FromResult(Results.Json(new
                {
                    error = "Provider not found.",
                    code = "not_found",
                }, statusCode: StatusCodes.Status404NotFound));
            }

            return Run(() => store.SetAsync(projectId, kind, body.ApprovalMode, body.ConfirmFullAccess, ct));
        });

        // D5 / D17 configurable concurrency limits persisted in app_settings and applied live.
        var concurrency = api.MapGroup("/settings/concurrency");
        concurrency.MapGet("", async (IAppSettings settings, CancellationToken ct) =>
            Results.Ok(await settings.GetConcurrencyLimitsAsync(ct).ConfigureAwait(false)));
        concurrency.MapPut("", (UpdateConcurrencyLimitsRequest body, IAppSettings settings, SessionManager sessions, CancellationToken ct) =>
            Run(async () =>
            {
                if (body.MaxConcurrentAgents is null)
                {
                    throw new SessionException("invalid_limits", "Agents at once is required.");
                }

                if (body.MaxPerSubscription is null)
                {
                    throw new SessionException("invalid_limits", "Per subscription is required.");
                }

                var updated = await settings.UpdateConcurrencyLimitsAsync(body.MaxConcurrentAgents.Value, body.MaxPerSubscription.Value, ct).ConfigureAwait(false);
                await sessions.ReevaluateQueueAsync().ConfigureAwait(false);
                return updated;
            }));

        // D8: the context size at which chats compact themselves, for all tickets.
        var autoCompact = api.MapGroup("/settings/auto-compact");
        autoCompact.MapGet("", async (IAppSettings settings, CancellationToken ct) =>
            Results.Ok(await settings.GetAutoCompactAsync(ct).ConfigureAwait(false)));
        autoCompact.MapPut("", (JsonElement body, IAppSettings settings, CancellationToken ct) =>
            Run(() => settings.UpdateAutoCompactAsync(ParseAutoCompactThreshold(body), ct)));

        // D42: chats of Claude Code and Codex run in a terminal.
        var terminalChats = api.MapGroup("/settings/terminal-chats");
        terminalChats.MapGet("", async (IAppSettings settings, CancellationToken ct) =>
            Results.Ok(new TerminalChatsDto(await settings.UsesTerminalChatsAsync(ct).ConfigureAwait(false))));
        terminalChats.MapPut("", async (TerminalChatsDto body, IAppSettings settings, CancellationToken ct) =>
        {
            await settings.SetTerminalChatsAsync(body.Enabled, ct).ConfigureAwait(false);
            return Results.Ok(body);
        });
    }

    /// <summary>The property must be present: a missing one is a mistake, not "Default".</summary>
    private static long? ParseAutoCompactThreshold(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("thresholdTokens", out var value))
        {
            if (value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var tokens))
            {
                return tokens;
            }
        }

        throw new SessionException("invalid_auto_compact", "thresholdTokens must be a token count, or null for Default.");
    }

    private static UpdateSessionSettingsRequest ParseSettingsRequest(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new SessionException("invalid_request", "Settings payload must be a JSON object.");
        }

        string? model = null;
        var updateModel = body.TryGetProperty("model", out var modelProp);
        if (updateModel)
        {
            if (modelProp.ValueKind == JsonValueKind.String)
            {
                model = modelProp.GetString();
            }
            else if (modelProp.ValueKind != JsonValueKind.Null)
            {
                throw new SessionException("invalid_model", "The requested model identifier must be a string or null.");
            }
        }

        string? effort = null;
        var updateEffort = body.TryGetProperty("effort", out var effortProp);
        if (updateEffort)
        {
            if (effortProp.ValueKind == JsonValueKind.String)
            {
                effort = effortProp.GetString();
            }
            else if (effortProp.ValueKind != JsonValueKind.Null)
            {
                throw new SessionException("invalid_effort", "The requested reasoning effort must be a string or null.");
            }
        }

        return new UpdateSessionSettingsRequest(model, effort, updateModel, updateEffort);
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
            "not_found" or "unknown_rule" => StatusCodes.Status404NotFound,
            "ticket_busy" or "project_busy" or "busy" or "not_running" or "step_finished" or "unknown_approval" or "not_queued" or "already_dispatched"
                or "not_cancellable" or "full_access_confirmation_required" or "confirmation_required" => StatusCodes.Status409Conflict,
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
