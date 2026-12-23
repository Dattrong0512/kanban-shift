using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Git.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Git;

public sealed class GitModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<GitFacade>();
        services.AddSingleton<WorkspaceGitCache>();
        services.AddSingleton<GitService>();
        services.AddSingleton<CheckoutService>();
        services.AddSingleton<GitDiffService>();
        services.AddSingleton<FingerprintService>();
        services.AddSingleton<WorktreeService>();
        services.AddSingleton<IWorkspaces, Workspaces>();
        services.AddSingleton<RepoWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<RepoWatcher>());
        services.AddHostedService<GitShutdown>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<RepoWatcher>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api) => GitEndpoints.Map(api);
}
