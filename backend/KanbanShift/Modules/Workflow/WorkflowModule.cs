using KanbanShift.Modules.McpProxy.Contracts;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Context;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.Evidence;
using KanbanShift.Modules.Workflow.Team;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.Workflow;

public sealed record ConfirmAcRequest(IReadOnlyList<string> Items);

public sealed record WorkflowActionRequest(string? Text, Column? Column, bool Skip = false);

public sealed record EditPlanRequest(string? Markdown, int? BaseVersion = null);


/// <summary>Workflow engine (M5): state machine, steps, gates and the ticket workflow REST surface.</summary>
public sealed class WorkflowModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new WorkflowOptions());
        services.AddSingleton<VerificationCommands>();
        services.AddSingleton<EvidencePaths>();
        services.AddSingleton<ITestRunCollector, TestRunCollector>();
        services.AddSingleton<VerificationReport>();
        services.AddSingleton<ITestFailureTriage, TestFailureTriage>();
        services.AddSingleton<IVerificationManifestStore>(sp => sp.GetRequiredService<VerificationCommands>());
        services.AddSingleton<IApprovedCommandSource, ApprovedVerificationCommands>();
        services.AddSingleton<ITicketWorkspaceLookup, TicketWorkspaceLookup>();
        services.AddSingleton<StepAgents>();
        services.AddSingleton<WorkerMailbox>();
        services.AddSingleton<IAgentStepTools>(sp => sp.GetRequiredService<WorkerMailbox>());
        services.AddSingleton<AgentChoices>();
        services.AddSingleton<SharedContext>();
        services.AddSingleton<TeamSessions>();
        services.AddSingleton<TeamServices>();
        services.AddSingleton<TeamImplement>();
        services.AddSingleton<KanbanShift.Modules.Projects.Contracts.IProjectRemovalHook, TeamRemoval>();
        services.AddSingleton<TeamReview>();
        services.AddSingleton<WorkflowEngine>();
        services.AddSingleton<Git.Contracts.ICheckoutTickets>(sp => sp.GetRequiredService<WorkflowEngine>());
        services.AddSingleton<IWorkflow>(sp => sp.GetRequiredService<WorkflowEngine>());
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<WorkflowEngine>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<WorkflowEngine>());
        services.AddHostedService(sp => sp.GetRequiredService<WorkflowEngine>());
        services.AddSingleton<WorkspaceWriter>();
        services.AddSingleton<ITicketChat>(sp => sp.GetRequiredService<WorkspaceWriter>());
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<WorkspaceWriter>());
        services.AddHostedService(sp => sp.GetRequiredService<WorkspaceWriter>());
        services.AddSingleton<LeadChat>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<LeadChat>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<LeadChat>());
        services.AddHostedService(sp => sp.GetRequiredService<LeadChat>());
        services.AddSingleton<INewsSource, WorkflowNews>();
        services.AddSingleton<IBusyWork>(sp => ActivatorUtilities.CreateInstance<BusyTickets>(sp, """
            SELECT ticket_id AS TicketId, CASE col WHEN 'explain' THEN 'Explain' WHEN 'plan' THEN 'Plan' WHEN 'planReview' THEN 'Plan review'
                WHEN 'implement' THEN 'Implement' WHEN 'testing' THEN 'Testing' WHEN 'codeReview' THEN 'Code review' ELSE 'Workflow' END AS What
            FROM ticket_workflow WHERE substate = 'running'
            """));
        services.AddSingleton<TicketWatcher>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<TicketWatcher>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<TicketWatcher>());
        services.AddHostedService(sp => sp.GetRequiredService<TicketWatcher>());
        services.AddSingleton<ManualChangeWatcher>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<ManualChangeWatcher>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<ManualChangeWatcher>());
        services.AddHostedService(sp => sp.GetRequiredService<ManualChangeWatcher>());
        services.AddEvidence();
        services.AddSingleton<IStepRunHistory, StepRunHistory>();
        services.AddSingleton<TicketAgentsQuery>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapEvidence();
        api.MapWriter();
        api.MapLeadChat();

        // D10: verification commands are project settings; detected ones stay proposed until the user approves them.
        var v = api.MapGroup("/projects/{projectId}/verification");
        v.MapGet("", async (string projectId, VerificationCommands commands, CancellationToken ct) =>
        {
            var list = await commands.ListAsync(projectId, ct: ct).ConfigureAwait(false);
            return Results.Ok(new
            {
                commands = list,
                configHash = VerificationCommands.ConfigHash([.. list.Where(c => c.Status == "approved")]),
            });
        });
        v.MapPost("/detect", (string projectId, VerificationCommands commands, CancellationToken ct) =>
            Run(() => commands.DetectAsync(projectId, ct)));
        v.MapPost("", (string projectId, VerificationCommandRequest body, VerificationCommands commands, CancellationToken ct) =>
            Run(() => commands.AddAsync(projectId, body, ct)));
        api.MapPost("/verification-commands/{id}/approve", async (string id, VerificationCommands commands, CancellationToken ct) =>
        {
            try
            {
                return await commands.ApproveAsync(id, ct).ConfigureAwait(false) ? Results.NoContent() : CommandNotFound();
            }
            catch (WorkflowException ex)
            {
                return ErrorResult(ex);
            }
        });
        api.MapDelete("/verification-commands/{id}", async (string id, VerificationCommands commands, CancellationToken ct) =>
            await commands.RemoveAsync(id, ct).ConfigureAwait(false) ? Results.NoContent() : CommandNotFound());

        api.MapGet("/projects/{projectId}/workflows", async (string projectId, WorkflowEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.ListCardsAsync(projectId, ct).ConfigureAwait(false)));

        api.MapGet("/projects/{projectId}/workflow-defaults", async (string projectId, WorkflowEngine engine, CancellationToken ct) =>
        {
            var defaults = await engine.GetProjectDefaultsAsync(projectId, ct).ConfigureAwait(false);
            return defaults is null
                ? Results.Text("null", "application/json; charset=utf-8")
                : Results.Ok(defaults);
        });
        api.MapPut("/projects/{projectId}/workflow-defaults", (string projectId, ProjectWorkflowDefaultsDto body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.SaveProjectDefaultsAsync(projectId, body, ct)));

        api.MapGet("/projects/{projectId}/workflow-settings", async (string projectId, WorkflowEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.GetWorkflowSettingsAsync(projectId, ct).ConfigureAwait(false)));
        api.MapPut("/projects/{projectId}/workflow-settings", (string projectId, ProjectWorkflowSettingsDto body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.SaveWorkflowSettingsAsync(projectId, body, ct)));

        // D38: the team that new tickets of the project start with.
        api.MapGet("/projects/{projectId}/workflow-team", async (string projectId, WorkflowEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.GetProjectTeamAsync(projectId, ct).ConfigureAwait(false)));
        api.MapPut("/projects/{projectId}/workflow-team", (string projectId, TeamDto body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.SaveProjectTeamAsync(projectId, body, ct)));

        api.MapTestReportEndpoints();
        api.MapGet("/tickets/{ticketId}/agents", async (string ticketId, TicketAgentsQuery query, CancellationToken ct) =>
            await query.GetAsync(ticketId, ct).ConfigureAwait(false) is { } dto ? Results.Ok(dto) : NotFound());
        var g = api.MapGroup("/tickets/{ticketId}/workflow");
        g.MapGet("", async (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            await engine.GetAsync(ticketId, ct).ConfigureAwait(false) is { } dto ? Results.Ok(dto) : NotFound());
        g.MapPost("/start", (string ticketId, StartTicketRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.StartTicketAsync(ticketId, body, ct)));
        g.MapPost("/start/preview", (string ticketId, StartPreviewRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.PreviewStartAsync(ticketId, body, ct)));
        g.MapGet("/delivery", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.GetDeliveryAsync(ticketId, ct)));
        g.MapPost("/delivery/commit", (string ticketId, DeliveryCommitRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.CommitDeliveryAsync(ticketId, body, ct)));
        g.MapPost("/delivery/push", (string ticketId, DeliveryPushRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.PushDeliveryAsync(ticketId, body.AcknowledgeSecrets, body.PreviewToken, ct)));
        g.MapPost("/confirm-ac", (string ticketId, ConfirmAcRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.ConfirmAcAsync(ticketId, body.Items ?? [], ct)));
        g.MapPost("/answer", (string ticketId, AnswerReviewRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.AnswerAsync(ticketId, body, ct)));
        g.MapPut("/reviews/{reviewId}/findings/{findingId}", (string ticketId, string reviewId, string findingId, FindingMarkRequest body,
            WorkflowEngine engine, CancellationToken ct) => Run(() => engine.MarkFindingAsync(ticketId, reviewId, findingId, body.Resolved, ct)));
        g.MapGet("/watch", (string ticketId, TicketWatcher watcher, CancellationToken ct) => watcher.GetAsync(ticketId, ct));
        g.MapPut("/watch", async (string ticketId, WatchRequest request, TicketWatcher watcher, Tickets.Contracts.ITickets tickets, CancellationToken ct) =>
        {
            if (request.Mode is not ("disabled" or "notify" or "auto") || request.Minutes is < 1 or > 1440 || request.DailyLimit is < 1 or > 20)
            {
                return Results.BadRequest();
            }

            if (await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            await watcher.SaveAsync(ticketId, request, ct).ConfigureAwait(false);
            return Results.Ok(await watcher.GetAsync(ticketId, ct).ConfigureAwait(false));
        });
        g.MapGet("/compare", (string ticketId, int from, int to, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.CompareAsync(ticketId, from, to, ct)));
        g.MapGet("/git/status", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.WorkspaceStatusAsync(ticketId, ct)));
        g.MapGet("/git/branches", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.WorkspaceBranchesAsync(ticketId, ct)));
        g.MapPost("/git/stage", (string ticketId, DeliveryStageRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.StageDeliveryAsync(ticketId, body.Paths ?? [], ct)));
        g.MapPost("/git/unstage", (string ticketId, DeliveryStageRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.UnstageDeliveryAsync(ticketId, body.Paths ?? [], ct)));
        g.MapPost("/git/commit-message", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.GenerateDeliveryCommitMessageAsync(ticketId, ct)));
        g.MapGet("/git/merge/preview", (string ticketId, string? source, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.PreviewMergeDeliveryAsync(ticketId, source, ct)));
        g.MapPost("/git/merge", async (string ticketId, HttpRequest request, WorkflowEngine engine, CancellationToken ct) =>
        {
            var body = await ReadOptionalJsonAsync<MergeTicketRequest>(request, ct).ConfigureAwait(false);
            return await Run(() => engine.MergeDeliveryAsync(
                ticketId,
                body?.CleanupAfterMerge ?? false,
                body?.SourceBranch,
                body?.PreviewToken,
                body?.DeleteBranch ?? true,
                ct)).ConfigureAwait(false);
        });
        g.MapPost("/git/cleanup", async (string ticketId, HttpRequest request, WorkflowEngine engine, CancellationToken ct) =>
        {
            var body = await ReadOptionalJsonAsync<CleanupTicketWorkspaceRequest>(request, ct).ConfigureAwait(false);
            return await Run(() => engine.CleanupTicketWorkspaceAsync(ticketId, body?.DeleteBranch ?? true, ct)).ConfigureAwait(false);
        });
        g.MapPost("/git/sync", async (string ticketId, HttpRequest request, WorkflowEngine engine, CancellationToken ct) =>
        {
            var body = await ReadOptionalJsonAsync<DeliverySyncRequest>(request, ct).ConfigureAwait(false);
            var fetchFirst = (body?.FetchFirst ?? false) || (body?.Fetch ?? false);
            return await Run(() => engine.SyncDeliveryAsync(
                ticketId,
                body?.BaseBranch,
                body?.Strategy,
                fetchFirst,
                ct)).ConfigureAwait(false);
        });
        g.MapGet("/git/commits", (string ticketId, int? limit, string? @base, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.ListDeliveryCommitsAsync(ticketId, limit ?? 15, @base, ct)));
        g.MapPost("/git/revert", (string ticketId, DeliveryRevertRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.RevertDeliveryAsync(ticketId, body.Sha ?? "", ct)));
        g.MapGet("/git/publish/preview", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.WorkspacePublishAsync(ticketId, ct)));
        g.MapGet("/git/changes", (string ticketId, string? mode, string? @base, bool? includeContent, bool? force, HttpRequest request,
            WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.WorkspaceChangesAsync(ticketId, mode, @base, includeContent ?? true, ReadQueryPaths(request), force == true, ct)));
        g.MapGet("/git/diff", (string ticketId, string? mode, string? @base, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.WorkspaceSummaryAsync(ticketId, mode, @base, ct)));
        g.MapGet("/diff", (string ticketId, string? path, string? mode, string? @base, bool? force, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.WorkspaceDiffAsync(ticketId, path ?? "", mode, @base, force == true, ct)));
        g.MapPut("/plan", (string ticketId, EditPlanRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.EditPlanAsync(ticketId, body.Markdown ?? "", body.BaseVersion, ct)));
        g.MapPut("/team", (string ticketId, TeamDto body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.UpdateTeamAsync(ticketId, body, ct)));
        g.MapPut("/lead", (string ticketId, AgentChoiceDto body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.SwitchLeadAsync(ticketId, body, ct)));
        g.MapPut("/reviewer", (string ticketId, AgentChoiceDto body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.ChangeReviewerAsync(ticketId, body, ct)));
        g.MapPost("/waiveFormal", (string ticketId, WaiveFormalRequest body, WorkflowEngine engine, CancellationToken ct) =>
            Run(() => engine.WaiveFormalAsync(ticketId, body.Reason, ct)));
        g.MapGet("/context", async (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.GetSharedContextAsync(ticketId, ct).ConfigureAwait(false)));
        g.MapPost("/plan/export", (string ticketId, WorkflowEngine engine, CancellationToken ct) =>
            Run(async () => new
            {
                path = await engine.ExportPlanAsync(ticketId, ct).ConfigureAwait(false),
            }));
        g.MapTestTriage();
        // Most actions have no body (Retry, Cancel, Run tests): read it only when one is sent.
        g.MapPost("/{action}", async (string ticketId, string action, HttpRequest request, WorkflowEngine engine, CancellationToken ct) =>
        {
            var body = request.HasJsonContentType() ? await request.ReadFromJsonAsync<WorkflowActionRequest>(ct).ConfigureAwait(false) : null;
            return await Run(() => engine.CommandAsync(ticketId, action, body?.Text, body?.Column, body?.Skip == true, ct)).ConfigureAwait(false);
        });
    }

    private static async Task<T?> ReadOptionalJsonAsync<T>(HttpRequest request, CancellationToken ct)
        where T : class
    {
        if (!request.HasJsonContentType() || request.ContentLength == 0)
        {
            return null;
        }

        return await request.ReadFromJsonAsync<T>(ct).ConfigureAwait(false);
    }

    private static List<string>? ReadQueryPaths(HttpRequest request)
    {
        if (!request.Query.TryGetValue("paths", out var values) || values.Count == 0)
        {
            return null;
        }

        var list = new List<string>(values.Count);

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                list.Add(value);
            }
        }

        return list.Count == 0 ? null : list;
    }

    internal static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (WorkflowException ex)
        {
            return ErrorResult(ex);
        }
    }

    private static IResult ErrorResult(WorkflowException ex)
    {
        var status = ex.Code switch
        {
            "not_found" or "unknown_ref" => StatusCodes.Status404NotFound,
            "invalid" or "invalid_ac" or "invalid_message" or "invalid_answer" or "unknown_action" or "message_required" or "message_too_long"
                or "nothing_selected" or "nothing_staged" or "nothing_to_summarize" or "invalid_path" or "invalid_ref" or "invalid_branch"
                or "invalid_strategy" or "workspace_invalid_branch" or "workspace_invalid_ref" or "workspace_invalid_issue_key"
                or "forbidden_command" or "nested_repository" or "invalid_team" => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status409Conflict,
        };
        return Results.Json(new
        {
            error = ex.Message,
            code = ex.Code,
            detail = ex.Detail,
        }, statusCode: status);
    }

    private static IResult CommandNotFound() => Results.Json(new
    {
        error = "Verification command not found.",
        code = "not_found",
    }, statusCode: StatusCodes.Status404NotFound);

    private static IResult NotFound() => Results.Json(new
    {
        error = "Ticket not found.",
        code = "not_found",
    }, statusCode: StatusCodes.Status404NotFound);
}
