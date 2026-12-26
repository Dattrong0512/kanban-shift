using System.Text;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Git.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

/// <summary>
/// D35 test protection: existing tests that were changed, renamed or deleted need the user's approval before the tests run. An approval is
/// bound to exactly one set of changes and is checked again in the transaction that moves a ticket to Done.
/// </summary>
internal sealed partial class WorkflowEngine
{
    private const int RejectedPatchBudget = 2_800;

    /// <summary>The state of existing tests at one fingerprint. <paramref name="Hash"/> is null when there is nothing to approve.</summary>
    private sealed record TestProtection(string Status, string Fingerprint, string? RowBaseSha, string? BaseSha, string? Hash, IReadOnlyList<TestFileChange> Files);

    private sealed record ApprovalRow(string Source, string Files_Json);

    /// <summary>Runs Git, so never call it inside a write transaction.</summary>
    private async Task<TestProtection> ReadTestProtectionAsync(Row row, string fingerprint, bool patches = false, CancellationToken ct = default)
    {
        if (!(await GetWorkflowSettingsAsync(row.Project_Id, ct).ConfigureAwait(false)).ProtectTests)
        {
            return new TestProtection(TestProtectionStatus.Off, fingerprint, row.Base_Sha, null, null, []);
        }

        if (row.Base_Sha is { Length: > 0 } baseSha && row.Workspace_Path is { } path)
        {
            try
            {
                var baseBranch = string.Equals(row.Base_Branch, row.Branch, StringComparison.Ordinal) ? null : row.Base_Branch;
                var changes = await workspaces.TestChangesAsync(path, new TestChangesRequest(baseSha, baseBranch, fingerprint), patches, ct).ConfigureAwait(false);
                return changes.Files.Count == 0
                    ? new TestProtection(TestProtectionStatus.Clean, fingerprint, row.Base_Sha, changes.BaseSha, null, [])
                    : new TestProtection(TestProtectionStatus.NeedsApproval, fingerprint, row.Base_Sha, changes.BaseSha, changes.Hash, changes.Files);
            }
            catch (WorkspaceException ex)
            {
                log.LogWarning("Test changes of ticket {Ticket} could not be read: {Code}", row.Ticket_Id, ex.Code);
            }
        }

        // Tickets from before 0038 have no recorded base. Unknown is never safe: the user confirms it for exactly this code.
        return new TestProtection(TestProtectionStatus.Unknown, fingerprint, row.Base_Sha, null, "unknown:" + fingerprint, []);
    }

