using Dapper;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow;

/// <summary>D7 manual-change detection and the test-evidence half of the Final Code Review gate (D11, D27).</summary>
internal sealed partial class WorkflowEngine
{
    private sealed record TestEvidence(string Status, long Revision, long Ticket_Version, string Config_Hash, string? Fingerprint_End);

    /// <summary>
    /// Called by <see cref="ManualChangeWatcher"/> after files changed in a verified ticket's workspace. Only a real content change
    /// (fingerprint ≠ the last tested/reviewed one) counts; the decider ignores it while tests run or when already waiting for the user.
    /// </summary>
    internal async Task CheckManualChangesAsync(string ticketId)
    {
        var row = await ReadRowAsync(ticketId, default).ConfigureAwait(false);
        if (row?.Workspace_Path is not { } path || row.Col is not ("testing" or "codeReview" or "done"))
        {
            return;
        }

        if (row.State is { Column: Column.Testing, Substate: Contracts.Substate.AwaitingUser, Reason: WorkflowReasons.ManualChanges })
        {
            await CheckRevertAsync(ticketId, row, path).ConfigureAwait(false);
            return;
        }

        if (row.State is { Column: Column.Testing, Substate: Contracts.Substate.Running or Contracts.Substate.AwaitingUser })
        {
            return;
        }

        string? baseline;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            baseline = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                """
                SELECT fp FROM (
                    SELECT fingerprint_end AS fp, COALESCE(ended_at, started_at) AS at FROM test_results
                    WHERE ticket_id = @ticketId AND fingerprint_end IS NOT NULL
                    UNION ALL
                    SELECT fingerprint_end, created_at FROM review_results
                    WHERE ticket_id = @ticketId AND kind = 'code' AND fingerprint_end IS NOT NULL
                ) ORDER BY at DESC LIMIT 1
                """, new
                {
                    ticketId,
                })).ConfigureAwait(false);
        }

        if (baseline is null)
        {
            return; // Nothing verified yet: there is nothing to invalidate.
        }

        var current = await TryFingerprintAsync(path).ConfigureAwait(false);
        if (current is null || current == baseline)
        {
            return;
        }

        try
        {
            await ExecuteAsync(ticketId, new ManualChangesCommand(), "manualChanges", "system", null, default).ConfigureAwait(false);
            log.LogInformation("Manual changes detected in the workspace of ticket {Ticket}.", ticketId);
        }
        catch (WorkflowException ex)
        {
            log.LogDebug("Manual changes of ticket {Ticket} not applied: {Code}", ticketId, ex.Code);
        }
    }

    private sealed record StaleResult(string Id, string? Fingerprint_End);

    /// <summary>
    /// D7 revert: the manual edit was undone and the workspace is back to exactly the code whose tests and code review passed in this
    /// revision. Those results describe the code again: restore them and the ticket returns to Done.
    /// </summary>
    private async Task CheckRevertAsync(string ticketId, Row row, string path)
    {
        StaleResult? test;
        StaleResult? review;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            test = await c.QueryFirstOrDefaultAsync<StaleResult>(new CommandDefinition(
                """
                SELECT id, fingerprint_end FROM test_results WHERE ticket_id = @ticketId AND revision = @revision
                ORDER BY started_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    ticketId,
                    revision = row.Revision,
                })).ConfigureAwait(false);
            review = await c.QueryFirstOrDefaultAsync<StaleResult>(new CommandDefinition(
                """
                SELECT id, fingerprint_end FROM review_results WHERE ticket_id = @ticketId AND kind = 'code' AND revision = @revision
                    AND effective = 'stale' AND gate_problems_json = '[]'
                ORDER BY created_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    ticketId,
                    revision = row.Revision,
                })).ConfigureAwait(false);
        }

        if (test?.Fingerprint_End is null || review is null || test.Fingerprint_End != review.Fingerprint_End)
        {
            return;
        }

        var current = await TryFingerprintAsync(path).ConfigureAwait(false);
        if (current != test.Fingerprint_End)
        {
            return;
        }

        try
        {
            await ExecuteAsync(ticketId, new ManualRevertCommand(), "manualRevert", "system", async (c, tx, _) =>
            {
                await c.ExecuteAsync(new CommandDefinition("UPDATE test_results SET status = 'passed' WHERE id = @id AND status = 'stale'", new
                {
                    id = test.Id,
                }, tx)).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition("UPDATE review_results SET effective = 'passed' WHERE id = @id AND effective = 'stale'", new
                {
                    id = review.Id,
                }, tx)).ConfigureAwait(false);
            }, default).ConfigureAwait(false);
            log.LogInformation("Manual changes of ticket {Ticket} were reverted; earlier results restored.", ticketId);
        }
        catch (WorkflowException ex)
        {
            log.LogDebug("Revert of ticket {Ticket} not applied: {Code}", ticketId, ex.Code);
        }
    }

    /// <summary>
    /// D27: a code review only counts on top of a passing KanbanShift test run of the same revision and ticket version, with the
    /// same verification config, on exactly the code the review saw. Returns the first problem, or null.
    /// </summary>
    private async Task<string?> TestEvidenceProblemAsync(StepRow run, string projectId, string reviewedFingerprint)
    {
        TestEvidence? test;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            test = await c.QueryFirstOrDefaultAsync<TestEvidence>(new CommandDefinition(
                """
                SELECT status, revision, ticket_version, config_hash, fingerprint_end FROM test_results
                WHERE ticket_id = @ticketId ORDER BY started_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    ticketId = run.Ticket_Id,
                })).ConfigureAwait(false);
        }

        if (test is null || test.Status != "passed")
        {
            return "There is no passing test run for this code.";
        }

        if (test.Revision != run.Revision || test.Ticket_Version != run.Ticket_Version)
        {
            return "The last passing test run belongs to an older revision of this ticket.";
        }

        var approved = await verification.ListAsync(projectId, approvedOnly: true).ConfigureAwait(false);
        if (VerificationCommands.ConfigHash(approved) != test.Config_Hash)
        {
            return "The verification commands changed after the tests ran.";
        }

        if (test.Fingerprint_End != reviewedFingerprint)
        {
            return "The code changed after the tests passed.";
        }

        return null;
    }
}
