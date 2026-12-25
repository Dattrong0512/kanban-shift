using System.Collections.Concurrent;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Tickets.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>
/// One application with one account, or as a guest. Every window has a browser of its own, so accounts never share a sign-in.
/// <paramref name="Url"/> is the only address its pages may open.
/// </summary>
internal sealed class QaWindow(string id, QaApplicationDto app, Uri url, QaAccountDto? account, string? password)
{
    public string Id { get; } = id;

    public QaApplicationDto App { get; } = app;

    public Uri Url { get; } = url;

    public QaAccountDto? Account { get; } = account;

    /// <summary>Goes to the browser's configuration only. Never put it in a prompt, a command line, a log or an answer to the agent.</summary>
    public string? Password { get; } = password;

    /// <summary>The name the browser uses for the password. It is random, so ordinary text never matches it.</summary>
    public string PasswordName { get; } = "PASSWORD_" + Guid.NewGuid().ToString("N");

    public string Label => $"{App.Name} · {Account?.Name ?? "Guest"}";

    /// <summary>Set when the agent first uses the window.</summary>
    public PlaywrightBrowser? Browser { get; set; }
}

/// <summary>A run in progress. The host creates it before its agent session, so a tool call always finds it.</summary>
internal sealed class ActiveQaRun(string runId, string sessionId, string ticketId, string projectId, IReadOnlyList<AcDto> criteria,
    IReadOnlyList<QaWindow> windows, string? instructions = null, ProviderKind provider = ProviderKind.ClaudeCode) : IDisposable
{
    public ProviderKind Provider { get; } = provider;

    public string RunId { get; } = runId;

    public string SessionId { get; } = sessionId;

    public string TicketId { get; } = ticketId;

    public string ProjectId { get; } = projectId;

    public IReadOnlyList<AcDto> Criteria { get; } = criteria;

    public IReadOnlyList<QaWindow> Windows { get; } = windows;

    /// <summary>What the user asked for in addition to the criteria.</summary>
    public string? Instructions { get; } = instructions;

    /// <summary>One browser command at a time: an agent may send several tool calls at once.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public CancellationTokenSource Stop { get; } = new();

    /// <summary>cancelled or interrupted, set before <see cref="Stop"/>; null means the time limit.</summary>
    public string? StopStatus { get; set; }

    /// <summary>The ticket or its project is gone: keep nothing.</summary>
    public bool Discard { get; set; }

    /// <summary>The window that the tools use. Null until the first browser is open.</summary>
    public QaWindow? Current { get; set; }

    /// <summary>Opens the window's browser when needed and makes it the current one. Set by the service. Call it only while holding <see cref="Gate"/>.</summary>
    public Func<QaWindow, CancellationToken, Task> SwitchAsync { get; set; } = (_, _) => throw new InvalidOperationException("The run has no browser yet.");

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

/// <summary>Ends the runs of removed tickets and projects, and deletes a removed project's applications with their secrets. Separate from the service, because the Projects facade needs its hooks first.</summary>
internal sealed class QaRemoval(QaRunRegistry runs, QaStore store, CredentialStore credentials) : ITicketRemovalHook, IProjectRemovalHook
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

        foreach (var stored in await store.ApplicationsAsync(projectId, ct).ConfigureAwait(false))
        {
            await store.DeleteApplicationAsync(stored.App.Id, ct).ConfigureAwait(false);
            QaApplications.DeleteSecrets(credentials, stored.SecretIds.Values);
        }
    }
}
