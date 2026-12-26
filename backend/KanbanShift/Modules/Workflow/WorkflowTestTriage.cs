using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D35: finds out why a run failed and applies the user's decision about it. The classification agent has no board column: its session belongs
/// to the Testing step run, so Cancel stops it, a restart interrupts it like any other step, and its usage counts for Testing.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private const int TriagePatchLength = 12_000;

    private static readonly string[] UserCauses =
        [TestCauses.CodeBug, TestCauses.Regression, TestCauses.TestOutdated, TestCauses.Environment, TestCauses.Unknown];

    private readonly ConcurrentDictionary<string, TriageWait> _triages = new(StringComparer.Ordinal);

    private sealed class TriageWait(string sessionId, TimeProvider clock) : IDisposable
    {
        public string SessionId { get; } = sessionId;

        public TaskCompletionSource<AgentAnswer> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Cancelled { get; } = new();

        /// <summary>Starts to run when the agent starts, so waiting for a free agent slot is not counted.</summary>
        public CancellationTokenSource Deadline { get; } = new(Timeout.InfiniteTimeSpan, clock);

        public void Dispose()
        {
            Cancelled.Dispose();
            Deadline.Dispose();
        }
    }

    private sealed record FailedCommandRow(string Name, string Command, long? Exit_Code, string Output, string? Cause, string? Cause_Detail, string? Cause_Source);

    /// <summary>Records why the finished run failed and returns the outcome for the state machine. Null when the run was stopped meanwhile.</summary>
    private async Task<StepOutcome?> TriageAsync(Row row, TestRunContext run, string runId, List<CommandRun> runs, List<TestCaseRecord> cases, StepOutcome outcome)
    {
        TriageResult triage;
        try
        {
            triage = await testTriage.TriageAsync(run with { AskAgent = (failures, ct) => AskTriageAgentAsync(row, run, runId, failures, ct) },
                [.. runs.Select(r => new TriagedCommand(r.Command, r.ExitCode, r.TimedOut, r.Output, r.SpawnError))],
                [.. cases.Select(x => x.Case)], outcome, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (triage.Outcome.Kind == OutcomeKind.Passed)
        {
            throw new InvalidOperationException("A failed test run can never be triaged into a pass.");
        }

        await db.WriteAsync(async (c, tx) =>
        {
            foreach (var (caseId, cause) in triage.CaseCauses)
            {
                await SetCaseCauseAsync(c, tx, run.ResultId, caseId, cause).ConfigureAwait(false);
            }

            foreach (var (name, cause) in triage.CommandCauses)
            {
                await SetCommandCauseAsync(c, tx, run.ResultId, name, cause).ConfigureAwait(false);
            }

            await SetRunCauseAsync(c, tx, run.ResultId, triage.Cause, triage.CauseDetail, triage.CauseSource).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return triage.Outcome;
    }

    private static Task<int> SetCaseCauseAsync(SqliteConnection c, SqliteTransaction tx, string resultId, string caseId, CaseCause cause) =>
        c.ExecuteAsync(new CommandDefinition(
            "UPDATE test_cases SET cause = @cause, cause_detail = @detail, cause_source = @source WHERE id = @caseId AND test_result_id = @resultId", new
            {
                resultId,
                caseId,
                cause = cause.Cause,
                detail = cause.Detail,
                source = cause.Source,
            }, tx));

    private static Task<int> SetCommandCauseAsync(SqliteConnection c, SqliteTransaction tx, string resultId, string name, CaseCause cause) =>
        c.ExecuteAsync(new CommandDefinition(
            "UPDATE test_command_results SET cause = @cause, cause_detail = @detail, cause_source = @source WHERE test_result_id = @resultId AND name = @name", new
            {
                resultId,
                name,
                cause = cause.Cause,
                detail = cause.Detail,
                source = cause.Source,
            }, tx));

    private static Task<int> SetRunCauseAsync(SqliteConnection c, SqliteTransaction tx, string resultId, string? cause, string? detail, string? source) =>
        c.ExecuteAsync(new CommandDefinition(
            "UPDATE test_results SET cause = @cause, cause_detail = @detail, cause_source = @source WHERE id = @resultId", new
            {
                resultId,
                cause,
                detail,
                source,
            }, tx));

    // ================================================================ the read-only agent

    /// <summary>Asks the review agent. Every problem comes back as an answer without output; only a stopped run throws.</summary>
    private async Task<AgentAnswer> AskTriageAgentAsync(Row row, TestRunContext run, string runId, string failures, CancellationToken ct)
    {
        var agent = AgentFor(row, review: true);
        var ticket = await tickets.GetAsync(row.Ticket_Id, ct).ConfigureAwait(false);
        if (agent is not { } a || ticket is null)
        {
            return new AgentAnswer(null, "No AI agent is set up for this ticket.");
        }

        if (await QuotaLimitAsync(a.Provider, a.Profile).ConfigureAwait(false) is not null)
        {
            return new AgentAnswer(null, "The AI usage limit is reached, so nobody looked at the failure.");
        }

        var ac = await ReadAcAsync(row.Ticket_Id, confirmedOnly: true, ticketVersion: ticket.Version, ct: ct).ConfigureAwait(false);
        var plan = await ReadPlanAsync(row.Ticket_Id, "approved", ct).ConfigureAwait(false);
        var brief = TriageContract.Brief(new TriageBrief(ticket.IssueKey, ticket.Title, ticket.Description, ac?.Items ?? [], plan,
            await TriagePatchAsync(row, run, ct).ConfigureAwait(false), failures));

        // As for every step: an open chat gives its place on the ticket to the workflow (D17).
        await EndStepSessionsAsync(row.Ticket_Id, endNonStepSessions: true).ConfigureAwait(false);
        using var wait = new TriageWait(Ulid.NewUlid(time.GetUtcNow()), time);
        _triages[row.Ticket_Id] = wait;
        try
        {
            // Linked before the start, so the result finds its run and Cancel finds the session.
            if (!await LinkTriageAsync(runId, wait.SessionId).ConfigureAwait(false))
            {
                throw new OperationCanceledException("The test run was stopped.");
            }

            try
            {
                await sessions.StartAsync(new StartSessionRequest(row.Ticket_Id, a.Provider, AgentMode.Review, TriageContract.Opening(ticket.IssueKey), a.Profile, a.Model)
                {
                    Effort = a.Effort,
                    SessionId = wait.SessionId,
                    WorkspacePath = row.Workspace_Path,
                    WorkflowStep = row.Col,
                    SystemPrompt = brief,
                    OutputJsonSchema = TriageContract.Schema,
                    ApprovalMode = ApprovalMode.ReadOnly,
                    AgentRole = AgentRoles.Reviewer,
                }, ct).ConfigureAwait(false);
            }
            catch (SessionException ex)
            {
                await LinkTriageAsync(runId, null).ConfigureAwait(false);
                return new AgentAnswer(null, "The AI could not start: " + ex.Message);
            }

            return await WaitForTriageAsync(wait, ct).ConfigureAwait(false);
        }
        finally
        {
            _triages.TryRemove(new KeyValuePair<string, TriageWait>(row.Ticket_Id, wait));
        }
    }

    private async Task<AgentAnswer> WaitForTriageAsync(TriageWait wait, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, wait.Cancelled.Token, wait.Deadline.Token);
        try
        {
            return await wait.Answer.Task.WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await EndSessionQuietlyAsync(wait.SessionId, SessionStatus.Cancelled, "workflow_stopped").ConfigureAwait(false);
            if (wait.Cancelled.IsCancellationRequested || ct.IsCancellationRequested)
            {
                throw;
            }

            return new AgentAnswer(null, "The AI did not answer in time.");
        }
    }

    private async Task<bool> LinkTriageAsync(string runId, string? sessionId) =>
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE step_runs SET session_id = @sessionId WHERE id = @runId AND status = 'running'", new
            {
                runId,
                sessionId,
            }, tx))).ConfigureAwait(false) == 1;

    private async Task<string?> TriagePatchAsync(Row row, TestRunContext run, CancellationToken ct)
    {
        if (run.Fingerprint is null || string.IsNullOrEmpty(row.Base_Sha))
        {
            return null;
        }

        try
        {
            var baseBranch = string.Equals(row.Base_Branch, row.Branch, StringComparison.Ordinal) ? null : row.Base_Branch;
            var changes = await workspaces.TestChangesAsync(run.Workspace, new TestChangesRequest(row.Base_Sha, baseBranch, run.Fingerprint), ct: ct).ConfigureAwait(false);
            return redactor.Redact(await workspaces.TreePatchAsync(run.Workspace, changes.BaseSha, run.Fingerprint, TriagePatchLength, ct).ConfigureAwait(false));
        }
        catch (WorkspaceException ex)
        {
            log.LogInformation("The triage of ticket {Ticket} runs without a diff: {Code}", row.Ticket_Id, ex.Code);
            return null;
        }
    }

    /// <summary>The time limit counts from the moment the agent runs.</summary>
    private void StartTriageClock(string ticketId, string sessionId)
    {
        if (FindTriage(ticketId, sessionId) is { } wait)
        {
            try
            {
                wait.Deadline.CancelAfter(options.TriageTimeout);
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }
    }

    private void FinishTriage(string ticketId, string sessionId, JsonNode? output, string? problem) =>
        FindTriage(ticketId, sessionId)?.Answer.TrySetResult(new AgentAnswer(output, problem));

    private TriageWait? FindTriage(string ticketId, string sessionId) =>
        _triages.TryGetValue(ticketId, out var wait) && wait.SessionId == sessionId ? wait : null;

    private void CancelTriage(string ticketId)
    {
        if (_triages.TryGetValue(ticketId, out var wait))
        {
            try
            {
                wait.Cancelled.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }
    }

    // ================================================================ the user's decision

    /// <summary>"Fix code" or "Update test" for the failed run the user looked at.</summary>
    public async Task<WorkflowDto> DecideTestsAsync(string ticketId, string? action, string? resultId, CancellationToken ct = default)
    {
        if (action is not ("fixCode" or "updateTest"))
        {
            throw new WorkflowException("invalid", "Choose to fix the code or to update the test.");
        }

        await ExecuteAsync(ticketId, new FixTestsCommand(""), action, "user", null, ct, adjustCommand: async (c, tx, row, command) =>
        {
            if (!WorkflowDecider.AwaitsCause(row.State))
            {
                // A protected change has its own decision, bound to the diff.
                throw new WorkflowException("not_awaiting_test_decision", "This ticket is not waiting for a decision about failed tests.");
            }

            var (commands, cases) = await LatestFailureAsync(c, tx, ticketId, resultId).ConfigureAwait(false);
            var update = action == "updateTest";
            var waiting = cases.Where(x => x.Cause is null or TestCauses.TestOutdated or TestCauses.Unknown).ToList();
            var decided = new CaseCause(update ? TestCauses.TestOutdated : TestCauses.CodeBug, "Decided by you.", "user");
            foreach (var test in waiting)
            {
                await SetCaseCauseAsync(c, tx, resultId!, test.Id, decided with { Detail = test.CauseDetail ?? decided.Detail }).ConfigureAwait(false);
            }

            foreach (var failed in commands.Where(x => x.Cause is null or TestCauses.TestOutdated or TestCauses.Unknown && !cases.Any(t => t.CommandName == x.Name)))
            {
                await SetCommandCauseAsync(c, tx, resultId!, failed.Name, decided with { Detail = failed.Cause_Detail ?? decided.Detail }).ConfigureAwait(false);
            }

            var files = waiting.Select(x => x.File).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (update && files.Count > 0)
            {
                await SaveTestApprovalAsync(c, tx, row, "files", "user", null, StepContracts.Json(files)).ConfigureAwait(false);
            }

            return new FixTestsCommand(TestNotes.Build(update ? TestNotes.UpdateTests(waiting) : TestNotes.UserFixCode,
                [.. commands.Select(x => new FailedCommand(x.Name, x.Command, (int?)x.Exit_Code, x.Output))], cases));
        }).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    /// <summary>The user corrects one cause. The ticket then shows the next step that fits all causes, and waits for a click.</summary>
    public async Task<WorkflowDto> SetTestCauseAsync(string ticketId, TestCauseRequest request, CancellationToken ct = default)
    {
        if (!UserCauses.Contains(request.Cause, StringComparer.Ordinal) || (request.CaseId is null) == (request.CommandName is null))
        {
            throw new WorkflowException("invalid", "Choose one failed test and a cause.");
        }

        await ExecuteAsync(ticketId, new TestCauseChangedCommand(new StepOutcome(OutcomeKind.NeedsDecision)), "testCause", "user", null, ct,
            adjustCommand: async (c, tx, _, _) =>
            {
                var (commands, cases) = await LatestFailureAsync(c, tx, ticketId, request.ResultId).ConfigureAwait(false);
                var cause = new CaseCause(request.Cause!, "Set by you.", "user");
                var known = request.CaseId is { } caseId ? cases.Any(x => x.Id == caseId) : commands.Any(x => x.Name == request.CommandName);
                if (!known)
                {
                    throw new WorkflowException("not_found", "That failed test is not part of the latest run.");
                }

                _ = request.CaseId is null
                    ? await SetCommandCauseAsync(c, tx, request.ResultId!, request.CommandName!, cause).ConfigureAwait(false)
                    : await SetCaseCauseAsync(c, tx, request.ResultId!, request.CaseId, cause).ConfigureAwait(false);
                var causes = cases.Select(x => x.Id == request.CaseId ? cause : Cause(x.Cause, x.CauseDetail, x.CauseSource))
                    .Concat(commands.Where(x => !cases.Any(t => t.CommandName == x.Name))
                        .Select(x => x.Name == request.CommandName ? cause : Cause(x.Cause, x.Cause_Detail, x.Cause_Source)));

                // Never fixes by itself here: the user is looking at the ticket and presses the button.
                var (outcome, winner) = TestFailureTriage.Decide([.. causes], autoFix: false);
                await SetRunCauseAsync(c, tx, request.ResultId!, winner.Cause, winner.Detail, winner.Source).ConfigureAwait(false);
                return new TestCauseChangedCommand(outcome);
            }).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;

        static CaseCause Cause(string? cause, string? detail, string? source) => new(cause ?? TestCauses.Unknown, detail, source ?? "rule");
    }

    /// <summary>The failed required commands and their failed tests of the newest run, when it is still the run the user saw.</summary>
    private static async Task<(List<FailedCommandRow> Commands, List<TestCaseDto> Cases)> LatestFailureAsync(SqliteConnection c, SqliteTransaction tx,
        string ticketId, string? resultId)
    {
        var latest = await c.QueryFirstOrDefaultAsync<(string Id, string Status)>(new CommandDefinition(
            "SELECT id, status FROM test_results WHERE ticket_id = @ticketId ORDER BY started_at DESC, rowid DESC LIMIT 1", new
            {
                ticketId,
            }, tx)).ConfigureAwait(false);
        if (resultId is null || latest.Id != resultId || latest.Status != "failed")
        {
            throw new WorkflowException("stale_test_run", "A newer test run is available. Read it, then decide.");
        }

        var commands = (await c.QueryAsync<FailedCommandRow>(new CommandDefinition(
            """
            SELECT name, command, exit_code, output, cause, cause_detail, cause_source FROM test_command_results
            WHERE test_result_id = @resultId AND required = 1 AND exit_code IS NOT 0 ORDER BY sort
            """, new
            {
                resultId,
            }, tx)).ConfigureAwait(false)).ToList();
        var cases = await TestRunStore.ReadCasesAsync(c, tx, [resultId], default).ConfigureAwait(false);
        return (commands, [.. cases[resultId].Where(x => x.Status == "failed" && commands.Any(k => k.Name == x.CommandName))]);
    }
}
