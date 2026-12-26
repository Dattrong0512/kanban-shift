using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.FormalVerification.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.FormalVerification;

internal sealed record StoredFormalRun(string Id, string Status, string Phase, string? Detail, string? Summary, IReadOnlyList<FormalCheckDto> Checks, int Revision,
    string? Fingerprint, long StartedAt, long? EndedAt);

/// <summary>All SQL of formal verification.</summary>
internal sealed class FormalStore(SqliteDatabase db, OutboxSignal outbox, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Row(string Id, string Status, string Phase, string? Detail, string? Summary, string Checks_Json, long Revision, string? Fingerprint,
        long Started_At, long? Ended_At);

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    public async Task<bool> AutomaticAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT automatic FROM formal_settings WHERE project_id = @projectId", new
        {
            projectId,
        }, cancellationToken: ct)).ConfigureAwait(false) == 1;
    }

    public Task SaveAutomaticAsync(string projectId, bool automatic, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO formal_settings(project_id, automatic) VALUES (@projectId, @automatic) ON CONFLICT(project_id) DO UPDATE SET automatic = @automatic", new
            {
                projectId,
                automatic = automatic ? 1 : 0,
            }, tx, cancellationToken: ct)), ct);

    public async Task<StoredFormalRun?> LatestAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QueryFirstOrDefaultAsync<Row>(new CommandDefinition(
            """
            SELECT id, status, phase, detail, summary, checks_json, revision, fingerprint, started_at, ended_at
            FROM formal_runs WHERE ticket_id = @ticketId ORDER BY started_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row is null
            ? null
            : new StoredFormalRun(row.Id, row.Status, row.Phase, row.Detail, row.Summary, JsonSerializer.Deserialize<List<FormalCheckDto>>(row.Checks_Json, Json) ?? [],
                (int)row.Revision, row.Fingerprint, row.Started_At, row.Ended_At);
    }

    /// <summary>False when the ticket already has a run in progress.</summary>
    public async Task<bool> InsertAsync(ActiveFormalRun run, int revision, CancellationToken ct)
    {
        try
        {
            await db.WriteAsync(async (c, tx) =>
            {
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO formal_runs(id, ticket_id, project_id, status, phase, revision, fingerprint, started_at)
                    VALUES (@Id, @TicketId, @ProjectId, 'running', 'modelling', @revision, @Fingerprint, @now)
                    """, new
                    {
                        run.Id,
                        run.TicketId,
                        run.ProjectId,
                        run.Fingerprint,
                        revision,
                        now = Now(),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await AppendAsync(c, tx, run, "running", "modelling").ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false;
        }

        outbox.Notify();
        return true;
    }

    public Task SetPhaseAsync(ActiveFormalRun run, string phase) =>
        ChangeAsync(run, "running", phase, "UPDATE formal_runs SET phase = @phase WHERE id = @Id AND status = 'running'", null);

    public Task FinishAsync(ActiveFormalRun run, string status, string? detail, string? summary, IReadOnlyList<FormalCheckDto> checks) =>
        ChangeAsync(run, status, "solving",
            "UPDATE formal_runs SET status = @status, detail = @detail, summary = @summary, checks_json = @checks, ended_at = @now WHERE id = @Id AND status = 'running'",
            new
            {
                run.Id,
                status,
                detail,
                summary,
                checks = JsonSerializer.Serialize(checks, Json),
                now = Now(),
            });

    public Task InterruptAllAsync(CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE formal_runs SET status = 'interrupted', detail = 'KanbanShift closed during the run.', ended_at = @now WHERE status = 'running'", new
            {
                now = Now(),
            }, tx, cancellationToken: ct)), ct);

    public sealed record Waiver(string Fingerprint, long Ticket_Version, long No_Rules, string Reason, long Created_At);

    public async Task<Waiver?> LatestWaiverAsync(string ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<Waiver>(new CommandDefinition(
            """
            SELECT fingerprint, ticket_version, no_rules, reason, created_at
            FROM formal_waivers WHERE ticket_id = @ticketId ORDER BY created_at DESC, rowid DESC LIMIT 1
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public Task WaiveAsync(string ticketId, string fingerprint, int ticketVersion, bool noRules, string reason, CancellationToken ct) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO formal_waivers(id, ticket_id, fingerprint, ticket_version, no_rules, reason, created_at)
            VALUES (@id, @ticketId, @fingerprint, @ticketVersion, @noRules, @reason, @now)
            """, new
            {
                id = Ulid.NewUlid(time.GetUtcNow()),
                ticketId,
                fingerprint,
                ticketVersion,
                noRules = noRules ? 1 : 0,
                reason,
                now = Now(),
            }, tx, cancellationToken: ct)), ct);

    /// <summary>The agent of a run and the CLI's conversation with it.</summary>
    public Task SetAgentAsync(ActiveFormalRun run, string provider, string? model, string? effort, string? conversation) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE formal_runs SET provider = @provider, model = @model, effort = @effort, cli_session_id = @conversation WHERE id = @Id", new
            {
                run.Id,
                provider,
                model,
                effort,
                conversation,
            }, tx)));

    private async Task ChangeAsync(ActiveFormalRun run, string status, string phase, string sql, object? values)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(sql, values ?? new
            {
                run.Id,
                phase,
            }, tx)).ConfigureAwait(false);
            await AppendAsync(c, tx, run, status, phase).ConfigureAwait(false);
        }).ConfigureAwait(false);
        outbox.Notify();
    }

    private static Task AppendAsync(SqliteConnection c, SqliteTransaction tx, ActiveFormalRun run, string status, string phase) =>
        EventStore.AppendAsync(c, tx, EventEnvelope.Create(FormalVerificationEvents.Changed, new
        {
            runId = run.Id,
            status,
            phase,
        }, run.ProjectId, run.TicketId));
}
