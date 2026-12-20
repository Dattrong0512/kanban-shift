using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Infrastructure.Hosting;

/// <summary>
/// A feature module (D21) plugs into the host through this seam, so Infrastructure never references Modules.
/// The list of modules lives in <c>AppModules</c> at the project root.
/// </summary>
public interface IAppModule
{
    void ConfigureServices(IServiceCollection services);
    void MapEndpoints(IEndpointRouteBuilder api);

    /// <summary>Endpoints outside /api (e.g. the Agent MCP Proxy). Most modules have none.</summary>
    void MapRootEndpoints(IEndpointRouteBuilder app)
    {
    }
}
