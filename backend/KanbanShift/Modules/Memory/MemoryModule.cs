using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace KanbanShift.Modules.Memory;

public sealed class MemoryModule : IAppModule
{
    internal static bool CheckVectorExtension(Infrastructure.AppPaths paths)
    {
        try
        {
            using var c = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:;Pooling=False");
            c.Open();
            MemoryVectors.LoadExtension(c, Path.Combine(paths.Extensions, "sqlite-vec-0.1.9"));
            using var command = c.CreateCommand();
            command.CommandText = "SELECT vec_version()";
            return command.ExecuteScalar() is string version && version.Contains("0.1.9", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            Microsoft.Data.Sqlite.SqliteException or DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            return false;
        }
    }

    public void ConfigureServices(IServiceCollection services)
    {
        services.TryAddSingleton(new ConversationIndexerOptions());
        services.AddSingleton<MemoryVectors>();
        services.AddSingleton<ConversationStore>();
        services.AddSingleton<IProjectRemovalHook>(sp => sp.GetRequiredService<ConversationStore>());
        services.AddSingleton<MemoryStore>();
        services.AddSingleton<IMemory>(sp => sp.GetRequiredService<MemoryStore>());
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<MemoryStore>());
        services.AddSingleton<ConversationIndexer>();
        services.AddSingleton<IEventHandler>(sp => sp.GetRequiredService<ConversationIndexer>());
        services.AddHostedService(sp => sp.GetRequiredService<ConversationIndexer>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/projects/{projectId}/memory");
        group.MapGet("/embeddings", (string projectId, MemoryVectors vectors, CancellationToken ct) => vectors.ProfileAsync(projectId, ct));
        group.MapPut("/embeddings", async (string projectId, VectorRequest request, IProjectsFacade projects, MemoryVectors vectors, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            try
            {
                await vectors.ConfigureAsync(projectId, request, ct).ConfigureAwait(false);
                return Results.Ok(await vectors.ProfileAsync(projectId, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or ArgumentException)
            {
                return Results.Json(new { error = "Embedding setup failed. Check the endpoint, disk space and download integrity." }, statusCode: 400);
            }
        });
        group.MapGet("/conversation-indexing", async (string projectId, IProjectsFacade projects, ConversationStore conversations, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(await conversations.GetIndexingStatusAsync(projectId, ct).ConfigureAwait(false));
        });
        group.MapPut("/conversation-indexing", async (
            string projectId,
            ConversationIndexingRequest request,
            IProjectsFacade projects,
            ConversationStore conversations,
            CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(await conversations.SetIndexingEnabledAsync(projectId, request.Enabled, ct).ConfigureAwait(false));
        });
        group.MapGet("/{id}/related", async (string projectId, string id, int revision, MemoryStore store, CancellationToken ct) =>
            Results.Ok(await store.RelatedAsync(projectId, id, revision, ct).ConfigureAwait(false)));
        group.MapGet("", async (
            string projectId,
            string? q,
            string? state,
            string? kind,
            string? step,
            int? limit,
            int? offset,
            MemoryStore store,
            CancellationToken ct) =>
            Results.Ok(await store.ListPageAsync(
                projectId,
                new MemoryListQuery(q, state, kind, step, limit ?? 50, offset ?? 0),
                ct).ConfigureAwait(false)));
        group.MapPost("", async (string projectId, MemoryChange change, MemoryStore store, IProjectsFacade projects, CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            return await store.ChangeAsync(projectId, change, ct).ConfigureAwait(false)
                ? Results.NoContent()
                : Results.Json(new { error = "Check the text, duplicate entries or stale revision and try again." }, statusCode: 409);
        });

        var conv = api.MapGroup("/projects/{projectId}/conversations");
        conv.MapGet("", async (
            string projectId,
            string? q,
            string? provider,
            string? step,
            int? days,
            int? limit,
            int? offset,
            IProjectsFacade projects,
            ConversationStore conversations,
            CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            var result = await conversations.SearchAsync(
                projectId,
                new ConversationSearchQuery(q, provider, step, days, limit ?? 20, offset ?? 0),
                ct).ConfigureAwait(false);
            return Results.Ok(result);
        });
        conv.MapGet("/{conversationId}", async (
            string projectId,
            string conversationId,
            IProjectsFacade projects,
            ConversationStore conversations,
            CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            var detail = await conversations.GetDetailAsync(projectId, conversationId, ct).ConfigureAwait(false);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });
        conv.MapDelete("", async (
            string projectId,
            IProjectsFacade projects,
            ConversationStore conversations,
            CancellationToken ct) =>
        {
            if (await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }

            await conversations.ClearProjectAsync(projectId, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
    }
}

internal sealed record ConversationIndexingRequest(bool Enabled);

internal sealed record MemoryChange(
    string Action,
    string? Id,
    int Revision,
    string? Body,
    string? TargetId,
    int? TargetRevision = null,
    string? TicketId = null,
    string? WorkflowStep = null,
    string? Evidence = null,
    string? Kind = null);

internal sealed class MemoryItem
{
    public string Id { get; init; } = "";
    public string Body { get; init; } = "";
    public string Kind { get; init; } = "";
    public string State { get; init; } = "";
    public long Revision { get; init; }
    public long UpdatedAt { get; init; }
    public string Sources { get; init; } = "[]";
    public string? TicketId { get; set; }
    public string? TicketKey { get; set; }
    public string? TicketTitle { get; set; }
    public string? WorkflowStep { get; set; }
    public int FileCount { get; set; }
    public int RecallCount { get; set; }
    public string? LastRecalledTicketId { get; set; }
    public string? LastRecalledTicketKey { get; set; }
    public long? LastRecalledAt { get; set; }
}
