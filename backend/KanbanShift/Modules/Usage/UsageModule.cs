using System.Globalization;
using System.Text;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Providers.Contracts;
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
        [.. terminals.ListAll(includeEnded: true).Where(d => d.Kind == TerminalKind.Agent && d.TicketId is not null && d.TicketKey is not null).Select(Map)];

    public (int Running, int Waiting) GetLiveCounts() => terminals.GetLiveCounts();

    private static UsageTerminalDescriptor Map(TerminalDescriptor d) => new(
        d.TerminalId,
        d.ProjectId,
        d.TicketId!,
        d.TicketKey!,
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

/// <summary>Token usage, per-session/ticket telemetry, reported + estimated costs, live agent counts, and subscription quota summaries (D5, D21).</summary>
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
        services.AddSingleton<UsageIndexer>();
        services.AddSingleton<UsageService>();
        services.AddSingleton<IUsageService>(sp => sp.GetRequiredService<UsageService>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/usage", async (
            int? days,
            string? period,
            string? projectId,
            string? provider,
            int? tzOffsetMinutes,
            IUsageService usage,
            CancellationToken ct) =>
            Results.Ok(await usage.GetUsageAsync(Query(days, period, projectId, provider, tzOffsetMinutes), ct).ConfigureAwait(false)));

        api.MapGet("/usage/turns", async (long start, long end, int offset, string? projectId, string? provider,
            bool errors, UsageService usage, CancellationToken ct) =>
        {
            if (offset < 0 || start > end)
            {
                return Results.BadRequest();
            }
            var query = Query(null, null, projectId, provider, null);
            return Results.Ok(await usage.GetPageAsync(start, end, offset, query.ProjectId, query.Provider, errors, ct).ConfigureAwait(false));
        });

        api.MapGet("/usage/export.csv", async (
            int? days,
            string? period,
            string? projectId,
            string? provider,
            int? tzOffsetMinutes,
            IUsageService usage,
            TimeProvider time,
            CancellationToken ct) =>
        {
            var csv = await usage.ExportCsvAsync(Query(days, period, projectId, provider, tzOffsetMinutes), ct).ConfigureAwait(false);
            // The byte order mark makes Excel read the file as UTF-8.
            return Results.File([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(csv)], "text/csv; charset=utf-8",
                $"kanbanshift-usage-{time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.csv");
        });

        api.MapGet("/sessions/{sessionId}/stats", async (string sessionId, IUsageService usage, CancellationToken ct) =>
            await usage.GetSessionStatsAsync(sessionId, ct).ConfigureAwait(false) is { } stats
                ? Results.Ok(stats)
                : NotFound("Session not found."));

        api.MapGet("/tickets/{ticketId}/stats", async (string ticketId, IUsageService usage, CancellationToken ct) =>
            await usage.GetTicketStatsAsync(ticketId, ct).ConfigureAwait(false) is { } stats
                ? Results.Ok(stats)
                : NotFound("Ticket not found."));
    }

    private static UsageQueryOptions Query(int? days, string? period, string? projectId, string? provider, int? tzOffsetMinutes)
    {
        ProviderKind? providerFilter = null;
        if (!string.IsNullOrWhiteSpace(provider)
            && !string.Equals(provider.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            && ProviderWireNames.TryParse(provider, out var parsedProvider))
        {
            providerFilter = parsedProvider;
        }

        return new UsageQueryOptions(days ?? UsageService.DefaultDays, period, projectId, providerFilter, tzOffsetMinutes ?? 0);
    }

    private static IResult NotFound(string message) => Results.Json(new
    {
        error = message,
        code = "not_found",
    }, statusCode: StatusCodes.Status404NotFound);
}
