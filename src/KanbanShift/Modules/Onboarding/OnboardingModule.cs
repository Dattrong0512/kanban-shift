using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Windows;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Onboarding;

public sealed record PendingProject(string Path, string? RepoRoot, string? Branch, bool AlreadyAdded, string? ExistingProjectId);

public sealed class OnboardingModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services) => services.AddSingleton<EnvironmentChecker>();

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        // GET /api/onboarding → environment checks + the repository passed on the command line (`kanban-shift .`).
        api.MapGet("/onboarding", async (EnvironmentChecker env, LaunchContext launch, GitFacade git, IProjectsFacade projects, CancellationToken ct) =>
        {
            var reportTask = env.CheckAsync(ct);
            var list = await projects.ListAsync(ct).ConfigureAwait(false);
            PendingProject? pending = null;
            if (launch.PendingProjectPath is { } path)
            {
                var repo = await git.FindRepositoryAsync(path, ct).ConfigureAwait(false);
                var root = repo?.Root.Replace('/', '\\');
                var existing = root is null ? null : list.FirstOrDefault(p => string.Equals(p.RepoPath, root, StringComparison.OrdinalIgnoreCase));
                pending = new PendingProject(path, root, repo?.CurrentBranch, existing is not null, existing?.Id);
            }
            var report = await reportTask.ConfigureAwait(false);
            return Results.Ok(new
            {
                checks = report.Checks,
                healthy = report.Healthy,
                projectCount = list.Count,
                pendingProject = pending
            });
        });

        api.MapPost("/onboarding/dismiss-suggestion", (LaunchContext launch) => { launch.ClearSuggestion(); return Results.NoContent(); });

        // Native folder picker on the user's desktop (the server *is* the user's local process). Returns null when cancelled.
        api.MapPost("/system/pick-folder", async (CancellationToken ct) =>
            Results.Ok(new
            {
                path = await FolderPicker.PickAsync("Select a Git repository", ct).ConfigureAwait(false)
            }));
    }
}
