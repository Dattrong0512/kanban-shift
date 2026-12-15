using System.Threading.Channels;
using KanbanShift.Infrastructure.Events;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;

namespace KanbanShift.Infrastructure.Realtime;

/// <summary>SignalR hub /hubs/app (plan §12.1). Authentication + Origin are enforced by LocalSecurityMiddleware.</summary>
public sealed class AppHub : Hub
{
    public const string GlobalGroup = "global";
    public static string ProjectGroup(string id) => "project:" + id;
    public static string TicketGroup(string id) => "ticket:" + id;

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, GlobalGroup).ConfigureAwait(false);
        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    public Task SubscribeProject(string projectId) => Groups.AddToGroupAsync(Context.ConnectionId, ProjectGroup(Validate(projectId)));
    public Task UnsubscribeProject(string projectId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, ProjectGroup(Validate(projectId)));
    public Task SubscribeTicket(string ticketId) => Groups.AddToGroupAsync(Context.ConnectionId, TicketGroup(Validate(ticketId)));
    public Task UnsubscribeTicket(string ticketId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, TicketGroup(Validate(ticketId)));

    private static string Validate(string id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(char.IsAsciiLetterOrDigit) ? id : throw new HubException("invalid id");
}

/// <summary>Batches envelopes per group and flushes every 50 ms as one `events(envelope[])` message (D18).</summary>
public sealed class RealtimeBatcher(IHubContext<AppHub> hub) : BackgroundService
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(50);
    private readonly Channel<(string Group, EventEnvelope Envelope)> _queue =
        Channel.CreateBounded<(string, EventEnvelope)>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });

    public void Enqueue(EventEnvelope e)
    {
        if (e.TicketId is not null)
        {
            _queue.Writer.TryWrite((AppHub.TicketGroup(e.TicketId), e));
        }

        if (e.ProjectId is not null)
        {
            _queue.Writer.TryWrite((AppHub.ProjectGroup(e.ProjectId), e));
        }

        if (e.TicketId is null && e.ProjectId is null)
        {
            _queue.Writer.TryWrite((AppHub.GlobalGroup, e));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new Dictionary<string, List<EventEnvelope>>(StringComparer.Ordinal);
        while (await _queue.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
        {
            await Task.Delay(FlushInterval, stoppingToken).ConfigureAwait(false);
            while (_queue.Reader.TryRead(out var item))
            {
                if (!batch.TryGetValue(item.Group, out var list))
                {
                    batch[item.Group] = list = [];
                }

                list.Add(item.Envelope);
            }
            foreach (var (group, list) in batch)
            {
                await hub.Clients.Group(group).SendAsync("events", list, stoppingToken).ConfigureAwait(false);
            }

            batch.Clear();
        }
    }
}

/// <summary>Forwards every committed outbox event to the realtime batcher.</summary>
public sealed class RealtimeEventForwarder(RealtimeBatcher batcher) : IEventHandler
{
    public bool CanHandle(string eventType) => true;

    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        batcher.Enqueue(envelope);
        return Task.CompletedTask;
    }
}
