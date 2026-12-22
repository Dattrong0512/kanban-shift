using KanbanShift.Infrastructure;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Git;

public sealed record SwitchRequest(string? Branch, string? FromRemote);

public sealed record StageRequest(IReadOnlyList<string>? Paths);

public sealed record PushRequest(string? Remote, bool AcknowledgeSecrets, string? PreviewToken = null);

public sealed record CommitRequest(string? Message, IReadOnlyList<string>? Paths, bool StagedOnly = false);

public sealed record GenerateCommitMessageRequest(string? TicketKey = null, string? TicketTitle = null);

public sealed record MergeRequest(string? SourceBranch);

public sealed record RemoveWorktreeRequest(string? Path);

public sealed record CleanupWorktreeRequest(string? Path, string? Branch, bool DeleteBranch = true);

public sealed record DeleteBranchRequest(string? Branch);

public sealed record SyncRequest(string? BaseBranch = null, string? Strategy = null, bool FetchFirst = false, bool? Fetch = null);

public sealed record RevertRequest(string? Sha);

/// <summary>REST surface of the Git module: <c>/api/projects/{projectId}/git/...</c>.</summary>
internal static class GitEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/projects/{projectId}/git");

        g.MapGet("/status", (string projectId, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p => Results.Ok(await git.GetStatusAsync(p.RepoPath, ct).ConfigureAwait(false)), ct));

        g.MapGet("/branches", (string projectId, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p => Results.Ok(await git.GetBranchesAsync(p.RepoPath, p.DefaultBaseBranch, ct).ConfigureAwait(false)), ct));

        g.MapPost("/fetch", (string projectId, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                await git.FetchAsync(p.RepoPath, ct).ConfigureAwait(false);
                return Results.Ok(await git.GetStatusAsync(p.RepoPath, ct).ConfigureAwait(false));
            }, ct));

        g.MapPost("/switch", (string projectId, SwitchRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.SwitchAsync(p.RepoPath, body.Branch ?? "", body.FromRemote, ct).ConfigureAwait(false)), ct));

        g.MapPost("/stage", (string projectId, StageRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.StageAsync(p.RepoPath, body.Paths ?? [], ct).ConfigureAwait(false)), ct));

        g.MapPost("/unstage", (string projectId, StageRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.UnstageAsync(p.RepoPath, body.Paths ?? [], ct).ConfigureAwait(false)), ct));

        g.MapPost("/commit-message", async (string projectId, HttpRequest request, IProjectsFacade projects, GitService git, CancellationToken ct) =>
        {
            var body = request.HasJsonContentType()
                ? await request.ReadFromJsonAsync<GenerateCommitMessageRequest>(ct).ConfigureAwait(false)
                : null;
            return await WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.GenerateCommitMessageAsync(p.RepoPath, body?.TicketKey, body?.TicketTitle, null, ct).ConfigureAwait(false)), ct)
                .ConfigureAwait(false);
        });

        g.MapGet("/publish/preview", (string projectId, string? remote, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p => Results.Ok(await git.PreviewPublishAsync(p.RepoPath, remote, ct).ConfigureAwait(false)), ct));

        g.MapPost("/push", (string projectId, PushRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.PushAsync(p.RepoPath, body.Remote, body.AcknowledgeSecrets, body.PreviewToken, ct).ConfigureAwait(false)), ct));

        g.MapPost("/commit", (string projectId, CommitRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(body.StagedOnly || body.Paths is null
                    ? await git.CommitStagedAsync(p.RepoPath, body.Message ?? "", ct).ConfigureAwait(false)
                    : await git.CommitAsync(p.RepoPath, body.Message ?? "", body.Paths, ct).ConfigureAwait(false)), ct));

        g.MapGet("/merge/preview", (string projectId, string? source, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.PreviewMergeAsync(p.RepoPath, source ?? "", ct).ConfigureAwait(false)), ct));

        g.MapPost("/merge", (string projectId, MergeRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.MergeAsync(p.RepoPath, body.SourceBranch ?? "", ct).ConfigureAwait(false)), ct));

        g.MapPost("/branches/delete", (string projectId, DeleteBranchRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                await git.DeleteBranchAsync(p.RepoPath, body.Branch ?? "", ct).ConfigureAwait(false);
                return Results.NoContent();
            }, ct));

        g.MapPost("/sync", async (string projectId, HttpRequest request, IProjectsFacade projects, GitService git, CancellationToken ct) =>
        {
            var body = request.HasJsonContentType() && request.ContentLength != 0
                ? await request.ReadFromJsonAsync<SyncRequest>(ct).ConfigureAwait(false)
                : null;
            return await WithProjectAsync(projectId, projects, async p =>
            {
                var baseBranch = string.IsNullOrWhiteSpace(body?.BaseBranch) ? p.DefaultBaseBranch : body.BaseBranch;
                var fetchFirst = (body?.FetchFirst ?? false) || (body?.Fetch ?? false);
                return Results.Ok(await git.SyncFromBaseAsync(p.RepoPath, baseBranch, body?.Strategy, fetchFirst, ct).ConfigureAwait(false));
            }, ct).ConfigureAwait(false);
        });

        g.MapGet("/commits", (string projectId, int? limit, string? @base, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.ListCommitsAsync(p.RepoPath, limit ?? 15, @base, ct).ConfigureAwait(false)), ct));

        g.MapPost("/revert", (string projectId, RevertRequest body, IProjectsFacade projects, GitService git, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await git.RevertCommitAsync(p.RepoPath, body.Sha ?? "", ct).ConfigureAwait(false)), ct));

        g.MapGet("/changes", (string projectId, string? mode, string? @base, bool? includeContent, bool? force, HttpRequest request,
            IProjectsFacade projects, GitDiffService diff, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                var diffMode = ParseMode(mode);
                var resolvedBase = string.IsNullOrWhiteSpace(@base) && diffMode == DiffMode.Base && !string.IsNullOrWhiteSpace(p.DefaultBaseBranch)
                    ? await GitDiffService.DetectDefaultBaseAsync(p.RepoPath, p.DefaultBaseBranch, ct).ConfigureAwait(false)
                    : @base;
                var requestedPaths = ReadQueryPaths(request);
                return Results.Ok(await diff.GetChangesAsync(
                    p.RepoPath,
                    diffMode,
                    resolvedBase,
                    includeContent ?? true,
                    requestedPaths,
                    force == true,
                    ct).ConfigureAwait(false));
            }, ct));

        g.MapGet("/diff", (string projectId, string? mode, string? @base, IProjectsFacade projects, GitDiffService diff, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                var diffMode = ParseMode(mode);
                var resolvedBase = string.IsNullOrWhiteSpace(@base) && diffMode == DiffMode.Base && !string.IsNullOrWhiteSpace(p.DefaultBaseBranch)
                    ? await GitDiffService.DetectDefaultBaseAsync(p.RepoPath, p.DefaultBaseBranch, ct).ConfigureAwait(false)
                    : @base;
                return Results.Ok(await diff.GetSummaryAsync(p.RepoPath, diffMode, resolvedBase, ct).ConfigureAwait(false));
            }, ct));

        g.MapGet("/diff/file", (string projectId, string? mode, string? @base, string? path, bool? force, IProjectsFacade projects, GitDiffService diff,
            CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                var diffMode = ParseMode(mode);
                var resolvedBase = string.IsNullOrWhiteSpace(@base) && diffMode == DiffMode.Base && !string.IsNullOrWhiteSpace(p.DefaultBaseBranch)
                    ? await GitDiffService.DetectDefaultBaseAsync(p.RepoPath, p.DefaultBaseBranch, ct).ConfigureAwait(false)
                    : @base;
                return Results.Ok(await diff.GetFileDiffAsync(p.RepoPath, diffMode, resolvedBase, path ?? "", force == true, ct).ConfigureAwait(false));
            }, ct));

        g.MapGet("/fingerprint", (string projectId, IProjectsFacade projects, FingerprintService fingerprints, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p => Results.Ok(await fingerprints.ComputeAsync(p.RepoPath, ct).ConfigureAwait(false)), ct));

        g.MapGet("/worktrees", (string projectId, IProjectsFacade projects, WorktreeService worktrees, CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p => Results.Ok(await worktrees.ListAsync(p.RepoPath, ct).ConfigureAwait(false)), ct));

        g.MapPost("/worktrees/preview", (string projectId, WorkspaceRequest body, IProjectsFacade projects, WorktreeService worktrees, AppPaths paths,
            CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                var effective = string.IsNullOrWhiteSpace(body.DefaultBaseBranch) ? body with { DefaultBaseBranch = p.DefaultBaseBranch } : body;
                return Results.Ok(await worktrees.PreviewAsync(p.RepoPath, paths.Worktrees, ShortId(p.Id), effective, ct).ConfigureAwait(false));
            }, ct));

        g.MapPost("/worktrees", (string projectId, WorkspaceRequest body, IProjectsFacade projects, WorktreeService worktrees, AppPaths paths,
            CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                var effective = string.IsNullOrWhiteSpace(body.DefaultBaseBranch) ? body with { DefaultBaseBranch = p.DefaultBaseBranch } : body;
                return Results.Ok(await worktrees.CreateAsync(p.RepoPath, paths.Worktrees, ShortId(p.Id), effective, ct).ConfigureAwait(false));
            }, ct));

        g.MapPost("/worktrees/remove", (string projectId, RemoveWorktreeRequest body, IProjectsFacade projects, WorktreeService worktrees,
            CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
            {
                await worktrees.RemoveAsync(p.RepoPath, body.Path ?? "", ct).ConfigureAwait(false);
                return Results.NoContent();
            }, ct));

        g.MapPost("/worktrees/cleanup", (string projectId, CleanupWorktreeRequest body, IProjectsFacade projects, WorktreeService worktrees,
            CancellationToken ct) =>
            WithProjectAsync(projectId, projects, async p =>
                Results.Ok(await worktrees.CleanupAsync(p.RepoPath, body.Path, body.Branch, body.DeleteBranch, ct).ConfigureAwait(false)), ct));
    }

    /// <summary>Folder name under the worktree root: the random tail of the project ULID (short, stable, unique enough).</summary>
    internal static string ShortId(string projectId) => projectId[^6..].ToLowerInvariant();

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

    private static DiffMode ParseMode(string? mode)
    {
        if (string.IsNullOrEmpty(mode) || mode.Equals("current", StringComparison.OrdinalIgnoreCase))
        {
            return DiffMode.Current;
        }

        if (mode.Equals("base", StringComparison.OrdinalIgnoreCase))
        {
            return DiffMode.Base;
        }

        throw new GitOperationException("invalid_mode", "Diff mode must be 'current' or 'base'.");
    }

    private static async Task<IResult> WithProjectAsync(string projectId, IProjectsFacade projects, Func<ProjectDto, Task<IResult>> action,
        CancellationToken ct)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false);

        if (project is null)
        {
            return Results.Json(new { error = "Project not found.", code = "project_not_found" }, statusCode: StatusCodes.Status404NotFound);
        }

        try
        {
            return await action(project).ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            return Results.Json(new { error = ex.Message, code = ex.Code, detail = ex.Detail }, statusCode: StatusFor(ex.Code));
        }
    }

    private static int StatusFor(string code)
    {
        if (code.StartsWith("invalid_", StringComparison.Ordinal)
            || code is "message_required" or "message_too_long" or "nothing_selected" or "nothing_staged" or "nothing_to_summarize" or "nested_repository")
        {
            return StatusCodes.Status400BadRequest;
        }

        return code switch
        {
            "git_missing" => StatusCodes.Status503ServiceUnavailable,
            "git_timeout" => StatusCodes.Status504GatewayTimeout,
            "commit_failed" => StatusCodes.Status422UnprocessableEntity,
            "unknown_ref" or "unknown_worktree" or "unknown_remote" => StatusCodes.Status404NotFound,
            _ => StatusCodes.Status409Conflict,
        };
    }
}
