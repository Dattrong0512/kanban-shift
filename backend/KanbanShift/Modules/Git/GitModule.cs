using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Git;

public sealed class GitModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IRemoteCliCommand, RemoteCliCommand>();
        services.AddSingleton<GitHubCli>();
        services.AddSingleton<GitLabProvider>();
        services.AddSingleton<IPullRequestProvider>(sp => sp.GetRequiredService<GitHubCli>());
        services.AddSingleton<IPullRequestProvider>(sp => sp.GetRequiredService<GitLabProvider>());
        services.AddSingleton<PullRequestProviderRegistry>();
        services.AddSingleton<PullRequestEvidence>();
        services.AddSingleton<PullRequestTracker>();
        services.AddSingleton<PullRequestFlowService>();
        services.AddSingleton<INewsSource, PullRequestNews>();
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<PullRequestTracker>());
        services.AddSingleton<IProjectRemovalHook>(sp => sp.GetRequiredService<PullRequestTracker>());
        services.AddHostedService(sp => sp.GetRequiredService<PullRequestTracker>());
        services.AddSingleton<IPullRequestOperations, GitHubOperations>();
        services.AddSingleton<IPullRequestOperations, GitLabOperations>();
        services.AddSingleton<Checkpoints>();
        services.AddSingleton<ICheckpoints>(sp => sp.GetRequiredService<Checkpoints>());
        services.AddSingleton<ICheckpointChanges>(sp => sp.GetRequiredService<Checkpoints>());
        services.AddSingleton<ITicketRemovalHook>(sp => sp.GetRequiredService<Checkpoints>());
        services.AddSingleton<ReviewCommentStore>();
        services.AddSingleton<ReviewComments>();
        services.AddSingleton<IReviewNotes>(sp => sp.GetRequiredService<ReviewComments>());
        services.AddSingleton<WorkspaceFiles>();
        services.AddSingleton<LocalWorkspace>();
        services.AddSingleton<GitFacade>();
        services.AddSingleton<WorkspaceGitCache>();
        services.AddSingleton<GitService>();
        services.AddSingleton<CheckoutService>();
        if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IFileOpener, MacFileOpener>();
        }
        else
        {
            services.AddSingleton<IFileOpener, FileOpener>();
        }

        services.AddSingleton<GitDiffService>();
        services.AddSingleton<FingerprintService>();
        services.AddSingleton<WorktreeService>();
        services.AddSingleton<IWorkspaces, Workspaces>();
        services.AddSingleton<ITeamWorkspaces, TeamWorkspaces>();
        services.AddSingleton<RepoWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<RepoWatcher>());
        services.AddHostedService<GitShutdown>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<RepoWatcher>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        GitEndpoints.Map(api);
        PullRequestEndpoints.Map(api);
        PullRequestOperationEndpoints.Map(api);
        ReviewEndpoints.Map(api);
        WorkspaceFileEndpoints.Map(api);
        LocalWorkspaceEndpoints.MapEndpoints(api);
    }
}
