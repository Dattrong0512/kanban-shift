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
        api.MapGet("/launch", async (LaunchContext launch, GitFacade git, IProjectsFacade projects, CancellationToken ct) =>
        {
            PendingProject? pending = null;
            if (launch.PendingProjectPath is { } path)
            {
                var repo = await git.FindRepositoryAsync(path, ct).ConfigureAwait(false);
                var root = repo?.Root.Replace('/', Path.DirectorySeparatorChar);
                var list = await projects.ListAsync(ct).ConfigureAwait(false);
                var existing = root is null ? null : list.FirstOrDefault(p => string.Equals(p.RepoPath, root, StringComparison.OrdinalIgnoreCase));
                pending = new PendingProject(path, root, repo?.CurrentBranch, existing is not null, existing?.Id);
            }

            return Results.Ok(new { pendingProject = pending });
        });

        api.MapGet("/onboarding/checks", async (EnvironmentChecker env, CancellationToken ct) =>
            Results.Ok(await env.CheckAsync(ct).ConfigureAwait(false)));

        api.MapPost("/onboarding/dismiss-suggestion", (LaunchContext launch) => { launch.ClearSuggestion(); return Results.NoContent(); });

        // Native folder picker on the user's desktop (the server *is* the user's local process). Returns null when cancelled.
        api.MapPost("/system/pick-folder", async (CancellationToken ct) =>
            Results.Ok(new
            {
                path = await FolderPicker.PickAsync("Select a Git repository", ct).ConfigureAwait(false)
            }));
    }
}
