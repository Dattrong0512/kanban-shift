using System.Text.Json;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.IssueTracking;

public sealed record ApiTokenRequest(string? Email, string? Token, string? SiteUrl);

public sealed record SelectSiteRequest(string? CloudId);

public sealed record ProjectJiraSettingsRequest(string? JiraProjectKey, AcSourceDto? AcSource, string[]? RequirementAuthors);

public sealed record JiraSearchRequest(string? Jql, string? NextPageToken, int? MaxResults);

public sealed record ResolveBoardSourceRequest(string? Url);

public sealed record SaveBoardSourceRequest(string? ProjectKey, string? View, string? SourceUrl);

public sealed record BoardSourcePreviewRequest(string? Cursor, int? MaxResults);

public sealed class IssueTrackingModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new JiraOptions());
        services.AddSingleton<JiraGateway>();
        services.AddSingleton<JiraCredentialCleanup>();
        services.AddHostedService(sp => sp.GetRequiredService<JiraCredentialCleanup>());
        services.AddSingleton<JiraConnectionService>();
        services.AddSingleton<IIssueTracker>(sp => sp.GetRequiredService<JiraConnectionService>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var jira = api.MapGroup("/jira");
        jira.MapGet("/connection", (JiraConnectionService s, CancellationToken ct) => Run(() => s.GetConnectionAsync(ct)));

        // The OAuth scopes KanbanShift asks Atlassian for, so Settings can show them before and after connecting (read-only).
        jira.MapGet("/permissions", (JiraOptions options) => Results.Ok(new
        {
            scopes = options.Scopes,
            readOnly = options.Scopes.All(s => !s.StartsWith("write:", StringComparison.Ordinal) && !s.StartsWith("delete:", StringComparison.Ordinal)),
        }));
        jira.MapPost("/connection/oauth", (HttpContext ctx, JiraConnectionService s, CancellationToken ct) =>
            Run(() => s.StartOAuthAsync(LoopbackAuthorization.TryGetReturnOrigin(ctx.Request.Scheme, ctx.Request.Host.Value), ct)));
        jira.MapPost("/connection/cancel", (JiraConnectionService s, CancellationToken ct) => Run(() => s.CancelConnectAsync(ct)));
        jira.MapPost("/connection/api-token", (ApiTokenRequest body, JiraConnectionService s, CancellationToken ct) =>
            Run(() => s.ConnectApiTokenAsync(body.Email, body.Token, body.SiteUrl, ct)));
        jira.MapPost("/connection/test", (JiraConnectionService s, CancellationToken ct) => Run(() => s.TestAsync(ct)));
        jira.MapPut("/connection/site", (SelectSiteRequest body, JiraConnectionService s, CancellationToken ct) =>
            Run(() => s.SelectSiteAsync(body.CloudId, ct)));
        jira.MapDelete("/connection", async (JiraConnectionService s, CancellationToken ct) =>
        {
            await s.DisconnectAsync(ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        jira.MapPost("/search", (JiraSearchRequest body, IIssueTracker s, CancellationToken ct) =>
            Run(() => s.SearchAsync(body.Jql ?? "", body.NextPageToken, body.MaxResults ?? 50, ct)));

        jira.MapGet("/issues/{issueKey}/fields", (string issueKey, IIssueTracker s, CancellationToken ct) =>
            Run(() => s.ListIssueFieldsAsync(issueKey, ct)));

        var project = api.MapGroup("/projects/{projectId}/jira");
        project.MapGet("", async (string projectId, IProjectsFacade projects, JiraConnectionService s, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            return await Run(() => s.GetProjectSettingsAsync(projectId, ct)).ConfigureAwait(false);
        });
        project.MapPut("", async (string projectId, ProjectJiraSettingsRequest body, IProjectsFacade projects, JiraConnectionService s,
            CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            return await Run(() => s.SaveProjectSettingsAsync(projectId, body.JiraProjectKey, body.AcSource, body.RequirementAuthors, ct)).ConfigureAwait(false);
        });
        project.MapGet("/projects", async (string projectId, IProjectsFacade projects, JiraConnectionService s, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            return await Run(() => s.ListVisibleProjectsAsync(ct)).ConfigureAwait(false);
        });
        project.MapPost("/board-source/resolve", async (string projectId, ResolveBoardSourceRequest body, IProjectsFacade projects,
            JiraConnectionService s, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            return await Run(() => s.ResolveBoardSourceUrlAsync(body.Url, ct)).ConfigureAwait(false);
        });
        project.MapGet("/board-source", async (string projectId, IProjectsFacade projects, JiraConnectionService s, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            try
            {
                var source = await s.GetBoardSourceAsync(projectId, ct).ConfigureAwait(false);
                if (source is null)
                {
                    return Results.Text("null", "application/json; charset=utf-8");
                }

                return Results.Json(source);
            }
            catch (JiraException ex)
            {
                return Error(ex);
            }
        });
        project.MapPut("/board-source", async (string projectId, SaveBoardSourceRequest body, IProjectsFacade projects,
            JiraConnectionService s, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            return await Run(() => s.SaveBoardSourceAsync(projectId, body.ProjectKey, body.View, body.SourceUrl, ct)).ConfigureAwait(false);
        });
        project.MapPost("/board-source/preview", async (string projectId, HttpRequest request, IProjectsFacade projects,
            JiraConnectionService s, ITickets tickets, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return UnknownProject();
            }

            return await Run(async () =>
            {
                var body = await ReadOptionalPreviewBodyAsync(request, ct).ConfigureAwait(false);
                var page = await s.PreviewBoardSourceSearchAsync(projectId, body?.Cursor, body?.MaxResults ?? 50, ct).ConfigureAwait(false);
                var existing = await tickets.ListAsync(projectId, ct).ConfigureAwait(false);
                var onBoard = existing.Select(t => t.IssueKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var issues = page.Issues
                    .Select(i => new BoardSourcePreviewIssueDto(
                        i.Key,
                        i.Summary,
                        i.Status,
                        i.IssueType,
                        i.Priority,
                        i.Updated,
                        onBoard.Contains(i.Key)))
                    .ToList();
                return new BoardSourcePreviewPageDto(issues, page.NextPageToken, page.IsLast);
            }).ConfigureAwait(false);
        });
    }

    private static readonly JsonSerializerOptions PreviewBodyJson = new(JsonSerializerDefaults.Web);

    private static async Task<BoardSourcePreviewRequest?> ReadOptionalPreviewBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType() || request.ContentLength == 0)
        {
            return null;
        }

        if (request.ContentLength > 64 * 1024)
        {
            throw new JiraException("invalid_request", "Request body is too large.");
        }

        using var reader = new StreamReader(request.Body);
        var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<BoardSourcePreviewRequest>(text, PreviewBodyJson);
        }
        catch (JsonException)
        {
            throw new JiraException("invalid_request", "Invalid JSON body.");
        }
    }

    private static IResult UnknownProject() => Results.Json(new
    {
        error = "Project not found.",
        code = "unknown_project",
    }, statusCode: StatusCodes.Status404NotFound);

    internal static async Task<IResult> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action().ConfigureAwait(false));
        }
        catch (JiraException ex)
        {
            return Error(ex);
        }
    }

    /// <summary>
    /// Upstream sign-in problems use 424, never 401: the UI treats 401 as "the KanbanShift session expired".
    /// </summary>
    internal static IResult Error(JiraException ex)
    {
        var status = ex.Code switch
        {
            _ when ex.Code.StartsWith("invalid_", StringComparison.Ordinal) => StatusCodes.Status400BadRequest,
            "bad_request" => StatusCodes.Status400BadRequest,
            "not_found" => StatusCodes.Status404NotFound,
            "not_implemented" => StatusCodes.Status501NotImplemented,
            "not_connected" or "no_site" or "busy" or "site_mismatch" => StatusCodes.Status409Conflict,
            "reauth_required" or "forbidden" or "authorization_denied" or "authorization_timeout" => StatusCodes.Status424FailedDependency,
            "rate_limited" => StatusCodes.Status429TooManyRequests,
            "timeout" => StatusCodes.Status504GatewayTimeout,
            _ => StatusCodes.Status502BadGateway,
        };
        return Results.Json(new
        {
            error = ex.Message,
            code = ex.Code,
        }, statusCode: status);
    }
}
