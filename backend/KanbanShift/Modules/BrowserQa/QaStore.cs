using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.BrowserQa;

internal sealed record NewQaBug(string Title, string Severity, string? Criterion, IReadOnlyList<string> Steps, string Expected, string Actual, string? Screenshot);

/// <summary>All SQL of Browser QA. It is also the evidence manager's source for QA runs.</summary>
internal sealed class QaStore(SqliteDatabase db, OutboxSignal outbox, IEvidenceStore evidence, TimeProvider time) : IEvidenceSource
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record RunRow(string Id, string Ticket_Id, string Project_Id, string Status, string Phase, string? Code, string? Detail, string? Summary,
        string Criteria_Json, long Revision, long Actions, long Workspace_Changed, long Started_At, long? Ended_At);

    private sealed record BugRow(string Id, long Number, string Title, string Severity, string? Criterion, string Steps_Json, string Expected,
        string Actual, string? Evidence_Id);

    private sealed record FileRow(string Id, string Kind, string Name, string Label, string Relative_Path, long Size_Bytes, long? Deleted_At);

    private const string RunColumns =
        """
        SELECT id, ticket_id, project_id, status, phase, code, detail, summary, criteria_json, revision, actions, workspace_changed, started_at, ended_at
        FROM qa_runs
        """;

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    // ================================================================ settings

    public async Task<BrowserQaSettingsDto?> SettingsAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<(string Command, string Url, long Limit, long At)?>(new CommandDefinition(
            "SELECT start_command, url, time_limit_minutes, approved_at FROM qa_settings WHERE project_id = @projectId", new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is { } r ? new BrowserQaSettingsDto(r.Command, r.Url, (int)r.Limit, r.At) : null;
    }

    public Task SaveSettingsAsync(string projectId, string command, string url, int minutes, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO qa_settings(project_id, start_command, url, time_limit_minutes, approved_at)
            VALUES (@projectId, @command, @url, @minutes, @now)
            ON CONFLICT(project_id) DO UPDATE SET start_command = @command, url = @url, time_limit_minutes = @minutes, approved_at = @now
            """, new
            {
                projectId,
                command,
                url,
                minutes,
                now = Now(),
            }, tx, cancellationToken: ct)), ct);

    // ================================================================ runs

    public async Task<BrowserQaRunDto?> LatestAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var runs = (await c.QueryAsync<RunRow>(new CommandDefinition(RunColumns + " WHERE ticket_id = @ticketId ORDER BY started_at, rowid", new
        {
            ticketId,
        }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        if (runs.Count == 0)
        {
            return null;
        }

        var run = runs[^1];
        var bugs = await c.QueryAsync<BugRow>(new CommandDefinition(
            "SELECT id, number, title, severity, criterion, steps_json, expected, actual, evidence_id FROM qa_bugs WHERE run_id = @id ORDER BY number", new
            {
                id = run.Id,
            }, cancellationToken: ct)).ConfigureAwait(false);
        var files = await FilesAsync(c, run.Id, ct).ConfigureAwait(false);
        return new BrowserQaRunDto(run.Id, runs.Count, run.Status, run.Phase, run.Code, run.Detail, run.Summary,
            JsonSerializer.Deserialize<List<BrowserQaCriterionDto>>(run.Criteria_Json, Json) ?? [],
            [.. bugs.Select(b => new BrowserQaBugDto(b.Id, (int)b.Number, b.Title, b.Severity, b.Criterion,
                JsonSerializer.Deserialize<List<string>>(b.Steps_Json, Json) ?? [], b.Expected, b.Actual, b.Evidence_Id))],
            [.. files.Select(f => new BrowserQaFileDto(f.Id, f.Kind, f.Name, f.Label, f.Size_Bytes, f.Deleted_At is not null))],
            (int)run.Actions, run.Workspace_Changed != 0, (int)run.Revision, run.Started_At, run.Ended_At);
    }

    /// <summary>False when the ticket already has a run in progress.</summary>
    public async Task<bool> InsertRunAsync(ActiveQaRun run, int revision, Uri url, CancellationToken ct)
    {
        try
        {
            await db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO qa_runs(id, ticket_id, project_id, session_id, status, phase, revision, url, started_at)
                    VALUES (@RunId, @TicketId, @ProjectId, @SessionId, 'running', 'startingApp', @revision, @url, @now)
                    """, new
                    {
                        run.RunId,
                        run.TicketId,
                        run.ProjectId,
                        run.SessionId,
                        revision,
                        url = url.AbsoluteUri,
                        now = Now(),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await AppendChangedAsync(c, tx, run, "running", "startingApp").ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false;
        }

        outbox.Notify();
        return true;
    }

    public Task SetPhaseAsync(ActiveQaRun run, string phase) =>
        ChangeAsync(run, phase, "UPDATE qa_runs SET phase = @phase WHERE id = @RunId AND status = 'running'");

    public Task SaveActionsAsync(ActiveQaRun run) =>
        ChangeAsync(run, "testing", "UPDATE qa_runs SET actions = @Actions WHERE id = @RunId AND status = 'running'");

    public Task SaveResultAsync(ActiveQaRun run, string summary, IReadOnlyList<BrowserQaCriterionDto> criteria) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE qa_runs SET summary = @summary, criteria_json = @criteria, actions = @Actions WHERE id = @RunId AND status = 'running'", new
            {
                run.RunId,
                run.Actions,
                summary,
                criteria = JsonSerializer.Serialize(criteria, Json),
            }, tx)));

    public async Task FinishAsync(ActiveQaRun run, string status, string? code, string? detail, bool workspaceChanged)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            var ended = await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE qa_runs SET status = @status, phase = 'finishing', code = @code, detail = @detail, workspace_changed = @changed, actions = @Actions,
                    ended_at = @now
                WHERE id = @RunId AND status = 'running'
                """, new
                {
                    run.RunId,
                    run.Actions,
                    status,
                    code,
                    detail,
                    changed = workspaceChanged ? 1 : 0,
                    now = Now(),
                }, tx)).ConfigureAwait(false);
            if (ended > 0)
            {
                await AppendChangedAsync(c, tx, run, status, "finishing").ConfigureAwait(false);
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(EvidenceEvents.RunFinished, new
                {
                    kind = Kind,
                    runId = run.RunId,
                }, run.ProjectId, run.TicketId)).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    /// <summary>Runs of a KanbanShift process that ended. Windows already stopped their programs with the process.</summary>
    public Task<int> InterruptAllAsync(CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE qa_runs SET status = 'interrupted', code = 'interrupted', detail = 'KanbanShift closed during the run.', ended_at = @now
            WHERE status = 'running'
            """, new
            {
                now = Now(),
            }, tx, cancellationToken: ct)), ct);

    // ================================================================ bugs and files

    /// <summary>The bug's number, or null when the named screenshot does not belong to this run.</summary>
    public async Task<int?> AddBugAsync(ActiveQaRun run, NewQaBug bug)
    {
        var number = await db.WriteAsync(async (c, tx) =>
        {
            string? evidenceId = null;
            if (bug.Screenshot is not null)
            {
                evidenceId = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT id FROM qa_evidence WHERE run_id = @RunId AND name = @Screenshot AND kind = 'screenshot'", new
                    {
                        run.RunId,
                        bug.Screenshot,
                    }, tx)).ConfigureAwait(false);
                if (evidenceId is null)
                {
                    return (int?)null;
                }
            }

            var next = (int)await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COALESCE(MAX(number), 0) + 1 FROM qa_bugs WHERE run_id = @RunId", new
                {
                    run.RunId,
                }, tx)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO qa_bugs(id, run_id, number, title, severity, criterion, steps_json, expected, actual, evidence_id, created_at)
                VALUES (@id, @RunId, @next, @Title, @Severity, @Criterion, @steps, @Expected, @Actual, @evidenceId, @now)
                """, new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    run.RunId,
                    next,
                    bug.Title,
                    bug.Severity,
                    bug.Criterion,
                    steps = JsonSerializer.Serialize(bug.Steps, Json),
                    bug.Expected,
                    bug.Actual,
                    evidenceId,
                    now = Now(),
                }, tx)).ConfigureAwait(false);
            await AppendChangedAsync(c, tx, run, "running", "testing").ConfigureAwait(false);
            return next;
        }).ConfigureAwait(false);
        outbox.Notify();
        return number;
    }

    /// <summary>Criteria that a bug of this run names.</summary>
    public async Task<IReadOnlySet<string>> BrokenCriteriaAsync(string runId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return (await c.QueryAsync<string>(new CommandDefinition("SELECT DISTINCT criterion FROM qa_bugs WHERE run_id = @runId AND criterion IS NOT NULL", new
        {
            runId,
        }, cancellationToken: ct)).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
    }

    public Task AddFileAsync(ActiveQaRun run, string kind, string name, string label, string fullPath) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO qa_evidence(id, run_id, kind, name, label, relative_path, size_bytes, created_at)
            VALUES (@id, @RunId, @kind, @name, @label, @path, @size, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                run.RunId,
                kind,
                name,
                label,
                path = Path.GetRelativePath(evidence.Root, fullPath),
                size = new FileInfo(fullPath).Length,
                now = Now(),
            }, tx)));

    /// <summary>The recorded path below the evidence root and the kind, or null when the file is unknown or deleted.</summary>
    public async Task<(string Path, string Kind)?> FileAsync(string id, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<(string, string)?>(new CommandDefinition(
            "SELECT relative_path, kind FROM qa_evidence WHERE id = @id AND deleted_at IS NULL", new
            {
                id,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private static async Task<IEnumerable<FileRow>> FilesAsync(SqliteConnection c, string runId, CancellationToken ct) =>
        await c.QueryAsync<FileRow>(new CommandDefinition(
            "SELECT id, kind, name, label, relative_path, size_bytes, deleted_at FROM qa_evidence WHERE run_id = @runId ORDER BY created_at, rowid", new
            {
                runId,
            }, cancellationToken: ct)).ConfigureAwait(false);

    private async Task ChangeAsync(ActiveQaRun run, string phase, string sql)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(sql, new
            {
                run.RunId,
                run.Actions,
                phase,
            }, tx)).ConfigureAwait(false);
            await AppendChangedAsync(c, tx, run, "running", phase).ConfigureAwait(false);
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    private static Task AppendChangedAsync(SqliteConnection c, SqliteTransaction tx, ActiveQaRun run, string status, string phase) =>
        EventStore.AppendAsync(c, tx, EventEnvelope.Create(BrowserQaEvents.Changed, new
        {
            runId = run.RunId,
            status,
            phase,
        }, run.ProjectId, run.TicketId));

    // ================================================================ evidence manager

    public string Kind => "qa";

    public async Task<IReadOnlyList<EvidenceRun>> ListRunsAsync(CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<RunRow>(new CommandDefinition(RunColumns + " ORDER BY started_at, rowid", cancellationToken: ct)).ConfigureAwait(false);
        var withBugs = (await c.QueryAsync<string>(new CommandDefinition("SELECT DISTINCT run_id FROM qa_bugs", cancellationToken: ct)).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        return [.. rows.GroupBy(r => r.Ticket_Id).SelectMany(ticket => ticket.Select((r, index) =>
            new EvidenceRun(r.Id, r.Ticket_Id, r.Project_Id, index + 1, ResultOf(r, withBugs.Contains(r.Id)), r.Started_At, r.Status == "running")))];
    }

    public async Task<IReadOnlyList<EvidenceFileRecord>> ListFilesAsync(string runId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. (await FilesAsync(c, runId, ct).ConfigureAwait(false)).Where(f => f.Deleted_At is null).Select(f => new EvidenceFileRecord(f.Id, f.Relative_Path))];
    }

    public Task MarkDeletedAsync(IReadOnlyList<string> fileIds, CancellationToken ct = default) =>
        db.WriteAsync(async (c, tx) =>
        {
            foreach (var id in fileIds)
            {
                await c.ExecuteAsync(new CommandDefinition("UPDATE qa_evidence SET deleted_at = @now WHERE id = @id AND deleted_at IS NULL", new
                {
                    id,
                    now = Now(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct);

    private static string ResultOf(RunRow run, bool hasBugs) => run.Status switch
    {
        "running" => "running",
        _ when hasBugs => "bugs",
        "completed" => run.Workspace_Changed != 0 ? "stale" : "noBugs",
        "failed" => "failed",
        _ => "aborted",
    };
}
