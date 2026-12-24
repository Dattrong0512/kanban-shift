using System.Collections.Concurrent;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>A run in progress. The host creates it before its agent session, so a tool call always finds it.</summary>
internal sealed class ActiveQaRun(string runId, string sessionId, string ticketId, string projectId, IReadOnlyList<AcDto> criteria) : IDisposable
{
    public string RunId { get; } = runId;

    public string SessionId { get; } = sessionId;

    public string TicketId { get; } = ticketId;

    public string ProjectId { get; } = projectId;

    public IReadOnlyList<AcDto> Criteria { get; } = criteria;

    /// <summary>One browser command at a time: an agent may send several tool calls at once.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public CancellationTokenSource Stop { get; } = new();

    /// <summary>cancelled or interrupted, set before <see cref="Stop"/>; null means the time limit.</summary>
    public string? StopStatus { get; set; }

    /// <summary>The ticket or its project is gone: keep nothing.</summary>
    public bool Discard { get; set; }

    public PlaywrightBrowser? Browser { get; set; }

    public int Actions { get; set; }

    public int Screenshots { get; set; }

    public int Bugs { get; set; }

    /// <summary>Set by qa_finish. No tool works after it.</summary>
    public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The agent ended its turn.</summary>
    public TaskCompletionSource TurnEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Work { get; set; } = Task.CompletedTask;

    /// <summary>Ends the run and waits until its programs are gone.</summary>
    public async Task StopAsync(string status)
    {
        StopStatus ??= status;
        try
        {
            await Stop.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // It never started.
        }

        await Work.ConfigureAwait(false);
    }

    public void Dispose()
    {
        Gate.Dispose();
        Stop.Dispose();
    }
}

/// <summary>The runs in progress. Separate from the service, because the MCP proxy needs it and Sessions needs the MCP proxy.</summary>
internal sealed class QaRunRegistry
{
    private readonly ConcurrentDictionary<string, ActiveQaRun> _byTicket = new(StringComparer.Ordinal);

    public IReadOnlyCollection<ActiveQaRun> All => [.. _byTicket.Values];

    public bool Add(ActiveQaRun run) => _byTicket.TryAdd(run.TicketId, run);

    public void Remove(ActiveQaRun run) => _byTicket.TryRemove(new KeyValuePair<string, ActiveQaRun>(run.TicketId, run));

    public ActiveQaRun? OfTicket(string ticketId) => _byTicket.GetValueOrDefault(ticketId);

    public ActiveQaRun? OfSession(string sessionId) => _byTicket.Values.FirstOrDefault(r => r.SessionId == sessionId);
}

/// <summary>Ends the runs of removed tickets and projects. Separate from the service, because the Projects facade needs its hooks first.</summary>
internal sealed class QaRemoval(QaRunRegistry runs) : ITicketRemovalHook, IProjectRemovalHook
{
    public async Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default)
    {
        if (runs.OfTicket(ticketId) is { } run)
        {
            run.Discard = true;
            await run.StopAsync("cancelled").ConfigureAwait(false);
        }
    }

    public async Task OnProjectRemovedAsync(string projectId, CancellationToken ct = default)
    {
        foreach (var run in runs.All.Where(r => r.ProjectId == projectId))
        {
            await OnTicketRemovedAsync(run.TicketId, ct).ConfigureAwait(false);
        }
    }
}
