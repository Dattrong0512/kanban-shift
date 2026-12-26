using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.Workflow.Contracts;
using KanbanShift.Modules.Workflow.TestRuns;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D10 Testing step: KanbanShift (never the agent) runs the approved commands in the ticket's workspace, captures fingerprints before
/// and after, and records exit codes, durations and redacted output. No commands / a timeout / a spawn error → Blocked, never a pass.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private const int OutputHead = 2_000;
    private const int OutputTail = 18_000;
    private const int BrowserInstallSeconds = 900;
    private const int FeedbackTailPerCommand = 3_000;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _verifications = new();
    private readonly SemaphoreSlim _verificationSlots = new(Math.Max(1, options.MaxConcurrentVerifications));

    private sealed record CommandRun(VerificationCommandDto Command, int? ExitCode, bool TimedOut, long DurationMs, string Output, string? SpawnError)
    {
        public TestSummaryDto? Tests { get; init; }
    }

    private async Task RunVerificationAsync(string ticketId, int revision, Row row)
    {
        var commands = await verification.ListAsync(row.Project_Id, approvedOnly: true).ConfigureAwait(false);
        if (commands.Count == 0 || row.Workspace_Path is null)
        {
            await CompleteAsync(ticketId, Column.Testing, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.NoVerificationCommands,
                "Add and approve at least one verification command for this project.")).ConfigureAwait(false);
            return;
        }

        // D17: at most MaxConcurrentVerifications runs at once, and the run holds its workspace's writer lease, so no agent
        // writes while the tests read the files. Cancel works while waiting (the step is then already interrupted).
        using var cts = new CancellationTokenSource();
        _verifications[ticketId] = cts;
        var holderId = "verification-" + Ulid.NewUlid(time.GetUtcNow());
        var slot = false;
        try
        {
            if (!await _verificationSlots.WaitAsync(0, cts.Token).ConfigureAwait(false))
            {
                await SetWaitingAsync(ticketId, revision, WorkflowWaiting.VerificationSlot,
                    "Waiting for another ticket's tests to finish: verification runs one at a time.").ConfigureAwait(false);
                await _verificationSlots.WaitAsync(cts.Token).ConfigureAwait(false);
            }

            slot = true;
            while (await leases.TryAcquireAsync(row.Workspace_Path, "verification", holderId, ticketId, cts.Token).ConfigureAwait(false) is { } holder)
            {
                var waitingDetail = KanbanShift.Modules.Sessions.Contracts.WorkspaceLeaseHolders.IsTerminal(holder)
                    ? "Terminal open · workflow paused"
                    : holder.HolderKind == "session"
                        ? "Waiting for the workspace: an agent session is writing in it."
                        : "Waiting for the workspace: another run is using it.";
                await SetWaitingAsync(ticketId, revision, WorkflowWaiting.WorkspaceBusy, waitingDetail).ConfigureAwait(false);
                await Task.Delay(options.LeasePollInterval, cts.Token).ConfigureAwait(false);
            }

            await SetWaitingAsync(ticketId, revision, null, null).ConfigureAwait(false);

            if (await VerifyWorkspaceBranchAsync(row, cts.Token).ConfigureAwait(false) is { } branchProblem)
            {
                await CompleteAsync(ticketId, Column.Testing, revision, null, branchProblem).ConfigureAwait(false);
                return;
            }

            if (await BeforeStepAsync(ticketId, revision, row, Column.Testing, cts.Token).ConfigureAwait(false))
            {
                await RunVerificationHeldAsync(ticketId, revision, row, cts, () =>
                {
                    slot = false;
                    _verificationSlots.Release();
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled before any command ran: nothing was recorded, the cancel command already moved the ticket.
        }
        finally
        {
            _verifications.TryRemove(new KeyValuePair<string, CancellationTokenSource>(ticketId, cts));
            if (slot)
            {
                _verificationSlots.Release();
            }

            await leases.ReleaseAsync(holderId).ConfigureAwait(false);
        }
    }

    /// <param name="releaseSlot">Called once when the commands are done: other tickets can test while an agent looks at the failure.</param>
    private async Task RunVerificationHeldAsync(string ticketId, int revision, Row row, CancellationTokenSource cts, Action releaseSlot)
    {
        if (await VerifyWorkspaceBranchAsync(row, cts.Token).ConfigureAwait(false) is { } branchProblem)
        {
            await CompleteAsync(ticketId, Column.Testing, revision, null, branchProblem).ConfigureAwait(false);
            return;
        }

        // R2-03: reload approved commands after waiting on slot, workspace lease, and hooks so removed/unapproved commands never run.
        var commands = await verification.ListAsync(row.Project_Id, approvedOnly: true, cts.Token).ConfigureAwait(false);
        if (commands.Count == 0)
        {
            await CompleteAsync(ticketId, Column.Testing, revision, null, new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.NoVerificationCommands,
                "Add and approve at least one verification command for this project.")).ConfigureAwait(false);
            return;
        }

        var workspacePath = row.Workspace_Path!;

        var ticket = await tickets.GetAsync(ticketId).ConfigureAwait(false);
        var configHash = VerificationCommands.ConfigHash(commands);
        var fingerprintStart = await TryFingerprintAsync(workspacePath).ConfigureAwait(false);
        if (fingerprintStart is not null && await StopForTestChangesAsync(row, revision, fingerprintStart, cts.Token).ConfigureAwait(false))
        {
            return;
        }

        var runId = Ulid.NewUlid(time.GetUtcNow());
        var resultId = Ulid.NewUlid(time.GetUtcNow());
        try
        {
            var started = await db.WriteAsync(async (c, tx) =>
            {
                // Preparing a brief or waiting for a lease can outlive cancellation or recovery.
                // Check the workflow in the same writer transaction that records this attempt.
                if (!await c.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT EXISTS(SELECT 1 FROM ticket_workflow
                        WHERE ticket_id=@ticketId AND revision=@revision AND col=@step AND substate='running')
                    """, new { ticketId, revision, step = "testing" }, tx)).ConfigureAwait(false))
                {
                    return false;
                }

                var attempt = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COUNT(*) FROM step_runs WHERE ticket_id = @ticketId AND step = 'testing' AND revision = @revision", new
                    {
                        ticketId,
                        revision,
                    }, tx)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO step_runs(id, ticket_id, step, attempt, revision, ticket_version, status, fingerprint_start, started_at)
                    VALUES (@id, @ticketId, 'testing', @attempt, @revision, @ticketVersion, 'running', @fingerprint, @now)
                    """, new
                    {
                        id = runId,
                        ticketId,
                        attempt = attempt + 1,
                        revision,
                        ticketVersion = ticket?.Version ?? 1,
                        fingerprint = fingerprintStart,
                        now = Now(),
                    }, tx)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO test_results(id, ticket_id, step_run_id, revision, ticket_version, config_hash, fingerprint_start, status, started_at)
                    VALUES (@id, @ticketId, @runId, @revision, @ticketVersion, @configHash, @fingerprint, 'running', @now)
                    """, new
                    {
                        id = resultId,
                        ticketId,
                        runId,
                        revision,
                        ticketVersion = ticket?.Version ?? 1,
                        configHash,
                        fingerprint = fingerprintStart,
                        now = Now(),
                    }, tx)).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
            if (!started)
            {
                return;
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return; // Superseded: another run of this ticket is running.
        }

        var testRun = new TestRunContext(resultId, row.Project_Id, ticketId, revision, ticket?.Version ?? 1, workspacePath, row.Base_Sha, fingerprintStart,
            evidencePaths.ForRun(ticketId, resultId), await GetWorkflowSettingsAsync(row.Project_Id).ConfigureAwait(false));
        var cases = new List<TestCaseRecord>();
        var runEvidence = new List<TestEvidenceRecord>();
        var runs = new List<CommandRun>();
        var configChanged = false;
        try
        {
            foreach (var command in commands)
            {
                if (cts.IsCancellationRequested)
                {
                    break;
                }

                if (!await verification.IsApprovedAsync(row.Project_Id, command, cts.Token).ConfigureAwait(false))
                {
                    configChanged = true;
                    break;
                }

                if (!hookPolicy.CanRun(command.Command, workspacePath))
                {
                    runs.Add(new CommandRun(command, null, false, 0, "",
                        "Blocked by KanbanShift's always-denied command policy (D15/D26)."));
                    break;
                }

                var prepared = await testCollector.PrepareAsync(testRun, command, runs.Count, cts.Token).ConfigureAwait(false);
                var run = await RunCommandAsync(workspacePath, command, prepared, cts.Token).ConfigureAwait(false);
                if (await InstallBrowsersAsync(workspacePath, run, cts.Token).ConfigureAwait(false))
                {
                    // The first run tested nothing: its report must not count beside the report of the real run.
                    DeleteEvidence(prepared.EvidenceDirectory);
                    prepared = await testCollector.PrepareAsync(testRun, command, runs.Count, cts.Token).ConfigureAwait(false);
                    run = await RunCommandAsync(workspacePath, command, prepared, cts.Token).ConfigureAwait(false);
                }

                runs.Add(run);
                var collected = await testCollector.CollectAsync(testRun, command, prepared, run.Output, cts.Token).ConfigureAwait(false);
                if (collected.RunUnchanged && run is { ExitCode: not null and not 0 } && !cts.IsCancellationRequested)
                {
                    // The added report options may be the reason for the failure. Only the approved command itself decides.
                    run = await RunCommandAsync(workspacePath, command, new PreparedTestCommand(command.Command, null, prepared.EvidenceDirectory),
                        cts.Token).ConfigureAwait(false);
                }

                runs[^1] = run with { Tests = collected.Summary };
                cases.AddRange(collected.Cases);
                runEvidence.AddRange(collected.RunEvidence);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled between inserting the running test_results row and finishing commands: finalize as aborted below.
        }
        finally
        {
            _verifications.TryRemove(new KeyValuePair<string, CancellationTokenSource>(ticketId, cts));
        }

        var fingerprintEnd = cts.IsCancellationRequested ? null : await TryFingerprintAsync(workspacePath).ConfigureAwait(false);
        var (status, outcome) = Judge(runs, cts.IsCancellationRequested, configChanged, fingerprintStart, fingerprintEnd);

        // Saved before the cause is known: a restart or Cancel during the triage keeps the results.
        await db.WriteAsync(async (c, tx) =>
        {
            var sort = 0;
            foreach (var r in runs)
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO test_command_results(id, test_result_id, command_id, name, command, required, exit_code, timed_out, duration_ms, output, sort,
                        tests_json)
                    VALUES (@id, @resultId, @commandId, @name, @command, @required, @exit, @timedOut, @duration, @output, @sort, @tests)
                    """, new
                    {
                        id = Ulid.NewUlid(time.GetUtcNow()),
                        resultId,
                        commandId = r.Command.Id,
                        name = r.Command.Name,
                        command = r.Command.Command,
                        required = r.Command.Required ? 1 : 0,
                        exit = r.ExitCode,
                        timedOut = r.TimedOut ? 1 : 0,
                        duration = r.DurationMs,
                        output = r.SpawnError ?? r.Output,
                        sort = sort++,
                        tests = r.Tests is null ? null : StepContracts.Json(r.Tests),
                    }, tx)).ConfigureAwait(false);
            }

            await TestRunStore.SaveAsync(c, tx, resultId, cases, runEvidence,
                new Dictionary<string, CaseCause>(TestFailureTriage.Flaky(cases.Select(x => x.Case))), Now()).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE test_results SET status = @status, detail = @detail, fingerprint_end = @fingerprint, ended_at = @now
                WHERE id = @id
                """, new
                {
                    id = resultId,
                    status,
                    detail = outcome.Kind == OutcomeKind.Rejected ? "Required commands failed." : outcome.Detail,
                    fingerprint = fingerprintEnd,
                    now = Now(),
                }, tx)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition("UPDATE step_runs SET fingerprint_end = @fingerprint WHERE id = @runId", new
            {
                runId,
                fingerprint = fingerprintEnd,
            }, tx)).ConfigureAwait(false);
        }).ConfigureAwait(false);

        releaseSlot();
        if (status is "failed" or "blocked")
        {
            if (await TriageAsync(row, testRun, runId, runs, cases, outcome).ConfigureAwait(false) is not { } triaged)
            {
                return; // Stopped while the agent looked at the failure: the cancel command already moved the ticket.
            }

            outcome = triaged;
        }

        if (status != "aborted")
        {
            await CompleteAsync(ticketId, Column.Testing, revision, runId, outcome).ConfigureAwait(false);
        }
    }

    private static (string Status, StepOutcome Outcome) Judge(List<CommandRun> runs, bool cancelled, bool configChanged, string? fpStart, string? fpEnd)
    {
        if (cancelled)
        {
            return ("aborted", new StepOutcome(OutcomeKind.Interrupted, WorkflowReasons.Cancelled, "Verification was stopped."));
        }

        if (configChanged)
        {
            return ("stale", new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.VerificationStale,
                "The verification commands changed while the tests ran. Run the tests again."));
        }

        if (runs.FirstOrDefault(r => r.SpawnError is not null) is { } broken)
        {
            return ("blocked", new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.VerificationError, $"{broken.Command.Name} could not run: {broken.SpawnError}"));
        }

        if (runs.FirstOrDefault(r => r.TimedOut && r.Command.Required) is { } slow)
        {
            return ("blocked", new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.VerificationError,
                $"{slow.Command.Name} timed out after {slow.Command.TimeoutSeconds} s."));
        }

        if (fpStart is null || fpEnd is null)
        {
            return ("blocked", new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.VerificationError, "The workspace fingerprint could not be computed."));
        }

        // D6: a test run only counts for the code it saw from start to end (e.g. a test that rewrites files, or a manual edit meanwhile).
        if (fpStart != fpEnd)
        {
            return ("stale", new StepOutcome(OutcomeKind.Blocked, WorkflowReasons.VerificationStale,
                "Files changed while the tests ran, so the result does not describe the code. Run the tests again."));
        }

        var failed = runs.Where(r => r.Command.Required && r.ExitCode != 0).ToList();
        if (failed.Count > 0)
        {
            return ("failed", new StepOutcome(OutcomeKind.Rejected, WorkflowReasons.TestsFailed, Feedback(failed)));
        }

        return ("passed", new StepOutcome(OutcomeKind.Passed, null, "All required verification commands passed."));
    }

    /// <summary>D10: the failing output, trimmed, goes back to Implement as the thing to fix.</summary>
    private static string Feedback(List<CommandRun> failed)
    {
        var b = new StringBuilder("These verification commands failed:\n");
        foreach (var r in failed)
        {
            b.Append("- ").Append(r.Command.Name).Append(" (`").Append(r.Command.Command).Append("`) exited with ").Append(r.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "no code").AppendLine();
            var tail = r.Output.Length > FeedbackTailPerCommand ? r.Output[^FeedbackTailPerCommand..] : r.Output;
            b.AppendLine("```").AppendLine(tail).AppendLine("```");
        }

        return b.ToString();
    }

    /// <summary>D34: downloads the browsers that the project's own Playwright misses. True when the command is worth another run.</summary>
    private async Task<bool> InstallBrowsersAsync(string workspace, CommandRun run, CancellationToken ct)
    {
        if (run is not { ExitCode: not null and not 0 } || !TestFailureRules.MissesPlaywrightBrowser(run.Output)
            || !KanbanShift.Infrastructure.Security.PathContainment.TryResolveInsideRoot(workspace, run.Command.Cwd.Length == 0 ? "." : run.Command.Cwd,
                out var directory, allowRoot: true)
            || PlaywrightBrowserSetup.InstallCommand(run.Output, workspace, directory, bundledTools.Node) is not { } install
            || !hookPolicy.CanRun(install, workspace))
        {
            return false;
        }

        var installed = await RunCommandAsync(workspace, run.Command with { Name = "Playwright browsers", TimeoutSeconds = BrowserInstallSeconds },
            new PreparedTestCommand(install, null, ""), ct).ConfigureAwait(false);
        if (installed.ExitCode != 0)
        {
            log.LogWarning("The Playwright browsers could not be installed: {Output}", installed.SpawnError ?? installed.Output);
        }

        return installed.ExitCode == 0;
    }

    private void DeleteEvidence(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "The evidence of the first run could not be deleted.");
        }
    }

    private async Task<CommandRun> RunCommandAsync(string workspace, VerificationCommandDto command, PreparedTestCommand prepared, CancellationToken ct)
    {
        var targetCwd = command.Cwd.Length == 0 ? "." : command.Cwd;
        if (!KanbanShift.Infrastructure.Security.PathContainment.TryResolveInsideRoot(workspace, targetCwd, out var cwd, allowRoot: true)
            || !Directory.Exists(cwd))
        {
            return new CommandRun(command, null, false, 0, "", $"The working folder {command.Cwd} does not exist in the workspace.");
        }

        var output = new BoundedOutput(OutputHead, OutputTail);
        var watch = Stopwatch.StartNew();
        ManagedProcess process;
        try
        {
            process = await launcher.StartAsync(CommandShell.Spec(prepared.CommandLine, cwd, "verification", prepared.Environment, redirectStdin: false), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new CommandRun(command, null, false, 0, "", redactor.Redact(ex.Message));
        }

        await using (process)
        {
            var stdout = PumpAsync(process.Process.StandardOutput, output);
            var stderr = PumpAsync(process.Process.StandardError, output);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
            var timedOut = false;
            try
            {
                await process.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = !ct.IsCancellationRequested;
                await process.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }

            try
            {
                // A grandchild that inherited the pipes can keep them open after the shell exits; do not wait for it forever.
                await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                output.Append("\n[KanbanShift stopped reading output: a child process kept it open.]");
            }

            int? exit = timedOut || ct.IsCancellationRequested ? null : process.Process.ExitCode;
            log.LogInformation("Verification {Name} exited {Exit} in {Ms} ms.", command.Name, exit, watch.ElapsedMilliseconds);
            return new CommandRun(command, exit, timedOut, watch.ElapsedMilliseconds, redactor.Redact(output.ToString()), null);
        }
    }

    private static async Task PumpAsync(StreamReader reader, BoundedOutput output)
    {
        var buffer = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                output.Append(buffer.AsSpan(0, n));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Process killed: keep what was read.
        }
    }

    private void CancelVerification(string ticketId)
    {
        CancelTriage(ticketId);
        if (_verifications.TryGetValue(ticketId, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }
    }

    /// <summary>Keeps the first <c>head</c> and last <c>tail</c> characters of a long output (test logs can be huge).</summary>
    private sealed class BoundedOutput(int head, int tail)
    {
        private readonly StringBuilder _head = new();
        private readonly StringBuilder _tail = new();
        private readonly Lock _lock = new();
        private long _dropped;

        public void Append(ReadOnlySpan<char> text)
        {
            lock (_lock)
            {
                var room = head - _head.Length;
                if (room > 0)
                {
                    var take = Math.Min(room, text.Length);
                    _head.Append(text[..take]);
                    text = text[take..];
                }

                _tail.Append(text);
                if (_tail.Length > tail)
                {
                    var cut = _tail.Length - tail;
                    _dropped += cut;
                    _tail.Remove(0, cut);
                }
            }
        }

        public override string ToString()
        {
            lock (_lock)
            {
                return _dropped == 0 ? _head.ToString() + _tail : $"{_head}\n[… {_dropped} characters omitted by KanbanShift …]\n{_tail}";
            }
        }
    }
}
