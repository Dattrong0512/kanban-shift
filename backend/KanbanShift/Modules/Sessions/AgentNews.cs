using System.Collections.Concurrent;
using System.Globalization;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Sessions;

public sealed record FeedAgentDto(ProviderKind Kind, string Name);

public sealed record FeedItemDto(string Id, long At, string TicketId, string TicketKey, FeedAgentDto? Agent, NewsKind Kind, string Text);

/// <param name="Next">Send it as <c>before</c> to read on. Null at the end.</param>
public sealed record FeedDto(IReadOnlyList<FeedItemDto> Items, string? Next);

public sealed record NeedDto(string Id, long Since, string TicketId, string TicketKey, NeedKind Kind, string Text);

public sealed record NeedsDto(IReadOnlyList<NeedDto> Items);

/// <summary>"Agents feed" and "Needs you" of a project. Nothing is stored twice: both are read from what the modules keep.</summary>
internal sealed class AgentNews(IEnumerable<INewsSource> sources, ITickets tickets, RealtimeBatcher realtime, TimeProvider time) : IEventHandler
{
    private const int MaxItems = 100;
    private readonly ConcurrentDictionary<string, string> _told = new(StringComparer.Ordinal);

    public async Task<FeedDto> FeedAsync(string projectId, string? before, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, MaxItems);
        var (at, id) = ReadCursor(before);
        var keys = await KeysAsync(projectId, ct).ConfigureAwait(false);
        var found = new List<NewsItem>();
        foreach (var source in sources)
        {
            // Items of the same millisecond as the cursor are read again, so ask for more than one page.
            found.AddRange(await source.NewsAsync(projectId, at, limit + MaxItems, ct).ConfigureAwait(false));
        }

        var page = found
            .Where(i => keys.ContainsKey(i.TicketId) && (i.At < at || (i.At == at && string.CompareOrdinal(i.Id, id) < 0)))
            .OrderByDescending(i => i.At).ThenByDescending(i => i.Id, StringComparer.Ordinal)
            .Take(limit + 1)
            .ToList();
        var items = page.Take(limit)
            .Select(i => new FeedItemDto(i.Id, i.At, i.TicketId, keys[i.TicketId], i.Agent is { } kind ? new FeedAgentDto(kind, i.AgentName ?? ConversationHandoff.ProviderName(kind)) : null, i.Kind, i.Text))
            .ToList();
        return new FeedDto(items, page.Count > limit ? $"{items[^1].At.ToString(CultureInfo.InvariantCulture)}-{items[^1].Id}" : null);
    }

    public async Task<NeedsDto> NeedsAsync(string projectId, CancellationToken ct)
    {
        var keys = await KeysAsync(projectId, ct).ConfigureAwait(false);
        var found = new List<NeedItem>();
        foreach (var source in sources)
        {
            found.AddRange(await source.NeedsAsync(projectId, ct).ConfigureAwait(false));
        }

        return new NeedsDto([.. found
            .Where(i => keys.ContainsKey(i.TicketId))
            .OrderBy(i => i.Since).ThenBy(i => i.Id, StringComparer.Ordinal)
            .Select(i => new NeedDto(i.Id, i.Since, i.TicketId, keys[i.TicketId], i.Kind, i.Text))]);
    }

    public bool CanHandle(string eventType) => eventType is SessionEventTypes.Changed or "WorkflowChanged" or "PullRequestChanged" or TicketEvents.Removed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.ProjectId is not { } projectId)
        {
            return;
        }

        var items = (await NeedsAsync(projectId, ct).ConfigureAwait(false)).Items;
        var now = string.Join('\n', items.Select(i => i.Id));
        if (_told.TryGetValue(projectId, out var told) ? told == now : items.Count == 0)
        {
            return;
        }

        _told[projectId] = now;
        realtime.Enqueue(EventEnvelope.Create("needsYouChanged", new
        {
            count = items.Count,
        }, projectId, at: time.GetUtcNow()));
    }

    private async Task<Dictionary<string, string>> KeysAsync(string projectId, CancellationToken ct) =>
        (await tickets.ListAsync(projectId, ct).ConfigureAwait(false)).ToDictionary(t => t.Id, t => t.IssueKey, StringComparer.Ordinal);

    private static (long At, string Id) ReadCursor(string? cursor)
    {
        var parts = cursor?.Split('-', 2);
        return parts is [var at, var id] && long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? (ms, id) : (long.MaxValue, "");
    }
}

internal static class AgentNewsEndpoints
{
    public static void MapAgentNews(this IEndpointRouteBuilder api)
    {
        var agents = api.MapGroup("/projects/{projectId}/agents");
        agents.MapGet("/feed", async (string projectId, string? before, int? limit, AgentNews news, CancellationToken ct) =>
            Results.Ok(await news.FeedAsync(projectId, before, limit ?? 50, ct).ConfigureAwait(false)));
        agents.MapGet("/needs-you", async (string projectId, AgentNews news, CancellationToken ct) =>
            Results.Ok(await news.NeedsAsync(projectId, ct).ConfigureAwait(false)));
    }
}
