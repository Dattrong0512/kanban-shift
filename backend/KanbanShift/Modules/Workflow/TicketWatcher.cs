using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.Workflow;

internal sealed record WatchRequest(string Mode, int Minutes, int DailyLimit);

internal sealed class WatchStatus
{
    public string TicketId { get; init; } = "";
    public string Mode { get; init; } = "disabled";
    public int Minutes { get; init; } = 5;
    public int DailyLimit { get; init; } = 3;
    public long? NextCheck { get; init; }
    public long? LastCheck { get; init; }
    public string? Outcome { get; init; }
    public int? PendingVersion { get; init; }
    public long? ReadyAt { get; init; }
}

internal sealed class TicketWatcher(SqliteDatabase db, IIssueTracker tracker, ITickets tickets, IProjectsFacade projects, WorkflowEngine engine,
    ISessions sessions, IWorkspaceLeases leases, TimeProvider clock, ILogger<TicketWatcher> logger) : BackgroundService, IEventHandler, ITicketRemovalHook
{
    private const string ReconnectRequiredOutcome = "Reconnect required";

    private const string Select = """
        SELECT ticket_id AS TicketId,mode,minutes,daily_limit AS DailyLimit,next_check AS NextCheck,
          last_check AS LastCheck,outcome,pending_version AS PendingVersion,ready_at AS ReadyAt FROM ticket_watch
        """;

    public async Task<WatchStatus> GetAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<WatchStatus>(new CommandDefinition(Select + " WHERE ticket_id=@ticketId",
            new { ticketId }, cancellationToken: ct)).ConfigureAwait(false) ?? new WatchStatus { TicketId = ticketId };
    }

    public Task SaveAsync(string ticketId, WatchRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        return db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(request.Mode == "disabled"
            ? "DELETE FROM ticket_watch WHERE ticket_id=@ticketId"
            : """
              INSERT INTO ticket_watch(ticket_id,mode,minutes,daily_limit,next_check) VALUES(@ticketId,@Mode,@Minutes,@DailyLimit,@now)
              ON CONFLICT(ticket_id) DO UPDATE SET mode=@Mode,minutes=@Minutes,daily_limit=@DailyLimit,next_check=@now,
                pending_version=CASE WHEN @Mode='auto' THEN pending_version END
              """, new { ticketId, request.Mode, request.Minutes, request.DailyLimit, now }, tx, cancellationToken: ct)), ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await CheckDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                logger.LogWarning("Ticket watch failed ({Kind}).", ex.GetType().Name);
            }
        }
    }

    internal async Task CheckDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        List<WatchStatus> due;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            due = (await c.QueryAsync<WatchStatus>(new CommandDefinition(Select +
                " WHERE next_check<=@now ORDER BY next_check LIMIT 50", new { now }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        }

        if (due.Count == 0)
        {
            return;
        }

        var connection = await tracker.GetConnectionAsync(ct).ConfigureAwait(false);
        var activeSiteAvailable = connection.Status is JiraConnectionStatus.Connected or JiraConnectionStatus.Error
            && !string.IsNullOrEmpty(connection.CloudId);

        var batch = new Dictionary<string, TicketDetailDto>(StringComparer.Ordinal);
        var pollBatch = new Dictionary<string, TicketDetailDto>(StringComparer.Ordinal);
        var mismatched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var watch in due)
        {
            if (await tickets.GetAsync(watch.TicketId, ct).ConfigureAwait(false) is { } ticket &&
                ticket.IssueKey.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            {
                batch.Add(watch.TicketId, ticket);
                if (activeSiteAvailable && !JiraSiteIdentity.Matches(ticket.JiraCloudId, ticket.JiraUrl, connection.CloudId, connection.SiteUrl))
                {
                    mismatched.Add(watch.TicketId);
                }
                else
                {
                    pollBatch.Add(watch.TicketId, ticket);
                }
            }
        }

        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? failure = null;
        if (pollBatch.Count > 0)
        {
            var pollWatches = due.Where(w => pollBatch.ContainsKey(w.TicketId)).ToList();
            var keys = pollBatch.Values.Select(t => t.IssueKey).Distinct(StringComparer.OrdinalIgnoreCase);
            var jql = "key in (" + string.Join(", ", keys) + ")";
            // A relative time avoids assuming that Jira and Windows share a time zone. Overlap the last minute.
            if (pollWatches.All(w => w.LastCheck is not null))
            {
                var oldest = pollWatches.Min(w => w.LastCheck!.Value);
                var minutes = (long)Math.Ceiling((now - oldest) / 60000.0) + 1;
                if (minutes is > 0 and <= 10080)
                {
                    jql += $" AND updated >= \"-{minutes}m\"";
                }
            }

            try
            {
                var page = await tracker.SearchAsync(jql, null, 100, ct).ConfigureAwait(false);
                changed.UnionWith(page.Issues.Select(issue => issue.Key));
                if (!page.IsLast)
                {
                    // A server-side page limit must never make the watcher skip a changed ticket.
                    changed.UnionWith(keys);
                }
            }
            catch (JiraException ex)
            {
                failure = FailureOutcome(ex);
            }
        }

        foreach (var watch in due)
        {
            var ticketId = watch.TicketId;
            var next = now + watch.Minutes * 60000L;
            var outcome = "Checked";
            var watermark = watch.LastCheck;
            var pending = watch.PendingVersion;
            var ready = watch.ReadyAt;
            try
            {
                var ticket = batch.GetValueOrDefault(ticketId);
                if (ticket is null || await projects.GetAsync(ticket.ProjectId, ct).ConfigureAwait(false) is null)
                {
                    await SaveAsync(ticketId, new WatchRequest("disabled", 5, 3), ct).ConfigureAwait(false);
                    continue;
                }

                var row = await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false);
                var busy = row is { Substate: "running" } or { Reason: WorkflowReasons.ManualChanges }
                    || (await sessions.ListForTicketAsync(ticketId, ct).ConfigureAwait(false)).Any(s =>
                        s.Status is SessionStatus.Running or SessionStatus.Queued or SessionStatus.Starting or SessionStatus.AwaitingApproval or SessionStatus.Idle)
                    || row?.Workspace_Path is { } path && await leases.HolderAsync(path, ct).ConfigureAwait(false) is not null;
                if (mismatched.Contains(ticketId))
                {
                    outcome = "site_mismatch";
                }
                else if (failure is not null)
                {
                    outcome = failure;
                }
                else if (busy)
                {
                    outcome = "Waiting for the workspace";
                }
                else
                {
                    var refresh = changed.Contains(ticket.IssueKey) || watch.LastCheck is null || pending is not null && ready <= now;
                    var result = refresh ? await tickets.RefreshAsync(ticketId, ct).ConfigureAwait(false) : null;
                    watermark = now;
                    if (result?.Outcome == ImportOutcome.Updated)
                    {
                        outcome = "Requirements changed";
                        if (watch.Mode == "auto" && row is { Col: not "backlog" })
                        {
                            pending = result.Version;
                            ready = now + 900000;
                        }
                    }
                    else if (pending is { } version && ready <= now && watch.Mode == "auto")
                    {
                        if (ticket.Version != version || row?.Reason != WorkflowReasons.TicketChanged)
                        {
                            pending = null;
                        }
                        else if (await engine.AutoPlanAsync(ticket, ct).ConfigureAwait(false))
                        {
                            outcome = "Planning the updated requirement";
                            pending = null;
                        }
                        else
                        {
                            outcome = "Waiting for a clean workspace, confirmed Jira criteria or daily quota";
                        }
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                outcome = ex is JiraException jira ? FailureOutcome(jira) : "Check failed";
                logger.LogWarning("Watcher check for {TicketId} failed ({Kind}).", ticketId, ex.GetType().Name);
            }

            await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition("""
                UPDATE ticket_watch SET last_check=@watermark,next_check=@next,outcome=@outcome,pending_version=@pending,ready_at=@ready
                WHERE ticket_id=@ticketId AND mode=@Mode AND next_check=@NextCheck
                """, new { watermark, next, outcome, pending, ready, ticketId, watch.Mode, watch.NextCheck }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        }
    }

    public bool CanHandle(string eventType) => eventType is IssueTrackingEvents.ConnectionChanged or TicketEvents.Removed;

    public Task OnTicketRemovedAsync(string ticketId, CancellationToken ct = default) =>
        SaveAsync(ticketId, new WatchRequest("disabled", 5, 3), ct);

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Type == TicketEvents.Removed)
        {
            if (envelope.TicketId is { } ticketId)
            {
                await OnTicketRemovedAsync(ticketId, ct).ConfigureAwait(false);
            }

            return;
        }

        if (envelope.Payload.ValueKind != JsonValueKind.Object
            || !envelope.Payload.TryGetProperty("status", out var status)
            || status.ValueKind != JsonValueKind.String
            || !string.Equals(status.GetString(), "connected", StringComparison.Ordinal))
        {
            return;
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE ticket_watch SET outcome = NULL WHERE outcome = @outcome",
            new
            {
                outcome = ReconnectRequiredOutcome,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    private static string FailureOutcome(JiraException ex) =>
        ex.Code == "reauth_required" ? ReconnectRequiredOutcome : ex.Code;
}

internal sealed partial class WorkflowEngine
{
    internal async Task<bool> AutoPlanAsync(TicketDetailDto ticket, CancellationToken ct)
    {
        var ac = ticket.AcceptanceCriteria.Where(a => a.State != "removed").Select(a => new AcItemDto(a.Key, a.Text)).ToList();
        var row = await ReadRowAsync(ticket.Id, ct).ConfigureAwait(false);
        if (ac.Count == 0 || row?.Col == "explain" || row?.Workspace_Path is not { } path || !(await TicketTreeAsync(row, path, ct).ConfigureAwait(false)).IsClean)
        {
            return false;
        }

        var day = Now() / 86400000;
        try
        {
            await ExecuteAsync(ticket.Id, new AutoPlanCommand(ticket.Version), "watch", "system", async (c, tx, current) =>
            {
                var count = await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE ticket_watch SET runs=CASE WHEN day=@day THEN runs+1 ELSE 1 END,day=@day
                    WHERE ticket_id=@Id AND mode='auto' AND pending_version=@Version AND ready_at<=@now AND (day<>@day OR runs<daily_limit)
                    """, new { ticket.Id, ticket.Version, day, now = Now() }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (count != 1 || current.Revision != row.Revision)
                {
                    throw new WorkflowException("watch_deferred", "Waiting for the next eligible check.");
                }

                await UpsertAcAsync(c, tx, ticket.Id, ticket.Version, "jira", "confirmed", ac, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (WorkflowException ex) when (ex.Code == "watch_deferred")
        {
            return false;
        }
    }
}
