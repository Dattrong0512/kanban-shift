using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Git.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Git;

public sealed class GitModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services) => services.AddSingleton<GitFacade>();
    public void MapEndpoints(IEndpointRouteBuilder api) { }
}
