using System.Collections.Concurrent;
using System.Text.Json;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.FormalVerification.Contracts;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.FormalVerification;

internal sealed class ActiveFormalRun(string id, string ticketId, string projectId, string? fingerprint) : IDisposable
{
    public string Id { get; } = id;

    public string TicketId { get; } = ticketId;

    public string ProjectId { get; } = projectId;

    public string? Fingerprint { get; } = fingerprint;

    public CancellationTokenSource Stop { get; } = new();

    /// <summary>cancelled or interrupted, set before <see cref="Stop"/>.</summary>
    public string? StopStatus { get; set; }

    public Task Work { get; set; } = Task.CompletedTask;

    public void Dispose() => Stop.Dispose();
}

/// <summary>
/// Formal verification (D37). A read-only agent writes the rules of the ticket and the behaviour of the code as logic. Z3 looks for a case that
/// breaks a rule. The run only reads the workspace, so it can run beside the tests. The workflow asks <see cref="JudgeAsync"/> before Done.
/// </summary>
internal sealed class FormalVerificationService(
    FormalStore store,
    Z3 solver,
    IAgentQuestions agent,
    IHelperAgents helpers,
    ITickets tickets,
    IWorkflow workflow,
    IWorkspaces workspaces,
    IProjectsFacade projects,
    FormalVerificationOptions options,
    SecretRedactor redactor,
    TimeProvider time,
    ILogger<FormalVerificationService> log) : IFormalVerification, IHostedService, IEventHandler
{
    private const int MaxPatch = 40_000;
    private readonly ConcurrentDictionary<string, ActiveFormalRun> _runs = new(StringComparer.Ordinal);

    // ================================================================ read and settings

    public async Task<FormalVerificationDto> GetAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw NotFound("Ticket");
        var run = await store.LatestAsync(ticketId, ct).ConfigureAwait(false);
        var stale = run is { Status: not "running" } && await IsStaleAsync(ticketId, run, ct).ConfigureAwait(false);
        var waiver = await WaiverAsync(ticket, run, stale, ct).ConfigureAwait(false);
        return new FormalVerificationDto(solver.IsInstalled, Z3.Version, await store.AutomaticAsync(ticket.ProjectId, ct).ConfigureAwait(false),
            run is null ? null : new FormalRunDto(run.Id, run.Status, run.Phase, run.Detail, run.Summary, run.Checks, run.Revision, stale, run.StartedAt, run.EndedAt))
        {
            State = waiver is null ? State(stale ? null : run) : FormalStates.Waived,
            Waiver = waiver is null ? null : new FormalWaiverDto(waiver.Reason, waiver.Created_At),
        };
    }

    // ================================================================ the gate before Done

    public async Task<FormalVerdict> JudgeAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw NotFound("Ticket");
        var fingerprint = await CurrentAsync(ticketId, ct).ConfigureAwait(false);
        var run = await store.LatestAsync(ticketId, ct).ConfigureAwait(false);
        var stale = fingerprint is null || run?.Fingerprint != fingerprint;
        var state = await WaiverAsync(ticket, run, stale, ct).ConfigureAwait(false) is null ? State(stale ? null : run) : FormalStates.Waived;
        return new FormalVerdict(state, state switch
        {
            FormalStates.Running => "Z3 checks the rules of this ticket.",
            FormalStates.Counterexample => "Z3 found a case that breaks a rule: " + string.Join("; ", run!.Checks.Where(c => c.Result == "violated").Select(c => c.Title)) + ".",
            FormalStates.Unchecked => "The rules could not be checked. " + (run!.Detail ?? string.Join(" ", run.Checks.Where(c => c.Result is "unknown" or "invalid")
                .Select(c => $"{c.Title}: {(c.Result == "unknown" ? "the solver found no answer." : "the model is not usable.")}"))),
            FormalStates.NoRules => "The agent found no rule that Z3 can check. " + run!.Summary,
            FormalStates.Missing => "The rules of this ticket were not checked for the code as it is now.",
            _ => "",
        }, fingerprint);
    }

    private static string State(StoredFormalRun? run) => run switch
    {
        null => FormalStates.Missing,
        { Status: "running" } => FormalStates.Running,
        { Status: not "completed" } => FormalStates.Unchecked,
        { Checks.Count: 0 } => FormalStates.NoRules,
        _ when run.Checks.Any(c => c.Result == "violated") => FormalStates.Counterexample,
        _ => run.Checks.All(c => c.Result == "holds") ? FormalStates.Passed : FormalStates.Unchecked,
    };

    /// <summary>
    /// A reason counts for the code it was given for. "No rules" is about the requirement, so it also counts for new code of the same ticket version, as
    /// long as the agent finds no rule there either.
    /// </summary>
    private async Task<FormalStore.Waiver?> WaiverAsync(TicketDetailDto ticket, StoredFormalRun? run, bool stale, CancellationToken ct)
    {
        if (await store.LatestWaiverAsync(ticket.Id, ct).ConfigureAwait(false) is not { } waiver)
        {
            return null;
        }

        var stillNoRules = waiver.No_Rules == 1 && waiver.Ticket_Version == ticket.Version && !stale && State(run) == FormalStates.NoRules;
        return stillNoRules || waiver.Fingerprint == await CurrentAsync(ticket.Id, ct).ConfigureAwait(false) ? waiver : null;
    }

    public async Task WaiveAsync(string ticketId, string reason, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw NotFound("Ticket");
        var text = redactor.Redact(reason.Trim());
        if (text.Length is 0 or > 1000)
        {
            throw new FormalVerificationException("invalid_reason", "Write why the verification does not apply, in at most 1000 characters.");
        }

        var verdict = await JudgeAsync(ticketId, ct).ConfigureAwait(false);
        if (verdict.Fingerprint is null)
        {
            throw new FormalVerificationException("no_workspace", "The workspace of this ticket cannot be read.");
        }

        await store.WaiveAsync(ticketId, verdict.Fingerprint, ticket.Version, verdict.State == FormalStates.NoRules, text, ct).ConfigureAwait(false);
    }

    public async Task EnsureStartedAsync(string ticketId, CancellationToken ct = default)
    {
        if ((await JudgeAsync(ticketId, ct).ConfigureAwait(false)).State != FormalStates.Missing)
        {
            return;
        }

        await StopAsync(ticketId, "cancelled").ConfigureAwait(false);
        await StartAsync(ticketId, ct).ConfigureAwait(false);
    }

    private async Task<string?> CurrentAsync(string ticketId, CancellationToken ct) =>
        (await workflow.GetAsync(ticketId, ct).ConfigureAwait(false))?.WorkspacePath is { } workspace ? await FingerprintAsync(workspace, ct).ConfigureAwait(false) : null;

    public async Task<IReadOnlyList<FormalCounterexample>> CounterexamplesAsync(string ticketId, CancellationToken ct = default)
    {
        var run = await store.LatestAsync(ticketId, ct).ConfigureAwait(false);
        return run is not { Status: "completed" } || await IsStaleAsync(ticketId, run, ct).ConfigureAwait(false)
            ? []
            : [.. run.Checks.Where(c => c.Result == "violated").Select(c => new FormalCounterexample(c.Title, c.Rule,
                FormalText.Case(c.Counterexample) + (c.Explanation is null ? "" : ". " + c.Explanation)))];
    }

    public async Task SaveSettingsAsync(string projectId, SaveFormalSettingsRequest request, CancellationToken ct = default)
    {
        _ = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw NotFound("Project");
        await store.SaveAutomaticAsync(projectId, request.Automatic, ct).ConfigureAwait(false);
    }

    private async Task<bool> IsStaleAsync(string ticketId, StoredFormalRun run, CancellationToken ct)
    {
        var state = await workflow.GetAsync(ticketId, ct).ConfigureAwait(false);
        return run.Fingerprint is null
               || state?.WorkspacePath is not { } workspace
               || await FingerprintAsync(workspace, ct).ConfigureAwait(false) != run.Fingerprint;
    }

    private async Task<string?> FingerprintAsync(string workspace, CancellationToken ct)
    {
        try
        {
            return Directory.Exists(workspace) ? (await workspaces.FingerprintAsync(workspace, ct).ConfigureAwait(false)).Tree : null;
        }
        catch (WorkspaceException)
        {
            return null;
        }
    }

    // ================================================================ start and stop

    public async Task<FormalVerificationDto> StartAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) ?? throw NotFound("Ticket");
        var state = await workflow.GetAsync(ticketId, ct).ConfigureAwait(false);
        if (state?.WorkspacePath is not { } workspace || state.Column == Column.Backlog || !Directory.Exists(workspace))
        {
            throw new FormalVerificationException("no_workspace", "This ticket has no workspace yet. Start the ticket first.");
        }

        var run = new ActiveFormalRun(Ulid.NewUlid(time.GetUtcNow()), ticketId, ticket.ProjectId, await FingerprintAsync(workspace, ct).ConfigureAwait(false));
        if (!_runs.TryAdd(ticketId, run))
        {
            run.Dispose();
            throw AlreadyRunning();
        }

        var started = false;
        try
        {
            started = await store.InsertAsync(run, state.Revision, ct).ConfigureAwait(false);
        }
        finally
        {
            if (!started)
            {
                Remove(run);
            }
        }

        if (!started)
        {
            throw AlreadyRunning();
        }

        run.Work = Task.Run(() => RunAsync(run, ticket, state, workspace), CancellationToken.None);
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    public async Task<FormalVerificationDto> CancelAsync(string ticketId, CancellationToken ct = default)
    {
        await StopAsync(ticketId, "cancelled").WaitAsync(ct).ConfigureAwait(false);
        return await GetAsync(ticketId, ct).ConfigureAwait(false);
    }

    /// <summary>Waits until the agent and the solver of the ticket have stopped.</summary>
    internal async Task StopAsync(string ticketId, string status)
    {
        if (_runs.TryGetValue(ticketId, out var run))
        {
            run.StopStatus ??= status;
            try
            {
                await run.Stop.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // It has just ended.
            }

            await run.Work.ConfigureAwait(false);
        }
    }

    internal IReadOnlyList<string> TicketsOf(string projectId) => [.. _runs.Values.Where(r => r.ProjectId == projectId).Select(r => r.TicketId)];

    private void Remove(ActiveFormalRun run)
    {
        _runs.TryRemove(new KeyValuePair<string, ActiveFormalRun>(run.TicketId, run));
        run.Dispose();
    }

    private static FormalVerificationException AlreadyRunning() => new("formal_running", "Formal verification is already running for this ticket.");

    private static FormalVerificationException NotFound(string what) => new("not_found", what + " not found.");

    // ================================================================ the run

    private async Task RunAsync(ActiveFormalRun run, TicketDetailDto ticket, WorkflowDto state, string workspace)
    {
        var ct = run.Stop.Token;
        var (status, detail, summary) = ("completed", (string?)null, (string?)null);
        IReadOnlyList<FormalCheckDto> checks = [];
        try
        {
            if (!solver.IsInstalled)
            {
                await store.SetPhaseAsync(run, "installing").ConfigureAwait(false);
                await solver.InstallAsync(ct).ConfigureAwait(false);
                await store.SetPhaseAsync(run, "modelling").ConfigureAwait(false);
            }

            var rounds = 0;
            var firstCases = new Dictionary<string, string>(StringComparer.Ordinal);
            var brief = redactor.Redact(FormalBrief.Build(ticket, await PatchAsync(run, state, workspace, ct).ConfigureAwait(false), options.MaxChecks));
            // The ticket's reviewer does this check too, with the model that the user chose. No other agent takes over.
            var (provider, model, effort) = state.ReviewProvider is { } reviewer
                ? (reviewer, state.ReviewModel, state.ReviewEffort)
                : state.CodeProvider is { } lead ? (lead, state.CodeModel, state.CodeEffort) : (await helpers.ChooseAsync([], ct).ConfigureAwait(false), null, null);
            if (await helpers.ProblemAsync(provider, null, ct).ConfigureAwait(false) is { } problem)
            {
                throw new FormalVerificationException("agent_unavailable", problem);
            }

            await AskAsync(new AgentQuestion(provider, workspace, brief,
                FormalBrief.Opening(ticket.IssueKey), FormalBrief.Schema, options.AgentTimeout)
            {
                Model = model,
                Effort = effort,
                Opened = (conversation, _) => store.SetAgentAsync(run, JsonNamingPolicy.CamelCase.ConvertName(provider.ToString()), conversation.Model ?? model, effort,
                    conversation.CliSessionId),
                Activity = new AgentActivityTarget(run.Id, run.ProjectId, run.TicketId),
                FollowUp = async (answer, token) =>
                {
                    rounds++;
                    var parsed = FormalBrief.Parse(answer, options.MaxChecks)
                                 ?? throw new FormalVerificationException("no_result", "The agent answered in a form that KanbanShift does not know.");
                    await store.SetPhaseAsync(run, "solving").ConfigureAwait(false);
                    checks = await SolveAsync(parsed.Checks, ticket, firstCases, token).ConfigureAwait(false);
                    summary = redactor.Redact(parsed.Summary);
                    var next = rounds < options.MaxRounds ? FormalBrief.FollowUp(checks) : null;
                    if (next is not null)
                    {
                        await store.SetPhaseAsync(run, "modelling").ConfigureAwait(false);
                    }

                    return next;
                },
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            (status, detail) = run.StopStatus == "interrupted" ? ("interrupted", "KanbanShift closed during the run.") : ("cancelled", "You cancelled this run.");
        }
        catch (Exception ex) when (ex is FormalVerificationException or AgentQuestionException)
        {
            (status, detail) = ("failed", redactor.Redact(ex.Message));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogError(ex, "Formal verification run {Run} failed.", run.Id);
            (status, detail) = ("failed", "Formal verification stopped because of an unexpected error. The log has the details.");
        }

        try
        {
            await store.FinishAsync(run, status, detail, summary, checks).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("The result of formal verification run {Run} could not be saved: {Error}", run.Id, ex.GetType().Name);
        }

        Remove(run);
        log.LogInformation("Formal verification run {Run} ended: {Status}, {Checks} checks.", run.Id, status, checks.Count);
    }

    /// <summary>Waits for a free place when all agents work.</summary>
    private async Task AskAsync(AgentQuestion question, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await agent.AskAsync(question, ct).ConfigureAwait(false);
                return;
            }
            catch (AgentQuestionException ex) when (ex.Code == "agents_busy")
            {
                await Task.Delay(options.SlotPollInterval, ct).ConfigureAwait(false);
            }
        }
    }

    /// <param name="models">The checks of the agent's latest answer.</param>
    /// <param name="ticket">Knows the criteria.</param>
    /// <param name="firstCases">The first counterexample of each title, over all rounds.</param>
    /// <param name="ct">Stops the solver.</param>
    private async Task<IReadOnlyList<FormalCheckDto>> SolveAsync(IReadOnlyList<FormalModel> models, TicketDetailDto ticket, Dictionary<string, string> firstCases, CancellationToken ct)
    {
        var checks = new List<FormalCheckDto>();
        foreach (var model in models)
        {
            var problem = SmtScript.Problem(model.Declarations, model.Assumptions, model.Claim);
            var answer = problem is null
                ? await solver.CheckAsync(model.Declarations, model.Assumptions, model.Claim, ct).ConfigureAwait(false)
                : new SolverAnswer("invalid", [], problem);
            var note = answer.Problem;
            if (answer.Result == "violated")
            {
                firstCases.TryAdd(model.Title, FormalText.Case(answer.Values));
            }
            else if (answer.Result == "holds" && firstCases.TryGetValue(model.Title, out var first))
            {
                note = $"The AI corrected its model after this counterexample: {first}.";
            }

            checks.Add(new FormalCheckDto(checks.Count + 1, redactor.Redact(model.Title), ticket.AcceptanceCriteria.Any(a => a.Key == model.Criterion) ? model.Criterion : null,
                redactor.Redact(model.Rule), redactor.Redact(model.Source), answer.Result, answer.Values,
                model.Explanation is null ? null : redactor.Redact(model.Explanation), note is null ? null : redactor.Redact(note),
                redactor.Redact(Z3.Script(model.Declarations, model.Assumptions, model.Claim))));
        }

        return checks;
    }

    private async Task<string?> PatchAsync(ActiveFormalRun run, WorkflowDto state, string workspace, CancellationToken ct)
    {
        if (run.Fingerprint is null || string.IsNullOrEmpty(state.BaseSha))
        {
            return null;
        }

        try
        {
            return await workspaces.TreePatchAsync(workspace, state.BaseSha, run.Fingerprint, MaxPatch, ct).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            log.LogInformation("Formal verification runs without a diff: {Code}", ex.Code);
            return null;
        }
    }

    // ================================================================ events and lifetime

    public bool CanHandle(string eventType) => eventType == WorkflowEvents.Changed;

    /// <summary>Starts with the Testing step when the project wants that. One run per revision.</summary>
    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope is not { TicketId: { } ticketId, ProjectId: { } projectId }
            || !IsTestingStep(envelope.Payload)
            || !await store.AutomaticAsync(projectId, ct).ConfigureAwait(false))
        {
            return;
        }

        var state = await workflow.GetAsync(ticketId, ct).ConfigureAwait(false);
        var latest = await store.LatestAsync(ticketId, ct).ConfigureAwait(false);
        if (state is not { Column: Column.Testing } || (latest is not null && latest.Revision == state.Revision && !await IsStaleAsync(ticketId, latest, ct).ConfigureAwait(false)))
        {
            return;
        }

        try
        {
            await StopAsync(ticketId, "cancelled").ConfigureAwait(false);
            await StartAsync(ticketId, ct).ConfigureAwait(false);
        }
        catch (FormalVerificationException ex)
        {
            log.LogInformation("Formal verification did not start with the Testing step: {Code}", ex.Code);
        }
    }

    private static bool IsTestingStep(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object
        && payload.TryGetProperty("column", out var column) && column.ValueKind == JsonValueKind.String
        && string.Equals(column.GetString(), nameof(Column.Testing), StringComparison.OrdinalIgnoreCase)
        && payload.TryGetProperty("substate", out var substate) && substate.ValueKind == JsonValueKind.String
        && string.Equals(substate.GetString(), nameof(Substate.Running), StringComparison.OrdinalIgnoreCase);

    public Task StartAsync(CancellationToken cancellationToken) => store.InterruptAllAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(_runs.Keys.Select(ticket => StopAsync(ticket, "interrupted"))).WaitAsync(cancellationToken);
}

/// <summary>Ends the runs of removed tickets and projects.</summary>
internal sealed class FormalRemoval(IServiceProvider services) : ITicketRemovalHook, IProjectRemovalHook
{
    // Resolved late: the service needs the Projects facade, which needs its hooks first.
    private FormalVerificationService Service => (FormalVerificationService)services.GetService(typeof(FormalVerificationService))!;

    public Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default) => Service.StopAsync(ticketId, "cancelled");

    public Task OnProjectRemovedAsync(string projectId, CancellationToken ct = default) =>
        Task.WhenAll(Service.TicketsOf(projectId).Select(ticket => Service.StopAsync(ticket, "cancelled")));
}
