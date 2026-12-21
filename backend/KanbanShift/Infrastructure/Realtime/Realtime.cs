using System.Threading.Channels;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Security;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;

namespace KanbanShift.Infrastructure.Realtime;

/// <summary>Tracks active SignalR hub connections per browser session hash so logout can abort them immediately (D12).</summary>
public sealed class SessionConnections
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HashSet<HubCallerContext>> _bySession = new(StringComparer.Ordinal);

    public void Register(string sessionHash, HubCallerContext context)
    {
        lock (_lock)
        {
            if (!_bySession.TryGetValue(sessionHash, out var set))
            {
                _bySession[sessionHash] = set = [];
            }

            set.Add(context);
        }
    }

    public void Unregister(string sessionHash, HubCallerContext context)
    {
        lock (_lock)
        {
            if (_bySession.TryGetValue(sessionHash, out var set))
            {
                set.Remove(context);
                if (set.Count == 0)
                {
                    _bySession.Remove(sessionHash);
                }
            }
        }
    }

    public int AbortSession(string sessionHash)
    {
        List<HubCallerContext>? targets = null;
        lock (_lock)
        {
            if (_bySession.Remove(sessionHash, out var set))
            {
                targets = [.. set];
            }
        }

        if (targets is null)
        {
            return 0;
        }

        foreach (var context in targets)
        {
            try
            {
                context.Abort();
            }
            catch (ObjectDisposedException)
            {
                // Already closed.
            }
        }

        return targets.Count;
    }
}

/// <summary>Bridge implemented by the Terminals module so AppHub forwards terminal input/resize without depending on Modules (D21).</summary>
public interface ITerminalHubHandler
{
    Task SendInputAsync(string terminalId, string data, CancellationToken ct = default);

    Task ResizeAsync(string terminalId, int cols, int rows, CancellationToken ct = default);
}

/// <summary>SignalR hub /hubs/app. Authentication + Origin are enforced by LocalSecurityMiddleware and re-checked per session.</summary>
public sealed class AppHub(SessionStore sessions, SessionConnections connections, IEnumerable<ITerminalHubHandler> terminalHandlers) : Hub
{
    public const string GlobalGroup = "global";
    private const string SessionHashKey = "ks:sessionHash";

    public static string ProjectGroup(string id) => "project:" + id;
    public static string TicketGroup(string id) => "ticket:" + id;
    public static string TerminalGroup(string id) => "terminal:" + id;

    public override async Task OnConnectedAsync()
    {
        var session = Context.GetHttpContext()?.Items[typeof(BrowserSession)] as BrowserSession;
        if (session is null || !sessions.ContainsHash(session.Hash))
        {
            Context.Abort();
            return;
        }

        Context.Items[SessionHashKey] = session.Hash;
        connections.Register(session.Hash, Context);
        if (!sessions.ContainsHash(session.Hash))
        {
            connections.Unregister(session.Hash, Context);
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, GlobalGroup).ConfigureAwait(false);
        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.TryGetValue(SessionHashKey, out var value) && value is string hash)
        {
            connections.Unregister(hash, Context);
        }

        return base.OnDisconnectedAsync(exception);
    }

    public Task SubscribeProject(string projectId)
    {
        RequireActiveSession();
        return Groups.AddToGroupAsync(Context.ConnectionId, ProjectGroup(Validate(projectId)));
    }

    public Task UnsubscribeProject(string projectId)
    {
        RequireActiveSession();
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, ProjectGroup(Validate(projectId)));
    }

    public Task SubscribeTicket(string ticketId)
    {
        RequireActiveSession();
        return Groups.AddToGroupAsync(Context.ConnectionId, TicketGroup(Validate(ticketId)));
    }

    public Task UnsubscribeTicket(string ticketId)
    {
        RequireActiveSession();
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, TicketGroup(Validate(ticketId)));
    }

    public Task SubscribeTerminal(string terminalId)
    {
        RequireActiveSession();
        return Groups.AddToGroupAsync(Context.ConnectionId, TerminalGroup(Validate(terminalId)));
    }

    public Task UnsubscribeTerminal(string terminalId)
    {
        RequireActiveSession();
        return Groups.RemoveFromGroupAsync(Context.ConnectionId, TerminalGroup(Validate(terminalId)));
    }

    public Task SendTerminalInput(string terminalId, string data)
    {
        RequireActiveSession();
        var id = Validate(terminalId);
        if (string.IsNullOrEmpty(data))
        {
            return Task.CompletedTask;
        }

        if (data.Length > 64 * 1024)
        {
            throw new HubException("input too large");
        }

        var handler = terminalHandlers.FirstOrDefault() ?? throw new HubException("terminals unavailable");
        return handler.SendInputAsync(id, data, Context.ConnectionAborted);
    }

    public Task ResizeTerminal(string terminalId, int cols, int rows)
    {
        RequireActiveSession();
        var id = Validate(terminalId);
        var handler = terminalHandlers.FirstOrDefault() ?? throw new HubException("terminals unavailable");
        return handler.ResizeAsync(id, cols, rows, Context.ConnectionAborted);
    }

    private void RequireActiveSession()
    {
        var hash = Context.Items.TryGetValue(SessionHashKey, out var value) ? value as string : null;
        if (!sessions.ContainsHash(hash))
        {
            throw new HubException("unauthorized");
        }
    }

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

    /// <summary>Delivers an envelope strictly to its ticket SignalR group (<c>ticket:{ticketId}</c>) without broadcasting to the project group.</summary>
    public void EnqueueTicketOnly(EventEnvelope e)
    {
        if (e.TicketId is not null)
        {
            _queue.Writer.TryWrite((AppHub.TicketGroup(e.TicketId), e));
            return;
        }

        Enqueue(e);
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
