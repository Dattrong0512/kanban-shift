using Dapper;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>D7 manual-change detection and the test-evidence half of the Final Code Review gate (D11, D27).</summary>
internal sealed partial class WorkflowEngine
{
    private sealed record TestEvidence(
        string Id,
        string Status,
        long Revision,
        long Ticket_Version,
        string Config_Hash,
        string? Fingerprint_Start,
        string? Fingerprint_End);

    private sealed record ReviewEvidence(
        string Id,
        long Revision,
        long Ticket_Version,
        long? Plan_Version,
        string Effective,
        string? Fingerprint_Start,
        string? Fingerprint_End,
        string Gate_Problems_Json);

    private sealed record CheckedContent(string? Fingerprint_Start, string Fingerprint_End);

    /// <summary>
    /// Called by <see cref="ManualChangeWatcher"/> after files changed in a verified ticket's workspace. Only a real content change
    /// (fingerprint ≠ the last tested/reviewed one) counts; the decider ignores it while tests run or when already waiting for the user.
    /// </summary>
    internal async Task CheckManualChangesAsync(string ticketId)
    {
        var initial = await ReadRowAsync(ticketId, default).ConfigureAwait(false);
        if (initial?.Workspace_Path is null || initial.Col is not ("testing" or "codeReview" or "done"))
        {
            return;
        }

        // Match StartTicketAsync's lock order so another Local Branch start cannot switch branches mid-check.
        using var repoLockReference = initial.Workspace_Mode == "localBranch"
            ? _locks.Rent("repo:" + initial.Project_Id)
            : null;
        var repoLock = repoLockReference?.Value;
        if (repoLock is not null)
        {
            await repoLock.WaitAsync().ConfigureAwait(false);
        }

        try
        {
            var row = await ReadRowAsync(ticketId, default).ConfigureAwait(false);
            if (row?.Workspace_Path is not { } path || row.Col is not ("testing" or "codeReview" or "done"))
            {
                return;
            }

            if (!await IsWorkspaceOnTicketBranchAsync(row, path).ConfigureAwait(false))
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

            var baseline = (await LastCheckedContentAsync(ticketId, default).ConfigureAwait(false))?.Fingerprint_End;
            if (baseline is null)
            {
                return; // Nothing verified yet: there is nothing to invalidate.
            }

            var current = await TryFingerprintAsync(path).ConfigureAwait(false);
            if (current is null || current == baseline)
            {
                return;
            }

            if (!await IsWorkspaceOnTicketBranchAsync(row, path).ConfigureAwait(false))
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
        finally
        {
            repoLock?.Release();
        }
    }

    /// <summary>
    /// The workspace content of the latest test run or code review. The two differ when files changed while it ran.
    /// At the same time the test run counts: it comes after the review whose findings it checks.
    /// </summary>
    private async Task<CheckedContent?> LastCheckedContentAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<CheckedContent>(new CommandDefinition(
            """
            SELECT fingerprint_start, fingerprint_end FROM (
                SELECT fingerprint_start, fingerprint_end, COALESCE(ended_at, started_at) AS at, 1 AS tests, rowid AS nr FROM test_results
                WHERE ticket_id = @ticketId AND fingerprint_end IS NOT NULL
                UNION ALL
                SELECT fingerprint_start, fingerprint_end, created_at, 0, rowid FROM review_results
                WHERE ticket_id = @ticketId AND kind = 'code' AND fingerprint_end IS NOT NULL
            ) ORDER BY at DESC, tests DESC, nr DESC LIMIT 1
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    internal async Task<bool> IsWorkspaceOnTicketBranchAsync(Row row, string path, CancellationToken ct = default)
    {
        if (!Directory.Exists(path))
        {
            return false;
        }

        var project = await projects.GetAsync(row.Project_Id, ct).ConfigureAwait(false);
        if (project is not null)
        {
            var expectedGit = ManualChangeWatcher.GitCommonDir(project.RepoPath);
            var actualGit = ManualChangeWatcher.GitCommonDir(path);
            if (expectedGit is not null && !string.Equals(expectedGit, actualGit, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (string.IsNullOrEmpty(row.Branch))
        {
            return true;
        }

        try
        {
            var tree = await workspaces.StatusAsync(path, ct).ConfigureAwait(false);
            return !tree.Detached && string.Equals(tree.Branch, row.Branch, StringComparison.Ordinal);
        }
        catch (WorkspaceException ex)
        {
            log.LogDebug("Workspace branch check skipped for ticket {Ticket}: {Code}", row.Ticket_Id, ex.Code);
            return false;
        }
    }

    /// <summary>
    /// D7 revert: the manual edit was undone and the workspace is back to exactly the code whose tests and code review passed in this
    /// revision with the current ticket version, approved plan and verification configuration. Restore them and return to Done.
    /// </summary>
    private async Task CheckRevertAsync(string ticketId, Row row, string path)
    {
        var ticket = await tickets.GetAsync(ticketId).ConfigureAwait(false);
        if (ticket is null)
        {
            return;
        }

        var ac = await ReadAcAsync(ticketId, confirmedOnly: true).ConfigureAwait(false);
        if (ac is null || ac.Items.Count == 0 || ac.TicketVersion != ticket.Version)
        {
            return;
        }

        var plan = await ReadPlanAsync(ticketId, null).ConfigureAwait(false);
        if (plan is not { Status: "approved" } || plan.TicketVersion != ticket.Version)
        {
            return;
        }

        var approved = await verification.ListAsync(row.Project_Id, approvedOnly: true).ConfigureAwait(false);
        var currentConfigHash = VerificationCommands.ConfigHash(approved);

        TestEvidence? test;
        ReviewEvidence? review;
        await using (var c = await db.OpenReadAsync().ConfigureAwait(false))
        {
            test = await c.QueryFirstOrDefaultAsync<TestEvidence>(new CommandDefinition(
                """
                SELECT id, status, revision, ticket_version, config_hash, fingerprint_start, fingerprint_end
                FROM test_results
                WHERE ticket_id = @ticketId
                ORDER BY started_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    ticketId,
                })).ConfigureAwait(false);
            review = await c.QueryFirstOrDefaultAsync<ReviewEvidence>(new CommandDefinition(
                """
                SELECT id, revision, ticket_version, plan_version, effective, fingerprint_start, fingerprint_end, gate_problems_json
                FROM review_results
                WHERE ticket_id = @ticketId AND kind = 'code'
                ORDER BY created_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    ticketId,
                })).ConfigureAwait(false);
        }

        var current = await TryFingerprintAsync(path).ConfigureAwait(false);
        if (current is null || !await IsWorkspaceOnTicketBranchAsync(row, path).ConfigureAwait(false))
        {
            return;
        }

        if (TestEvidenceProblem(test, "stale", row.Revision, ticket.Version, approved.Count, currentConfigHash, current) is not null)
        {
            return;
        }

        if (review is null || review.Effective != "stale" || review.Revision != row.Revision || review.Ticket_Version != ticket.Version
            || review.Plan_Version != plan.Version || review.Gate_Problems_Json != "[]"
            || review.Fingerprint_Start is null || review.Fingerprint_End is null
            || review.Fingerprint_Start != review.Fingerprint_End || review.Fingerprint_End != current)
        {
            return;
        }

        // The ticket may have waited for the formal verification when the files changed. Then it goes on waiting for it.
        var proof = await FormalProblemAsync(ticketId).ConfigureAwait(false);
        var protection = await ReadTestProtectionAsync(row, current).ConfigureAwait(false);
        try
        {
            var decision = await ExecuteAsync(ticketId, new ManualRevertCommand(proof), "manualRevert", "system", null, default,
                afterDecide: async (c, tx, currentRow, _) =>
                {
                    // D35: a restored result must not bring back test changes that nobody approved.
                    if (currentRow.Revision != row.Revision
                        || await TestProtectionProblemInTxAsync(c, tx, currentRow, protection, current).ConfigureAwait(false) is not null)
                    {
                        return false;
                    }

                    var approvedNow = await VerificationCommands.ListAsync(c, tx, currentRow.Project_Id, approvedOnly: true).ConfigureAwait(false);
                    if (approvedNow.Count == 0)
                    {
                        return false;
                    }

                    var configHashNow = VerificationCommands.ConfigHash(approvedNow);

                    var latestTestId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "SELECT id FROM test_results WHERE ticket_id = @ticketId ORDER BY started_at DESC, rowid DESC LIMIT 1", new
                        {
                            ticketId,
                        }, tx)).ConfigureAwait(false);
                    var latestReviewId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "SELECT id FROM review_results WHERE ticket_id = @ticketId AND kind = 'code' ORDER BY created_at DESC, rowid DESC LIMIT 1", new
                        {
                            ticketId,
                        }, tx)).ConfigureAwait(false);
                    if (latestTestId != test!.Id || latestReviewId != review.Id)
                    {
                        return false;
                    }

                    var testUpdated = await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE test_results SET status = 'passed'
                        WHERE id = @id AND ticket_id = @ticketId AND revision = @revision AND ticket_version = @ticketVersion
                            AND config_hash = @configHash AND fingerprint_start = @fp AND fingerprint_end = @fp AND status = 'stale'
                        """, new
                        {
                            id = test.Id,
                            ticketId,
                            revision = row.Revision,
                            ticketVersion = ticket.Version,
                            configHash = configHashNow,
                            fp = current,
                        }, tx)).ConfigureAwait(false);
                    var reviewUpdated = await c.ExecuteAsync(new CommandDefinition(
                        """
                        UPDATE review_results SET effective = 'passed'
                        WHERE id = @id AND ticket_id = @ticketId AND kind = 'code' AND revision = @revision
                            AND ticket_version = @ticketVersion AND plan_version = @planVersion
                            AND fingerprint_start = @fp AND fingerprint_end = @fp AND effective = 'stale' AND gate_problems_json = '[]'
                        """, new
                        {
                            id = review.Id,
                            ticketId,
                            revision = row.Revision,
                            ticketVersion = ticket.Version,
                            planVersion = plan.Version,
                            fp = current,
                        }, tx)).ConfigureAwait(false);
                    return testUpdated == 1 && reviewUpdated == 1;
                }).ConfigureAwait(false);
            if (decision.Changed)
            {
                log.LogInformation("Manual changes of ticket {Ticket} were reverted; earlier results restored.", ticketId);
                if (proof is not null)
                {
                    Track(Task.Run(() => StartFormalAsync(ticketId)));
                }
            }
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
                SELECT id, status, revision, ticket_version, config_hash, fingerprint_start, fingerprint_end FROM test_results
                WHERE ticket_id = @ticketId ORDER BY started_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    ticketId = run.Ticket_Id,
                })).ConfigureAwait(false);
        }

        var approved = await verification.ListAsync(projectId, approvedOnly: true).ConfigureAwait(false);
        return TestEvidenceProblem(test, "passed", run.Revision, run.Ticket_Version, approved.Count, VerificationCommands.ConfigHash(approved),
            reviewedFingerprint);
    }

    private static async Task<string?> FinalCodeReviewEvidenceProblemInTxAsync(SqliteConnection c, SqliteTransaction tx, Row row, int revision, string? runId)
    {
        var approved = await VerificationCommands.ListAsync(c, tx, row.Project_Id, approvedOnly: true).ConfigureAwait(false);
        var currentConfigHash = VerificationCommands.ConfigHash(approved);
        var test = await c.QueryFirstOrDefaultAsync<TestEvidence>(new CommandDefinition(
            """
            SELECT id, status, revision, ticket_version, config_hash, fingerprint_start, fingerprint_end
            FROM test_results
            WHERE ticket_id = @ticketId
            ORDER BY started_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId = row.Ticket_Id,
            }, tx)).ConfigureAwait(false);

        if (runId is not null)
        {
            var review = await c.QueryFirstOrDefaultAsync<ReviewEvidence>(new CommandDefinition(
                """
                SELECT id, revision, ticket_version, plan_version, effective, fingerprint_start, fingerprint_end, gate_problems_json
                FROM review_results
                WHERE step_run_id = @runId AND kind = 'code' AND effective = 'passed'
                ORDER BY created_at DESC, rowid DESC LIMIT 1
                """, new
                {
                    runId,
                }, tx)).ConfigureAwait(false);
            if (review is null)
            {
                return "There is no valid passing code review for this run.";
            }

            if (review.Fingerprint_Start is null || review.Fingerprint_End is null || review.Fingerprint_Start != review.Fingerprint_End)
            {
                return "The workspace changed while the review ran.";
            }

            if (row.State.Skipped.Has(SkippedSteps.Testing))
            {
                return null; // The user chose this, and the Done ticket says so (D26).
            }

            return TestEvidenceProblem(test, "passed", revision, review.Ticket_Version, approved.Count, currentConfigHash, review.Fingerprint_End);
        }

        return TestEvidenceProblem(test, "passed", revision, test?.Ticket_Version ?? 0, approved.Count, currentConfigHash, test?.Fingerprint_End ?? "");
    }

    private static string? TestEvidenceProblem(TestEvidence? test, string expectedStatus, long revision, long ticketVersion, int approvedCommandCount,
        string currentConfigHash, string expectedFingerprint)
    {
        if (test is null || test.Status != expectedStatus)
        {
            return "There is no passing test run for this code.";
        }

        if (test.Revision != revision || test.Ticket_Version != ticketVersion)
        {
            return "The last passing test run belongs to an older revision of this ticket.";
        }

        if (approvedCommandCount == 0 || currentConfigHash != test.Config_Hash)
        {
            return "The verification commands changed after the tests ran.";
        }

        if (test.Fingerprint_Start is null || test.Fingerprint_End is null || test.Fingerprint_Start != test.Fingerprint_End
            || test.Fingerprint_End != expectedFingerprint)
        {
            return "The code changed after the tests passed.";
        }

        return null;
    }
}
