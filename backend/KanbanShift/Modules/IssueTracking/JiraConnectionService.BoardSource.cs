using Dapper;
using KanbanShift.Modules.IssueTracking.Contracts;
using Microsoft.AspNetCore.Http;

namespace KanbanShift.Modules.IssueTracking;

internal sealed partial class JiraConnectionService
{
    private const string ListVisibleProjectsOperation = "getVisibleJiraProjects";

    private sealed record BoardSourceRow(string Project_Key, string View, string? Source_Url, long Updated_At);

    // ---------------------------------------------------------------- board source & visible projects

    public async Task<IReadOnlyList<JiraProjectDto>> ListVisibleProjectsAsync(CancellationToken ct = default)
    {
        var (row, auth, cloudId) = await RequireSiteAsync(ct).ConfigureAwait(false);
        var args = new Dictionary<string, object?>
        {
            ["cloudId"] = cloudId,
            ["name"] = ListVisibleProjectsOperation,
            ["inputs"] = new Dictionary<string, object?>(),
        };

        try
        {
            var json = await RunGatewayAsync(row, () => gateway.CallJsonAsync(auth, "executeRead", args, ct), ct).ConfigureAwait(false);
            return JiraJson.ParseVisibleProjects(json);
        }
        catch (JiraException ex) when (IsUnsupportedProjectsOperation(ex))
        {
            throw new JiraException(
                "not_implemented",
                "Listing Jira projects is not supported by this Atlassian MCP connection. Paste a board link or enter the project key.",
                StatusCodes.Status501NotImplemented,
                ex);
        }
    }

    public async Task<ResolvedBoardSourceDto> ResolveBoardSourceUrlAsync(string? url, CancellationToken ct = default)
    {
        var (row, _, _) = await RequireSiteAsync(ct).ConfigureAwait(false);
        var projectKey = JiraBoardSource.ResolveBoardUrl(url, row.Site_Url);
        return new ResolvedBoardSourceDto(projectKey);
    }

    public async Task<JiraBoardSourceDto?> GetBoardSourceAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<BoardSourceRow>(new CommandDefinition(
            "SELECT project_key, view, source_url, updated_at FROM jira_board_sources WHERE project_id = @projectId",
            new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        return new JiraBoardSourceDto(row.Project_Key, JiraBoardSource.ParseView(row.View), row.Source_Url, row.Updated_At);
    }

    public async Task<JiraBoardSourceDto> SaveBoardSourceAsync(string projectId, string? projectKey, string? view, string? sourceUrl,
        CancellationToken ct = default)
    {
        var normalizedKey = JiraBoardSource.NormalizeAndValidateProjectKey(projectKey);
        var parsedView = JiraBoardSource.ParseView(view);
        var formattedView = JiraBoardSource.FormatView(parsedView);
        string? normalizedSourceUrl = null;
        if (!string.IsNullOrWhiteSpace(sourceUrl))
        {
            var (row, _, _) = await RequireSiteAsync(ct).ConfigureAwait(false);
            JiraBoardSource.ResolveBoardUrl(sourceUrl, row.Site_Url);
            normalizedSourceUrl = sourceUrl.Trim();
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO jira_board_sources(project_id, project_key, view, source_url, updated_at)
                VALUES (@projectId, @projectKey, @view, @sourceUrl, @now)
                ON CONFLICT(project_id)
                DO UPDATE SET project_key = excluded.project_key, view = excluded.view, source_url = excluded.source_url, updated_at = excluded.updated_at
                """, new
                {
                    projectId,
                    projectKey = normalizedKey,
                    view = formattedView,
                    sourceUrl = normalizedSourceUrl,
                    now,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return new JiraBoardSourceDto(normalizedKey, parsedView, normalizedSourceUrl, now);
    }

    public async Task<JiraSearchPage> PreviewBoardSourceSearchAsync(string projectId, string? cursor, int maxResults,
        CancellationToken ct = default)
    {
        var source = await GetBoardSourceAsync(projectId, ct).ConfigureAwait(false);
        if (source is null)
        {
            throw new JiraException("not_found", "No board source is saved for this project.");
        }

        var jql = JiraBoardSource.BuildBoardSourceJql(source.ProjectKey, source.View);
        var nextPageToken = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        return await SearchAsync(jql, nextPageToken, maxResults, ct).ConfigureAwait(false);
    }

    private static bool IsUnsupportedProjectsOperation(JiraException ex)
    {
        if (ex.Code == "not_found" || ex.StatusCode == StatusCodes.Status501NotImplemented)
        {
            return true;
        }

        if (ex.Code is not ("bad_request" or "jira_error" or "mcp_error"))
        {
            return false;
        }

        var message = ex.Message;
        return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
               || message.Contains("unknown", StringComparison.OrdinalIgnoreCase)
               || message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
               || message.Contains("not supported", StringComparison.OrdinalIgnoreCase)
               || message.Contains("not implemented", StringComparison.OrdinalIgnoreCase)
               || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
               || message.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
               || message.Contains("invalid operation", StringComparison.OrdinalIgnoreCase)
               || message.Contains("invalid name", StringComparison.OrdinalIgnoreCase)
               || message.Contains("no operation", StringComparison.OrdinalIgnoreCase);
    }
}
