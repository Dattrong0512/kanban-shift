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

/// <param name="AutoWrite">With mode auto: also implement the plan that passes review. A request without it never allows writing (D23).</param>
internal sealed record WatchRequest(string Mode, int Minutes, int DailyLimit, bool AutoWrite = false);

internal sealed class WatchStatus
{
    public string TicketId { get; init; } = "";
    public string Mode { get; init; } = "disabled";
    public int Minutes { get; init; } = 5;
    public int DailyLimit { get; init; } = 3;
    public bool AutoWrite { get; init; }
    public int RunsToday { get; init; }
    public long? NextCheck { get; init; }
    public long? LastCheck { get; init; }
    public string? Outcome { get; init; }
    public int? PendingVersion { get; init; }
    public long? ReadyAt { get; init; }

    /// <summary>Why the waiting ticket version is not planned automatically right now; null when nothing is in the way.</summary>
    public string? Paused { get; set; }
}

internal sealed class TicketWatcher(SqliteDatabase db, IIssueTracker tracker, ITickets tickets, IProjectsFacade projects, WorkflowEngine engine,
    TimeProvider clock, ILogger<TicketWatcher> logger) : BackgroundService, IEventHandler, ITicketRemovalHook
{
    private const string ReconnectRequiredOutcome = "Reconnect required";

    private const string PlanningOutcome = "Planning the updated requirement";

    private const long QuietPeriodMs = 15 * 60_000;

    private const string Select = """
        SELECT ticket_id AS TicketId,mode,minutes,daily_limit AS DailyLimit,auto_write AS AutoWrite,
          CASE WHEN day=@now/86400000 THEN runs ELSE 0 END AS RunsToday,next_check AS NextCheck,
          last_check AS LastCheck,outcome,pending_version AS PendingVersion,ready_at AS ReadyAt FROM ticket_watch
        """;

    public async Task<WatchStatus> GetAsync(string ticketId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        WatchStatus? watch;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            watch = await c.QuerySingleOrDefaultAsync<WatchStatus>(new CommandDefinition(Select + " WHERE ticket_id=@ticketId",
                new { ticketId, now }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (watch is null)
        {
            return new WatchStatus { TicketId = ticketId };
        }

        if ((watch.AutoWrite || watch.PendingVersion is not null)
            && await engine.ReadRowAsync(ticketId, ct).ConfigureAwait(false) is { Substate: not "running" } row && WorkflowDecider.HasUpdate(row.State)
            && await tickets.GetAsync(ticketId, ct).ConfigureAwait(false) is { } ticket)
        {
            watch.Paused = watch.ReadyAt > now && !watch.AutoWrite
                ? "Planning starts after 15 minutes without another change."
                : await engine.UpdateProblemAsync(row, ticket, watch, ct).ConfigureAwait(false);
        }

        return watch;
    }

    public Task SaveAsync(string ticketId, WatchRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var autoWrite = request is { Mode: "auto", AutoWrite: true };
        return db.WriteAsync(async (c, tx) =>
        {
            if (!autoWrite)
            {
                // Turning Auto change code off also takes back a permission that was not used yet: its plan then waits for approval.
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE ticket_workflow SET implement_source=NULL,implement_ticket_version=NULL,implement_revision=NULL
                    WHERE ticket_id=@ticketId AND implement_source=@source
                    """, new { ticketId, source = ImplementPermission.AutoUpdate }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }

            await c.ExecuteAsync(new CommandDefinition(request.Mode == "disabled"
                ? "DELETE FROM ticket_watch WHERE ticket_id=@ticketId"
                : """
                  INSERT INTO ticket_watch(ticket_id,mode,minutes,daily_limit,auto_write,next_check)
                  VALUES(@ticketId,@Mode,@Minutes,@DailyLimit,@autoWrite,@now)
                  ON CONFLICT(ticket_id) DO UPDATE SET mode=@Mode,minutes=@Minutes,daily_limit=@DailyLimit,auto_write=@autoWrite,next_check=@now,
                    pending_version=CASE WHEN @Mode='auto' AND @autoWrite=0 THEN pending_version END
                  """, new { ticketId, request.Mode, request.Minutes, request.DailyLimit, autoWrite, now }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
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
                if (mismatched.Contains(ticketId))
                {
                    outcome = "site_mismatch";
                }
                else if (failure is not null)
                {
                    outcome = failure;
                }
                else
                {
                    // D23: looking at Jira never waits for the workspace; only planning does.
                    var planDue = pending is not null && ready <= now;
                    var refresh = changed.Contains(ticket.IssueKey) || watch.LastCheck is null || planDue;
                    var result = refresh ? await tickets.RefreshAsync(ticketId, ct).ConfigureAwait(false) : null;
                    watermark = now;
                    if (result?.Outcome == ImportOutcome.Updated)
                    {
                        outcome = "Requirements changed";

                        // Auto change code starts once the workflow holds the new version (HandleAsync). Auto plan waits for a quiet period.
                        if (watch is { Mode: "auto", AutoWrite: false } && row is { Col: not "backlog" })
                        {
                            pending = result.Version;
                            ready = now + QuietPeriodMs;
                        }
                    }
                    else if (row is not null && WorkflowDecider.HasUpdate(row.State) && (watch.AutoWrite || (planDue && pending == ticket.Version)))
                    {
                        outcome = await engine.StartUpdateAsync(ticketId, watch, ct).ConfigureAwait(false) ?? PlanningOutcome;
                        pending = outcome == PlanningOutcome ? null : pending;
                    }
                    else if (planDue)
                    {
                        pending = null;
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

    public bool CanHandle(string eventType) =>
        eventType is IssueTrackingEvents.ConnectionChanged or TicketEvents.Removed or WorkflowEvents.Changed or SessionEventTypes.Changed;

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

        if (envelope.Type is WorkflowEvents.Changed or SessionEventTypes.Changed)
        {
            if (envelope.TicketId is { } ticketId && await WaitingAutoWriteAsync(ticketId, ct).ConfigureAwait(false) is { } watch)
            {
                // The Git and provider checks must not hold up the outbox.
                engine.Track(Task.Run(() => StartInBackgroundAsync(watch), CancellationToken.None));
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

    /// <summary>The settings of a ticket whose newer version may start now: Auto change code is on and no step runs.</summary>
    private async Task<WatchStatus?> WaitingAutoWriteAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<WatchStatus>(new CommandDefinition(Select + """
             WHERE ticket_id=@ticketId AND mode='auto' AND auto_write=1 AND EXISTS(SELECT 1 FROM ticket_workflow
                WHERE ticket_id=@ticketId AND pending_ticket_version IS NOT NULL AND substate<>'running')
            """, new { ticketId, now = clock.GetUtcNow().ToUnixTimeMilliseconds() }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task StartInBackgroundAsync(WatchStatus watch)
    {
        try
        {
            await engine.StartUpdateAsync(watch.TicketId, watch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The next check tries again.
            logger.LogWarning("Automatic update of {TicketId} did not start ({Kind}).", watch.TicketId, ex.GetType().Name);
        }
    }

    private static string FailureOutcome(JiraException ex) =>
        ex.Code == "reauth_required" ? ReconnectRequiredOutcome : ex.Code;
}
