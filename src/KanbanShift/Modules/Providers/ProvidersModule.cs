using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Providers;

public sealed class ProvidersModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services) => services.AddSingleton<ProvidersFacade>();

    public void MapEndpoints(IEndpointRouteBuilder api) =>
        api.MapGet("/providers", async (ProvidersFacade providers, CancellationToken ct) => Results.Ok(await providers.DetectAsync(ct).ConfigureAwait(false)));
}
