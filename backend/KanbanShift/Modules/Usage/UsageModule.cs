using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Terminals.Contracts;
using KanbanShift.Modules.Usage.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.Usage;

internal sealed class EmptyTerminalUsageSource : ITerminalUsageSource
{
    public IReadOnlyList<UsageTerminalDescriptor> ListTerminals() => [];

    public (int Running, int Waiting) GetLiveCounts() => (0, 0);
}

internal sealed class TerminalUsageSourceAdapter(ITerminalsModule terminals) : ITerminalUsageSource
{
    public IReadOnlyList<UsageTerminalDescriptor> ListTerminals() =>
        [.. terminals.ListAll(includeEnded: true).Select(Map)];

    public (int Running, int Waiting) GetLiveCounts() => terminals.GetLiveCounts();

    private static UsageTerminalDescriptor Map(TerminalDescriptor d) => new(
        d.TerminalId,
        d.ProjectId,
        d.TicketId,
        d.TicketKey,
        d.Provider,
        d.Model,
        d.CliSessionId,
        d.ResumedFromSessionId,
        d.WorkspacePath,
        d.CodexHomePath,
        MapStatus(d.Status),
        d.CreatedAt,
        d.StartedAt,
        d.EndedAt);

    private static string MapStatus(TerminalStatus status) => status switch
    {
        TerminalStatus.Queued => "queued",
        TerminalStatus.Starting => "starting",
        TerminalStatus.Running => "running",
        TerminalStatus.Exited => "exited",
        TerminalStatus.Stopped => "stopped",
        TerminalStatus.Failed => "failed",
        TerminalStatus.Interrupted => "interrupted",
        _ => "queued",
    };
}

/// <summary>Token usage, Claude-only reported cost, live agent counts, and subscription quota summary (D5, D21).</summary>
public sealed class UsageModule : IAppModule
{
    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new UsageOptions());
        services.TryAddSingleton<ITerminalUsageSource>(sp =>
        {
            var terminals = sp.GetService<ITerminalsModule>();
            return terminals is not null ? new TerminalUsageSourceAdapter(terminals) : new EmptyTerminalUsageSource();
        });
        services.AddSingleton<UsageService>();
        services.AddSingleton<IUsageService>(sp => sp.GetRequiredService<UsageService>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/usage", async (int? days, string? projectId, IUsageService usage, CancellationToken ct) =>
            Results.Ok(await usage.GetUsageAsync(days ?? UsageService.DefaultDays, projectId, ct).ConfigureAwait(false)));
    }
}
