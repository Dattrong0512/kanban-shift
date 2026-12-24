using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>
/// Runs Browser QA (D35): start the app in the ticket's workspace, open a locked browser, let a read-only agent test it, stop everything.
/// The run holds the workspace lease (D17), so nothing edits the code meanwhile. It never changes the workflow or the Done gate.
/// </summary>
internal sealed class BrowserQaService(
    QaStore store,
    QaRunRegistry runs,
    QaEvidence evidence,
    PlaywrightLocator locator,
    BrowserQaOptions options,
    ProcessLauncher launcher,
    IProjectsFacade projects,
    ITickets tickets,
    IWorkflow workflow,
    ISessions sessions,
    IWorkspaceLeases leases,
    IHookPolicy hookPolicy,
    IWorkspaces workspaces,
    LocalEndpoint endpoint,
    AppPaths paths,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<BrowserQaService> log) : IHostedService, IEventHandler
{
    /// <summary>Only a provider whose own tools can be reduced to reading files may run QA: the host must be the one that uses the browser.</summary>
    private static readonly IReadOnlyList<BrowserQaProviderDto> Providers =
    [
        new("Claude Code", true, null),
        new("Codex", false, "Codex can run commands in its own sandbox without asking KanbanShift, so it cannot be limited to the browser tools."),
        new("Gemini CLI", false, "KanbanShift has not confirmed that Gemini CLI can use the browser tools in its read-only mode."),
    ];

    private static readonly TimeSpan StatusPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TurnGrace = TimeSpan.FromSeconds(30);

    private string ScratchRoot => Path.Combine(paths.Runtime, "browser-qa");

    // ================================================================ setup

    public async Task<BrowserQaDto> GetAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new BrowserQaException("not_found", "Ticket not found.");
        var cli = locator.Find();
        return new BrowserQaDto(
            new BrowserQaSetupDto(cli is not null, cli?.Version, PlaywrightLocator.InstallCommand, locator.Browser(), Providers),
            await store.SettingsAsync(ticket.ProjectId, ct).ConfigureAwait(false),
            await store.LatestAsync(ticketId, ct).ConfigureAwait(false));
    }

    public async Task<BrowserQaSettingsDto> SaveSettingsAsync(string projectId, SaveBrowserQaSettingsRequest request, CancellationToken ct = default)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw new BrowserQaException("not_found", "Project not found.");
        var command = (request.StartCommand ?? "").Trim();
        if (command.Length is 0 or > 2000 || command.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw new BrowserQaException("invalid", "Enter the start command on one line.");
        }

        if (!QaAddress.TryParse(request.Url, out var url))
        {
            throw new BrowserQaException("invalid", "Enter an address on this computer, such as http://localhost:5173.");
        }

        if (IsOwnPort(url))
        {
            throw new BrowserQaException("own_port", "This is KanbanShift's own address. Enter the address of the app you want to test.");
        }

        var minutes = request.TimeLimitMinutes ?? BrowserQaOptions.DefaultTimeLimitMinutes;
        if (minutes is < BrowserQaOptions.MinTimeLimitMinutes or > BrowserQaOptions.MaxTimeLimitMinutes)
        {
            throw new BrowserQaException("invalid",
                $"The time limit must be between {BrowserQaOptions.MinTimeLimitMinutes} and {BrowserQaOptions.MaxTimeLimitMinutes} minutes.");
        }

        if (redactor.Redact(command) != command)
        {
            throw new BrowserQaException("invalid", "The start command contains a secret. Keep secrets in your app's own configuration.");
        }

        CheckCommand(command, project.RepoPath);
        if (!request.Approved)
        {
            throw new BrowserQaException("not_approved", "Confirm that KanbanShift may run this command.");
        }

        await store.SaveSettingsAsync(projectId, command, url.AbsoluteUri, minutes, ct).ConfigureAwait(false);
        return (await store.SettingsAsync(projectId, ct).ConfigureAwait(false))!;
    }

    private void CheckCommand(string command, string workspace)
    {
        if (!hookPolicy.CanRun(command, workspace))
        {
            throw new BrowserQaException("forbidden_command", "KanbanShift does not run this command. Commands that change Git history, read credentials or leave the project are blocked.");
        }
    }

    private bool IsOwnPort(Uri url) => url.Port == new Uri(endpoint.Origin).Port;

    // ================================================================ start and cancel

    public async Task<BrowserQaDto> StartAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new BrowserQaException("not_found", "Ticket not found.");
        if (runs.OfTicket(ticketId) is not null)
        {
            throw AlreadyRunning();
        }

        var settings = await store.SettingsAsync(ticket.ProjectId, ct).ConfigureAwait(false)
                       ?? throw new BrowserQaException("not_configured", "Set the start command and address of the app first.");
        var cli = locator.Find() ?? throw new BrowserQaException("cli_missing", $"The Playwright CLI is not installed. Run: {PlaywrightLocator.InstallCommand}");
        var channel = locator.Browser() ?? throw new BrowserQaException("browser_missing", "Install Microsoft Edge or Google Chrome.");
        var state = await workflow.GetAsync(ticketId, ct).ConfigureAwait(false);
        if (state?.WorkspacePath is not { } workspace || state.Column == Column.Backlog || !Directory.Exists(workspace))
        {
            throw new BrowserQaException("no_workspace", "This ticket has no workspace yet. Start the ticket first.");
        }

        var url = new Uri(settings.Url);
        if (IsOwnPort(url))
        {
            throw new BrowserQaException("own_port", "The app's address is KanbanShift's own address. Change it in the QA settings.");
        }

        CheckCommand(settings.StartCommand, workspace);
        var active = await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false);
        if (active.Any(s => s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval or SessionStatus.Idle))
        {
            throw new BrowserQaException("ticket_busy", "Another agent session is active on this ticket. Wait for it, or stop it first.");
        }

        var run = new ActiveQaRun(Ulid.NewUlid(time.GetUtcNow()), Ulid.NewUlid(time.GetUtcNow()), ticketId, ticket.ProjectId,
            [.. ticket.AcceptanceCriteria.Where(a => a.State != "removed")]);
        if (!runs.Add(run))
        {
            run.Dispose();
            throw AlreadyRunning();
        }

        var started = false;
        try
        {
            if (await leases.TryAcquireAsync(workspace, "verification", run.RunId, ticketId, ct).ConfigureAwait(false) is not null)
            {
                throw new BrowserQaException("workspace_busy", "The workspace is in use by a test run, an agent or a terminal. Wait until it is free.");
            }

            if (!await store.InsertRunAsync(run, state.Revision, url, ct).ConfigureAwait(false))
            {
                throw AlreadyRunning();
            }

            started = true;
        }
        finally
        {
            if (!started)
            {
                await leases.ReleaseAsync(run.RunId, CancellationToken.None).ConfigureAwait(false);
                runs.Remove(run);
                run.Dispose();
            }
        }

        var limit = options.TimeLimit ?? TimeSpan.FromMinutes(settings.TimeLimitMinutes);
        run.Work = Task.Run(() => RunAsync(run, ticket, settings.StartCommand, url, workspace, cli, channel, limit), CancellationToken.None);
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    public async Task<BrowserQaDto> CancelAsync(string ticketId, CancellationToken ct = default)
    {
        if (runs.OfTicket(ticketId) is { } run)
        {
            await run.StopAsync("cancelled").WaitAsync(ct).ConfigureAwait(false);
        }

        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    private static BrowserQaException AlreadyRunning() => new("qa_running", "QA is already running for this ticket.");

    // ================================================================ the run

    private sealed record Outcome(string Status, string? Code, string? Detail);

    private async Task RunAsync(ActiveQaRun run, TicketDetailDto ticket, string command, Uri url, string workspace, PlaywrightCommand cli, string channel,
        TimeSpan limit)
    {
        var folder = Path.Combine(ScratchRoot, run.RunId);
        QaApp? app = null;
        Outcome outcome;
        string? before = null;
        run.Stop.CancelAfter(limit);
        var ct = run.Stop.Token;
        try
        {
            before = await FingerprintAsync(workspace, ct).ConfigureAwait(false);
            if (await QaApp.AnswersAsync(url, ct).ConfigureAwait(false))
            {
                throw new BrowserQaException("port_in_use", $"A program already answers at {url}. Stop it, so that QA tests this ticket's code.");
            }

            app = await QaApp.StartAsync(launcher, command, workspace, ct).ConfigureAwait(false);
            await app.WaitUntilReadyAsync(url, options.AppStartTimeout, ct).ConfigureAwait(false);
            await store.SetPhaseAsync(run, "openingBrowser").ConfigureAwait(false);
            run.Browser = new PlaywrightBrowser(launcher, cli, channel, url, folder, run.RunId, options.CommandTimeout);
            await run.Browser.OpenAsync(ct).ConfigureAwait(false);
            await store.SetPhaseAsync(run, "testing").ConfigureAwait(false);
            await sessions.StartAsync(new StartSessionRequest(run.TicketId, ProviderKind.ClaudeCode, AgentMode.Review, QaBrief.Opening)
            {
                SessionId = run.SessionId,
                WorkspacePath = workspace,
                WorkflowStep = QaTools.BrowserQaStep,
                SystemPrompt = redactor.Redact(QaBrief.Build(ticket, run.Criteria, url, limit)),
                ApprovalMode = ApprovalMode.ReadOnly,
            }, ct).ConfigureAwait(false);
            outcome = await WaitForAgentAsync(run, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = run switch
            {
                { StopStatus: "cancelled" } => new Outcome("cancelled", "cancelled", "You cancelled this run."),
                { StopStatus: "interrupted" } => new Outcome("interrupted", "interrupted", "KanbanShift closed during the run."),
                _ => new Outcome("failed", "time_limit", $"The run reached its time limit of {limit.TotalMinutes:0.#} minutes."),
            };
        }
        catch (Exception ex) when (ex is BrowserQaException or SessionException)
        {
            var code = ex is BrowserQaException qa ? qa.Code : ((SessionException)ex).Code;
            outcome = new Outcome("failed", code, redactor.Redact(ex.Message));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogError(ex, "Browser QA run {Run} failed.", run.RunId);
            outcome = new Outcome("failed", "unexpected", "QA stopped because of an unexpected error. The log has the details.");
        }

        await CleanUpAsync(run, app, folder, workspace, before, outcome).ConfigureAwait(false);
    }

    /// <summary>Waits for the end of the agent's turn. Without qa_finish there is no result, so the run never counts as "no bugs".</summary>
    private async Task<Outcome> WaitForAgentAsync(ActiveQaRun run, CancellationToken ct)
    {
        while (true)
        {
            await Task.WhenAny(run.TurnEnded.Task, run.Finished.Task, Task.Delay(StatusPoll, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (run.Finished.Task.IsCompleted)
            {
                // Let the agent end its turn, so its usage is recorded. The result is already saved.
                await Task.WhenAny(run.TurnEnded.Task, Task.Delay(TurnGrace, ct)).ConfigureAwait(false);
                return new Outcome("completed", null, null);
            }

            var session = await sessions.GetAsync(run.SessionId, ct).ConfigureAwait(false);
            if (session is null || session.Status is SessionStatus.Failed or SessionStatus.Cancelled or SessionStatus.Completed or SessionStatus.Interrupted)
            {
                return new Outcome("failed", session?.StatusCode ?? "agent_stopped", session?.StatusDetail ?? "The agent stopped before it finished the test.");
            }

            if (run.TurnEnded.Task.IsCompleted)
            {
                return new Outcome("failed", "no_result", "The agent stopped before it reported a result. Bugs it reported are listed, but the test is not complete.");
            }
        }
    }

    /// <summary>Every step runs even when another one fails: no program, lease or running row may stay behind.</summary>
    private async Task CleanUpAsync(ActiveQaRun run, QaApp? app, string folder, string workspace, string? before, Outcome outcome)
    {
        // After this, a late tool call is refused instead of using a browser that is closing.
        run.Finished.TrySetResult();
        await TryAsync(run, "end the agent", () => EndSessionAsync(run, outcome.Status)).ConfigureAwait(false);
        await run.Gate.WaitAsync().ConfigureAwait(false);
        run.Gate.Release();
        if (run.Browser is { } browser)
        {
            if (!run.Discard)
            {
                await TryAsync(run, "save the console", async () =>
                {
                    var console = await browser.RunAsync(["--raw", "console", "warning"], CancellationToken.None).ConfigureAwait(false);
                    await evidence.SaveLogAsync(run, "console.txt", "Browser console", console.Ok ? console.Output : "").ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            await TryAsync(run, "close the browser", () => browser.DisposeAsync().AsTask()).ConfigureAwait(false);
        }

        if (app is not null)
        {
            await TryAsync(run, "stop the app", () => app.DisposeAsync().AsTask()).ConfigureAwait(false);
            if (!run.Discard)
            {
                await TryAsync(run, "save the app log", () => evidence.SaveLogAsync(run, "app-output.txt", "App output", app.Log)).ConfigureAwait(false);
            }
        }

        var changed = false;
        await TryAsync(run, "compare the workspace", async () =>
            changed = before is not null && await FingerprintAsync(workspace, CancellationToken.None).ConfigureAwait(false) != before).ConfigureAwait(false);
        await TryAsync(run, "remove temporary files", () =>
        {
            DeleteFolder(folder);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        await TryAsync(run, "release the workspace", () => leases.ReleaseAsync(run.RunId)).ConfigureAwait(false);
        await TryAsync(run, "save the result", () => store.FinishAsync(run, outcome.Status, outcome.Code, outcome.Detail, changed)).ConfigureAwait(false);
        runs.Remove(run);
        run.Stop.CancelAfter(Timeout.InfiniteTimeSpan);
        log.LogInformation("Browser QA run {Run} ended: {Status} {Code}, {Actions} actions, {Bugs} bugs.", run.RunId, outcome.Status, outcome.Code, run.Actions, run.Bugs);
    }

    private async Task EndSessionAsync(ActiveQaRun run, string status)
    {
        if (await sessions.GetAsync(run.SessionId).ConfigureAwait(false) is not null)
        {
            var end = status switch
            {
                "completed" => SessionStatus.Completed,
                "interrupted" => SessionStatus.Interrupted,
                _ => SessionStatus.Cancelled,
            };
            await sessions.EndAsync(run.SessionId, end, "browser_qa_" + status).ConfigureAwait(false);
        }
    }

    private async Task TryAsync(ActiveQaRun run, string step, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Browser QA run {Run} could not {Step}: {Error}", run.RunId, step, ex.GetType().Name);
        }
    }

    private async Task<string?> FingerprintAsync(string workspace, CancellationToken ct) =>
        (await workspaces.FingerprintAsync(workspace, ct).ConfigureAwait(false)).Tree;

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ================================================================ events and lifetime

    public bool CanHandle(string eventType) => eventType == SessionEventTypes.TurnCompleted;

    public Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Payload.ValueKind == JsonValueKind.Object
            && envelope.Payload.TryGetProperty("sessionId", out var id)
            && id.GetString() is { } sessionId)
        {
            runs.OfSession(sessionId)?.TurnEnded.TrySetResult();
        }

        return Task.CompletedTask;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await store.InterruptAllAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DeleteFolder(ScratchRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Old Browser QA files could not be removed: {Error}", ex.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(runs.All.Select(r => r.StopAsync("interrupted"))).WaitAsync(cancellationToken);
}
