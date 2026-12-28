using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.FormalVerification.Contracts;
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
/// Runs Browser QA (D36): start the chosen apps in the ticket's workspace, let a read-only agent test them in locked browsers, stop everything.
/// The run holds the workspace lease (D17), so nothing edits the code meanwhile. It never changes the workflow or the Done gate.
/// </summary>
internal sealed class BrowserQaService(
    QaStore store,
    QaRunRegistry runs,
    QaEvidence evidence,
    QaApplications applications,
    PlaywrightLocator locator,
    QaBrowserInstaller browsers,
    PlaywrightInstaller installer,
    BrowserQaOptions options,
    ProcessLauncher launcher,
    IProjectsFacade projects,
    ITickets tickets,
    IWorkflow workflow,
    ISessions sessions,
    IHelperAgents helpers,
    IFormalVerification formal,
    IWorkspaceLeases leases,
    IWorkspaces workspaces,
    AppPaths paths,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<BrowserQaService> log) : IHostedService, IEventHandler
{
    private static readonly TimeSpan StatusPoll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TurnGrace = TimeSpan.FromSeconds(30);

    private const int MaxInstructions = 4000;

    private string ScratchRoot => Path.Combine(paths.Runtime, "browser-qa");

    // ================================================================ setup

    public async Task<BrowserQaSetupDto> SetupAsync(CancellationToken ct = default)
    {
        var cli = locator.Find();
        var agents = await helpers.ListAsync(ct).ConfigureAwait(false);
        return new BrowserQaSetupDto(cli is not null, cli?.Version, PlaywrightLocator.Package, locator.Npm() is not null, locator.Browser(),
            [.. agents.Select(a => new BrowserQaProviderDto(a.Kind, a.Name, a.Available, a.Reason))]);
    }

    /// <summary>Installs the Playwright CLI when it is missing.</summary>
    public async Task<BrowserQaSetupDto> InstallAsync(CancellationToken ct = default)
    {
        await installer.EnsureAsync(ct).ConfigureAwait(false);
        return await SetupAsync(ct).ConfigureAwait(false);
    }

    public async Task<QaProjectDto> GetProjectAsync(string projectId, CancellationToken ct = default) =>
        await projects.GetAsync(projectId, ct).ConfigureAwait(false) is null
            ? throw new BrowserQaException("not_found", "Project not found.")
            : new QaProjectDto(await SetupAsync(ct).ConfigureAwait(false), await applications.ListAsync(projectId, ct).ConfigureAwait(false));

    public async Task<BrowserQaDto> GetAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new BrowserQaException("not_found", "Ticket not found.");
        return new BrowserQaDto(await SetupAsync(ct).ConfigureAwait(false), await applications.ListAsync(ticket.ProjectId, ct).ConfigureAwait(false),
            await store.LatestAsync(ticketId, ct).ConfigureAwait(false));
    }

    // ================================================================ start and cancel

    public async Task<BrowserQaDto> StartAsync(string ticketId, StartBrowserQaRequest request, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw new BrowserQaException("not_found", "Ticket not found.");
        if (runs.OfTicket(ticketId) is not null)
        {
            throw AlreadyRunning();
        }

        if (locator.Find() is null && locator.Npm() is null)
        {
            throw PlaywrightInstaller.NodeMissing();
        }

        var state = await workflow.GetAsync(ticketId, ct).ConfigureAwait(false);
        if (state?.WorkspacePath is not { } workspace || state.Column == Column.Backlog || !Directory.Exists(workspace))
        {
            throw new BrowserQaException("no_workspace", "This ticket has no workspace yet. Start the ticket first.");
        }

        var instructions = CheckInstructions(request.Instructions);
        var plan = await PlanAsync(ticket.ProjectId, request.Applications ?? [], workspace, ct).ConfigureAwait(false);
        var active = await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false);
        if (active.Any(s => s.Status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.AwaitingApproval or SessionStatus.Idle))
        {
            throw new BrowserQaException("ticket_busy", "Another agent session is active on this ticket. Wait for it, or stop it first.");
        }

        var provider = await ChooseAgentAsync(request.Provider, state, ct).ConfigureAwait(false);
        var run = new ActiveQaRun(Ulid.NewUlid(time.GetUtcNow()), Ulid.NewUlid(time.GetUtcNow()), ticketId, ticket.ProjectId,
            [.. ticket.AcceptanceCriteria.Where(a => a.State != "removed")], plan.Windows, instructions, provider);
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

            if (!await store.InsertRunAsync(run, state.Revision, ct).ConfigureAwait(false))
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

        run.Work = Task.Run(() => RunAsync(run, ticket, plan, workspace), CancellationToken.None);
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

    /// <summary>All agents work the same way here: read-only, and only the host's tools reach the browser.</summary>
    private async Task<ProviderKind> ChooseAgentAsync(ProviderKind? wanted, WorkflowDto state, CancellationToken ct)
    {
        try
        {
            var chosen = await helpers.ChooseAsync([wanted, state.ReviewProvider, state.CodeProvider], ct).ConfigureAwait(false);
            if (wanted is { } kind && chosen != kind)
            {
                var agent = (await helpers.ListAsync(ct).ConfigureAwait(false)).First(a => a.Kind == kind);
                throw new BrowserQaException("agent_unavailable", $"{agent.Name} cannot run now. {agent.Reason}");
            }

            return chosen;
        }
        catch (AgentQuestionException ex)
        {
            throw new BrowserQaException("agent_unavailable", ex.Message);
        }
    }

    private static BrowserQaException AlreadyRunning() => new("qa_running", "QA is already running for this ticket.");

    // ================================================================ what a run covers

    /// <summary>One start command. Applications with the same command, folder, port and parameters share it.</summary>
    private sealed record Server(string Name, string Command, string Directory, Uri Url, IReadOnlyDictionary<string, string> Environment);

    private sealed record RunPlan(IReadOnlyList<QaWindow> Windows, IReadOnlyList<Server> Servers, IReadOnlyList<string> Secrets, TimeSpan Limit);

    private string? CheckInstructions(string? text)
    {
        var instructions = (text ?? "").Trim();
        return instructions.Length <= MaxInstructions
            ? instructions.Length == 0 ? null : redactor.Redact(instructions)
            : throw new BrowserQaException("invalid", $"The instructions can have at most {MaxInstructions} characters.");
    }

    private async Task<RunPlan> PlanAsync(string projectId, IReadOnlyList<QaSelection> selections, string workspace, CancellationToken ct)
    {
        var known = (await store.ApplicationsAsync(projectId, ct).ConfigureAwait(false)).ToDictionary(a => a.App.Id, StringComparer.Ordinal);
        if (known.Count == 0)
        {
            throw new BrowserQaException("not_configured", "Add an application in the project settings under Browser QA first.");
        }

        var windows = new List<QaWindow>();
        var servers = new List<Server>();
        var secrets = new List<string>();
        var minutes = 0;
        foreach (var selection in selections.DistinctBy(s => s.Id))
        {
            var stored = known.GetValueOrDefault(selection.Id) ?? throw new BrowserQaException("not_found", "This application was removed. Choose again.");
            var app = stored.App;
            var url = applications.CheckUrl(app.Url);
            var directory = QaApplications.ResolveDirectory(app, workspace);
            applications.CheckCommand(app.StartCommand, directory);
            var values = applications.ReadSecrets(stored);
            var before = windows.Count;
            foreach (var accountId in (selection.AccountIds ?? []).Distinct(StringComparer.Ordinal))
            {
                var account = app.Accounts.FirstOrDefault(a => a.Id == accountId)
                              ?? throw new BrowserQaException("not_found", "This account was removed. Choose again.");
                windows.Add(new QaWindow($"W{windows.Count + 1}", app, url, account, values.GetValueOrDefault(account.Id)));
            }

            if (selection.Guest)
            {
                windows.Add(new QaWindow($"W{windows.Count + 1}", app, url, null, null));
            }

            if (windows.Count == before)
            {
                throw new BrowserQaException("nothing_selected", $"Choose an account or Guest for {app.Name}.");
            }

            AddServer(servers, new Server(app.Name, app.StartCommand, directory, url, QaApplications.EnvironmentOf(app, values)));
            secrets.AddRange(values.Values);
            minutes += app.TimeLimitMinutes;
        }

        if (windows.Count == 0)
        {
            throw new BrowserQaException("nothing_selected", "Choose at least one application.");
        }

        if (windows.Count > options.MaxWindows)
        {
            throw new BrowserQaException("too_many", $"One run can cover at most {options.MaxWindows} combinations.");
        }

        return new RunPlan(windows, servers, secrets, options.TimeLimit ?? TimeSpan.FromMinutes(minutes));
    }

    private static void AddServer(List<Server> servers, Server server)
    {
        if (servers.FirstOrDefault(s => s.Url.Port == server.Url.Port) is not { } other)
        {
            servers.Add(server);
            return;
        }

        var same = other.Command == server.Command
                   && other.Directory == server.Directory
                   && other.Environment.Count == server.Environment.Count
                   && other.Environment.All(p => server.Environment.TryGetValue(p.Key, out var value) && value == p.Value);
        if (!same)
        {
            throw new BrowserQaException("same_port", $"{other.Name} and {server.Name} use the same port. Give each one its own.");
        }
    }

    // ================================================================ the run

    private sealed record Outcome(string Status, string? Code, string? Detail);

    private async Task RunAsync(ActiveQaRun run, TicketDetailDto ticket, RunPlan plan, string workspace)
    {
        var folder = Path.Combine(ScratchRoot, run.RunId);
        var apps = new List<(Server Server, QaApp App)>();
        var limit = plan.Limit;
        Outcome outcome;
        string? before = null;
        run.Stop.CancelAfter(limit);
        var ct = run.Stop.Token;
        try
        {
            redactor.RegisterScope(Scope(run), [.. plan.Secrets]);
            before = await FingerprintAsync(workspace, ct).ConfigureAwait(false);
            var (cli, channel) = await InstalledAsync(run, ct).ConfigureAwait(false);
            await StartAppsAsync(plan.Servers, apps, ct).ConfigureAwait(false);
            await store.SetPhaseAsync(run, "openingBrowser").ConfigureAwait(false);
            run.SwitchAsync = (window, token) => SwitchAsync(run, window, cli, channel, folder, token);
            await run.SwitchAsync(run.Windows[0], ct).ConfigureAwait(false);
            var cases = await formal.CounterexamplesAsync(run.TicketId, ct).ConfigureAwait(false);
            await store.SetPhaseAsync(run, "testing").ConfigureAwait(false);
            await sessions.StartAsync(new StartSessionRequest(run.TicketId, run.Provider, AgentMode.Review, QaBrief.Opening)
            {
                SessionId = run.SessionId,
                WorkspacePath = workspace,
                WorkflowStep = QaTools.BrowserQaStep,
                SystemPrompt = redactor.Redact(QaBrief.Build(ticket, run, cases, limit)),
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

        await CleanUpAsync(run, apps, folder, workspace, before, outcome).ConfigureAwait(false);
    }

    private static string Scope(ActiveQaRun run) => "qa:" + run.RunId;

    /// <summary>The installer brings the CLI. What is still missing, such as a browser on a new Mac, the first run downloads.</summary>
    private async Task<(PlaywrightCommand Cli, string Channel)> InstalledAsync(ActiveQaRun run, CancellationToken ct)
    {
        if (locator.Find() is { } found && locator.Browser() is { } browser)
        {
            return (found, browser);
        }

        await store.SetPhaseAsync(run, "installing").ConfigureAwait(false);
        var installed = (await installer.EnsureAsync(ct).ConfigureAwait(false), await browsers.EnsureAsync(ct).ConfigureAwait(false));
        await store.SetPhaseAsync(run, "startingApp").ConfigureAwait(false);
        return installed;
    }

    /// <summary>Adds every app to <paramref name="apps"/> as soon as it runs, so the clean-up stops it when a later one fails.</summary>
    private async Task StartAppsAsync(IReadOnlyList<Server> servers, List<(Server Server, QaApp App)> apps, CancellationToken ct)
    {
        foreach (var server in servers)
        {
            if (await QaApp.AnswersAsync(server.Url, ct).ConfigureAwait(false))
            {
                throw new BrowserQaException("port_in_use", $"A program already answers at {server.Url}. Stop it, so that QA tests this ticket's code.");
            }
        }

        foreach (var server in servers)
        {
            apps.Add((server, await QaApp.StartAsync(launcher, server.Command, server.Directory, server.Environment, ct).ConfigureAwait(false)));
        }

        await Task.WhenAll(apps.Select(a => a.App.WaitUntilReadyAsync(a.Server.Url, options.AppStartTimeout, ct))).ConfigureAwait(false);
    }

    /// <summary>A browser that could not be opened or is not locked never becomes the current one.</summary>
    private async Task SwitchAsync(ActiveQaRun run, QaWindow window, PlaywrightCommand cli, string channel, string folder, CancellationToken ct)
    {
        if (window.Browser is null)
        {
            IReadOnlyDictionary<string, string> secrets = window.Password is { } password
                ? new Dictionary<string, string>
                {
                    [window.PasswordName] = password,
                }
                : new Dictionary<string, string>();
            window.Browser = new PlaywrightBrowser(launcher, cli, channel, locator.BrowserEnvironment, window.Url, applications.AllowedAddresses(window.App), secrets,
                Path.Combine(folder, window.Id), $"ks-{run.RunId[^12..]}-{window.Id}".ToLowerInvariant(), options.CommandTimeout);
            try
            {
                await window.Browser.OpenAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // A problem while closing must not hide why the browser could not be used.
                var failed = window.Browser;
                window.Browser = null;
                await TryAsync(run, "close the browser", () => failed.DisposeAsync().AsTask()).ConfigureAwait(false);
                throw;
            }
        }

        run.Current = window;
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
    private async Task CleanUpAsync(ActiveQaRun run, List<(Server Server, QaApp App)> apps, string folder, string workspace, string? before, Outcome outcome)
    {
        // After this, a late tool call is refused instead of using a browser that is closing.
        run.Finished.TrySetResult();
        await TryAsync(run, "end the agent", () => EndSessionAsync(run, outcome.Status)).ConfigureAwait(false);
        await run.Gate.WaitAsync().ConfigureAwait(false);
        run.Gate.Release();
        foreach (var window in run.Windows.Where(w => w.Browser is not null))
        {
            var browser = window.Browser!;
            if (!run.Discard)
            {
                await TryAsync(run, "save the console", async () =>
                {
                    var console = await browser.RunAsync(["--raw", "console", "warning"], CancellationToken.None).ConfigureAwait(false);
                    await evidence.SaveLogAsync(run, run.Windows.Count == 1 ? "console.txt" : $"console-{window.Id}.txt",
                        run.Windows.Count == 1 ? "Browser console" : "Browser console · " + window.Label, console.Ok ? console.Output : "").ConfigureAwait(false);
                }).ConfigureAwait(false);
            }

            await TryAsync(run, "close the browser", () => browser.DisposeAsync().AsTask()).ConfigureAwait(false);
        }

        foreach (var ((server, app), index) in apps.Select((a, i) => (a, i)))
        {
            await TryAsync(run, "stop the app", () => app.DisposeAsync().AsTask()).ConfigureAwait(false);
            if (!run.Discard)
            {
                await TryAsync(run, "save the app log", () => evidence.SaveLogAsync(run, apps.Count == 1 ? "app-output.txt" : $"app-output-{index + 1}.txt",
                    apps.Count == 1 ? "App output" : "App output · " + server.Name, app.Log)).ConfigureAwait(false);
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
        redactor.UnregisterScope(Scope(run));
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