    private static Task<ApprovalRow?> FindTestApprovalAsync(SqliteConnection c, SqliteTransaction? tx, string ticketId, string hash) =>
        c.QueryFirstOrDefaultAsync<ApprovalRow?>(new CommandDefinition(
            """
            SELECT source, files_json FROM test_change_approvals
            WHERE ticket_id = @ticketId AND kind = 'changes' AND hash = @hash ORDER BY created_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId,
                hash,
            }, tx));

    private Task<int> SaveTestApprovalAsync(SqliteConnection c, SqliteTransaction tx, Row row, string kind, string source, string? hash, string filesJson) =>
        c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO test_change_approvals(id, ticket_id, kind, source, hash, files_json, revision, created_at)
            VALUES (@id, @ticketId, @kind, @source, @hash, @files, @revision, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                ticketId = row.Ticket_Id,
                kind,
                source,
                hash,
                files = filesJson,
                revision = row.Revision,
                now = Now(),
            }, tx));

    /// <summary>
    /// The built-in BeforeTesting check. It runs after the user's own hooks, on the exact code the tests will see. Returns true when the
    /// ticket stopped and waits for the user.
    /// </summary>
    private async Task<bool> StopForTestChangesAsync(Row row, int revision, string fingerprint, CancellationToken ct)
    {
        var protection = await ReadTestProtectionAsync(row, fingerprint, ct: ct).ConfigureAwait(false);
        if (protection.Status == TestProtectionStatus.Off)
        {
            return false;
        }

        var approved = await db.WriteAsync(async (c, tx) =>
        {
            var accepted = protection.Hash is null
                           || await FindTestApprovalAsync(c, tx, row.Ticket_Id, protection.Hash).ConfigureAwait(false) is not null
                           || await AcceptAllowedUpdateAsync(c, tx, row, protection).ConfigureAwait(false);

            // A permission to update a test covers one Implement run, whatever that run did with it.
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE test_change_approvals SET used_at = @now WHERE ticket_id = @ticketId AND kind = 'files' AND used_at IS NULL", new
                {
                    ticketId = row.Ticket_Id,
                    now = Now(),
                }, tx)).ConfigureAwait(false);
            return accepted;
        }, ct).ConfigureAwait(false);
        var detail = DescribeTestChanges(protection);
        await automation.RecordBuiltInHookAsync(BuiltInHooks.ProtectTests, new AutomationContext(row.Project_Id, row.Ticket_Id, row.Workspace_Path!, row.Col),
            approved, approved && protection.Hash is not null ? "Approved. " + detail : detail, ct).ConfigureAwait(false);
        if (approved)
        {
            return false;
        }

        await CompleteAsync(row.Ticket_Id, Column.Testing, revision, null,
            new StepOutcome(OutcomeKind.NeedsDecision, WorkflowReasons.TestProtection, detail)).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The user already said that an outdated test may change, so the resulting edit is not asked about again. Only plain edits of the
    /// allowed files count; everything else must be part of the last approved set, unchanged. The Verification tab still shows the final diff.
    /// </summary>
    private async Task<bool> AcceptAllowedUpdateAsync(SqliteConnection c, SqliteTransaction tx, Row row, TestProtection protection)
    {
        var allowed = (await c.QueryAsync<string>(new CommandDefinition(
                "SELECT files_json FROM test_change_approvals WHERE ticket_id = @ticketId AND kind = 'files' AND used_at IS NULL AND revision = @revision", new
                {
                    ticketId = row.Ticket_Id,
                    revision = row.Revision,
                }, tx)).ConfigureAwait(false))
            .SelectMany(Parse<List<string>>)
            .Select(f => f.Replace('\\', '/').TrimStart('/'))
            .Where(f => f.Length > 0)
            .ToList();
        if (allowed.Count == 0 || protection.Files.Count == 0)
        {
            return false;
        }

        var last = await c.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT files_json FROM test_change_approvals WHERE ticket_id = @ticketId AND kind = 'changes' ORDER BY created_at DESC, rowid DESC LIMIT 1", new
            {
                ticketId = row.Ticket_Id,
            }, tx)).ConfigureAwait(false);
        var before = last is null ? [] : Parse<List<TestFileChange>>(last);
        var covered = protection.Files.All(file => before.Contains(file)
                                                   || (file is { Status: "modified", Mode: null } && allowed.Any(a => IsSameFile(file.Path, a))));
        if (!covered)
        {
            return false;
        }

        await SaveTestApprovalAsync(c, tx, row, "changes", "testUpdate", protection.Hash, StepContracts.Json(protection.Files)).ConfigureAwait(false);
        return true;
    }

    /// <summary>A report names a file relative to the workspace, to the command's folder, or in full; Git names it relative to the workspace.</summary>
    internal static bool IsSameFile(string gitPath, string reported) =>
        string.Equals(gitPath, reported, StringComparison.OrdinalIgnoreCase)
        || gitPath.EndsWith("/" + reported, StringComparison.OrdinalIgnoreCase)
        || (Path.IsPathRooted(reported) && reported.EndsWith("/" + gitPath, StringComparison.OrdinalIgnoreCase));

    private static string DescribeTestChanges(TestProtection protection)
    {
        if (protection.Status == TestProtectionStatus.Unknown)
        {
            return "KanbanShift does not know where this ticket started, so it cannot tell whether existing tests changed. Check them, then decide.";
        }

        if (protection.Files.Count == 0)
        {
            return "No existing test changed.";
        }

        var names = string.Join(", ", protection.Files.Take(3).Select(f => $"{f.OldPath ?? f.Path} ({f.Status})"));
        var more = protection.Files.Count > 3 ? $" and {protection.Files.Count - 3} more" : "";
        return $"Existing tests or test settings changed: {names}{more}.";
    }

    /// <summary>D35: why this code may not become Done, or null. Compares only stored values, so it is safe inside the transaction.</summary>
    private static async Task<string?> TestProtectionProblemInTxAsync(SqliteConnection c, SqliteTransaction tx, Row row, TestProtection? protection, string? fingerprint)
    {
        if (protection is null || protection.Fingerprint != fingerprint || protection.RowBaseSha != row.Base_Sha)
        {
            return "KanbanShift could not check the existing tests for this code.";
        }

        return protection.Hash is null || await FindTestApprovalAsync(c, tx, row.Ticket_Id, protection.Hash).ConfigureAwait(false) is not null
            ? null
            : DescribeTestChanges(protection);
    }

    public async Task<TestChangesDto> GetTestChangesAsync(string ticketId, CancellationToken ct = default)
    {
        var (_, protection) = await CurrentTestProtectionAsync(ticketId, patches: true, ct).ConfigureAwait(false);
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var approval = protection.Hash is null ? null : await FindTestApprovalAsync(c, null, ticketId, protection.Hash).ConfigureAwait(false);
        return new TestChangesDto(approval is null ? protection.Status : TestProtectionStatus.Approved, protection.BaseSha, protection.Hash,
            [.. protection.Files.Select(f => f with { Patch = f.Patch is null ? null : redactor.Redact(f.Patch) })], approval?.Source);
    }

    /// <summary>Approves exactly the changes the user saw and runs the tests. The run checks the workspace again.</summary>
    public async Task<WorkflowDto> ApproveTestChangesAsync(string ticketId, string? hash, CancellationToken ct = default)
    {
        var (row, protection) = await CurrentTestProtectionAsync(ticketId, patches: false, ct).ConfigureAwait(false);
        if (protection.Hash is null || protection.Hash != hash)
        {
            throw new WorkflowException("test_changes_changed", "The tests changed since you opened this. Read the current changes, then decide.");
        }

        await ExecuteAsync(ticketId, new ApproveTestChangesCommand(), "approveTestChanges", "user", async (c, tx, current) =>
        {
            RequireSameRevision(row, current);
            await SaveTestApprovalAsync(c, tx, current, "changes", "user", hash, StepContracts.Json(protection.Files)).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    /// <summary>The user refused the changes: the agent restores the tests and fixes the code instead.</summary>
    public async Task<WorkflowDto> RejectTestChangesAsync(string ticketId, string? hash, CancellationToken ct = default)
    {
        var (row, protection) = await CurrentTestProtectionAsync(ticketId, patches: true, ct).ConfigureAwait(false);
        if (row.Reason != WorkflowReasons.TestProtection)
        {
            throw new WorkflowException("not_awaiting_test_changes", "This ticket is not waiting for a decision about changed tests.");
        }

        if (protection.Files.Count == 0 || protection.Hash != hash)
        {
            throw new WorkflowException("test_changes_changed", "The tests changed since you opened this. Read the current changes, then decide.");
        }

        await ExecuteAsync(ticketId, new FixTestsCommand(redactor.Redact(RejectedNote(protection))), "rejectTestChanges", "user", (_, _, current) =>
        {
            RequireSameRevision(row, current);
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        return (await GetAsync(ticketId, ct).ConfigureAwait(false))!;
    }

    private static string RejectedNote(TestProtection protection)
    {
        var note = new StringBuilder("The user did not accept these changes to existing tests. Restore each file exactly as it was, then fix the code so that the "
                                     + "original tests pass. The original is in commit ");
        note.Append(protection.BaseSha).AppendLine(" (read it with git show <commit>:<path>).");
        foreach (var file in protection.Files.Take(20))
        {
            note.Append("- ").Append(file.OldPath ?? file.Path).Append(": ").Append(file.Status)
                .AppendLine(file.OldPath is null ? "" : " to " + file.Path);
        }

        var patches = string.Join('\n', protection.Files.Select(f => f.Patch).Where(p => p is not null));
        return note.AppendLine("The changes to undo:").Append(TestRuns.TestNotes.Cut(patches, RejectedPatchBudget)).ToString();
    }

    private async Task<(Row Row, TestProtection Protection)> CurrentTestProtectionAsync(string ticketId, bool patches, CancellationToken ct)
    {
        var row = await ReadRowAsync(ticketId, ct).ConfigureAwait(false);
        if (row?.Workspace_Path is not { } path || row.Reason == "ticketRemoved")
        {
            throw new WorkflowException("not_started", "This ticket has no workspace yet.");
        }

        var fingerprint = await TryFingerprintAsync(path, ct).ConfigureAwait(false)
                          ?? throw new WorkflowException("workspace_missing", "KanbanShift could not read the ticket's workspace.");
        return (row, await ReadTestProtectionAsync(row, fingerprint, patches, ct).ConfigureAwait(false));
    }

    private static void RequireSameRevision(Row read, Row current)
    {
        if (read.Revision != current.Revision || read.Base_Sha != current.Base_Sha)
        {
            throw new WorkflowException("test_changes_changed", "The ticket moved on since you opened this. Read the current state, then decide.");
        }
    }
}
