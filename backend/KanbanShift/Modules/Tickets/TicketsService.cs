using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.IssueTracking.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Tickets;

/// <summary>
/// Import and refresh of Jira issues (D26): a new ticket version is created only when the requirement hash
/// (title, description, AC) changes; metadata such as Jira status updates the ticket in place.
/// </summary>
internal sealed partial class TicketsService(SqliteDatabase db, OutboxSignal outbox, IIssueTracker tracker, TimeProvider time) : ITickets, IDisposable
{
    public const int MaxImportBatch = 50;
    private const int MaxParallelFetches = 4;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly SemaphoreSlim _importGate = new(1, 1);

    private sealed record TicketRow(
        string Id,
        string Project_Id,
        string Issue_Key,
        string Title,
        string? Type,
        string? Priority,
        string Labels_Json,
        string? Jira_Status,
        string? Jira_Url,
        string? Jira_Cloud_Id,
        string Board_Column,
        string? Substate,
        long Current_Ticket_Version,
        long Ac_Found,
        string Links_Json,
        long Comment_Count,
        long? Last_Refreshed_At,
        long Last_Activity_At,
        long Created_At);

    private sealed record VersionRow(string Id, long Number, string Description, string Content_Hash, string? Change_Summary, long Created_At);

    private sealed record AcRow(string Ac_Id, string Ac_Key, long Seq, long Created_In_Version, long Position, string Text, string Normalized_Hash,
        string State);

    private const string TicketColumns =
        "id, project_id, issue_key, title, type, priority, labels_json, jira_status, jira_url, jira_cloud_id, board_column, substate, current_ticket_version, ac_found, links_json, comment_count, last_refreshed_at, last_activity_at, created_at";

    // ---------------------------------------------------------------- import / refresh

    public async Task<IReadOnlyList<ImportResult>> ImportAsync(string projectId, IReadOnlyList<string> issueKeys, CancellationToken ct = default)
    {
        var keys = issueKeys
            .Select(k => (k ?? "").Trim().ToUpperInvariant())
            .Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keys.Count == 0 || keys.Count > MaxImportBatch)
        {
            throw new JiraException("invalid_keys", $"Choose between 1 and {MaxImportBatch} issues.");
        }

        var results = new List<ImportResult>();
        await _importGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Tickets are stored in the given order, each as soon as it is there, so a cancelled import keeps the ones before it.
            // One fetch runs alone until Jira has answered: it may have to renew an expired sign-in.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var running = new Queue<Task<FetchedIssue>>();
            var started = 0;
            var signedIn = false;
            try
            {
                while (results.Count < keys.Count)
                {
                    while (started < keys.Count && running.Count < (signedIn ? MaxParallelFetches : 1))
                    {
                        running.Enqueue(FetchOneAsync(projectId, keys[started], expectedTicketId: null, allowInsert: true, stop.Token));
                        started++;
                    }

                    var issue = await running.Dequeue().ConfigureAwait(false);
                    signedIn |= issue.Content is not null;
                    var imported = await StoreAsync(projectId, issue, expectedTicketId: null, allowInsert: true, ct).ConfigureAwait(false);
                    results.Add(imported!);
                }
            }
            finally
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await ((Task)Task.WhenAll(running)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (results.Any(r => r.Outcome != ImportOutcome.Failed))
                {
                    outbox.Notify();
                }
            }
        }
        finally
        {
            _importGate.Release();
        }

        // Connection-level problems fail every key the same way: surface them as one error.
        if (results.All(r => r.Outcome == ImportOutcome.Failed) && results[0].ErrorCode is "not_connected" or "no_site" or "reauth_required")
        {
            throw new JiraException(results[0].ErrorCode!, results[0].Error!);
        }

        return results;
    }

    public async Task<ImportResult?> RefreshAsync(string ticketId, CancellationToken ct = default)
    {
        var initial = await ReadTicketAsync(ticketId, ct).ConfigureAwait(false);
        if (initial is null)
        {
            return null;
        }

        ImportResult? result;
        await _importGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await ReadTicketAsync(ticketId, ct).ConfigureAwait(false);
            if (current is null)
            {
                return null;
            }

            var issue = await FetchOneAsync(current.Project_Id, current.Issue_Key, expectedTicketId: current.Id, allowInsert: false, ct)
                .ConfigureAwait(false);
            result = await StoreAsync(current.Project_Id, issue, expectedTicketId: current.Id, allowInsert: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _importGate.Release();
        }

        if (result is null)
        {
            return null;
        }

        if (result.Outcome == ImportOutcome.Failed)
        {
            throw new JiraException(result.ErrorCode ?? "jira_error", result.Error ?? "Refresh failed.");
        }

        outbox.Notify();
        return result;
    }

    /// <summary>What Jira returned for one key: its content, or the reason there is none. Neither when the ticket is gone.</summary>
    private readonly record struct FetchedIssue(JiraIssueContent? Content, ImportResult? Failure);

    private async Task<FetchedIssue> FetchOneAsync(string projectId, string key, string? expectedTicketId, bool allowInsert, CancellationToken ct)
    {
        if (!IssueKeyRegex().IsMatch(key))
        {
            return new FetchedIssue(null, new ImportResult(key, ImportOutcome.Failed, null, null, "Not a Jira issue key (PROJ-123).", "invalid_key"));
        }

        var existingBeforeFetch = expectedTicketId is not null
            ? await ReadTicketAsync(expectedTicketId, ct).ConfigureAwait(false)
            : await ReadTicketByKeyAsync(projectId, key, ct).ConfigureAwait(false);
        if (!allowInsert && existingBeforeFetch is null)
        {
            return default;
        }

        if (existingBeforeFetch is not null)
        {
            var connection = await tracker.GetConnectionAsync(ct).ConfigureAwait(false);
            if (connection.Status is JiraConnectionStatus.Connected or JiraConnectionStatus.Error
                && !string.IsNullOrEmpty(connection.CloudId)
                && !JiraSiteIdentity.Matches(existingBeforeFetch.Jira_Cloud_Id, existingBeforeFetch.Jira_Url, connection.CloudId, connection.SiteUrl))
            {
                var mismatch = JiraSiteIdentity.Mismatch(existingBeforeFetch.Issue_Key, existingBeforeFetch.Jira_Url, existingBeforeFetch.Jira_Cloud_Id);
                return new FetchedIssue(null, new ImportResult(key, ImportOutcome.Failed, existingBeforeFetch.Id,
                    (int)existingBeforeFetch.Current_Ticket_Version, mismatch.Message, mismatch.Code));
            }
        }

        try
        {
            return new FetchedIssue(await tracker.FetchIssueContentAsync(projectId, key, ct).ConfigureAwait(false), null);
        }
        catch (JiraException ex)
        {
            return new FetchedIssue(null, new ImportResult(key, ImportOutcome.Failed, null, null, ex.Message, ex.Code));
        }
    }

    private async Task<ImportResult?> StoreAsync(string projectId, FetchedIssue issue, string? expectedTicketId, bool allowInsert, CancellationToken ct)
    {
        if (issue.Content is not { } content)
        {
            return issue.Failure;
        }

        var now = time.GetUtcNow();
        var hash = ContentHash(content);
        return await db.WriteAsync(async (c, tx) =>
        {
            var existing = expectedTicketId is not null
                ? await c.QuerySingleOrDefaultAsync<TicketRow>(new CommandDefinition(
                    $"SELECT {TicketColumns} FROM tickets WHERE id = @ticketId AND removed_at IS NULL",
                    new
                    {
                        ticketId = expectedTicketId,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false)
                : await c.QuerySingleOrDefaultAsync<TicketRow>(new CommandDefinition(
                    $"SELECT {TicketColumns} FROM tickets WHERE project_id = @projectId AND issue_key = @key AND removed_at IS NULL",
                    new
                    {
                        projectId,
                        key = content.Key,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (existing is null)
            {
                if (!allowInsert)
                {
                    return null;
                }

                return await InsertTicketAsync(c, tx, projectId, content, hash, now, ct).ConfigureAwait(false);
            }

            if (!JiraSiteIdentity.Matches(existing.Jira_Cloud_Id, existing.Jira_Url, content.CloudId, content.BrowseUrl))
            {
                var mismatch = JiraSiteIdentity.Mismatch(existing.Issue_Key, existing.Jira_Url, existing.Jira_Cloud_Id);
                return new ImportResult(existing.Issue_Key, ImportOutcome.Failed, existing.Id, (int)existing.Current_Ticket_Version, mismatch.Message,
                    mismatch.Code);
            }

            return await UpdateTicketAsync(c, tx, existing, content, hash, now, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static async Task<ImportResult> InsertTicketAsync(SqliteConnection c, SqliteTransaction tx, string projectId, JiraIssueContent content,
        string hash, DateTimeOffset now, CancellationToken ct)
    {
        var at = now.ToUnixTimeMilliseconds();
        var ticketId = Ulid.NewUlid(now);
        await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO tickets(id, project_id, issue_key, title, type, priority, labels_json, jira_status, jira_url, jira_cloud_id, board_column,
                                current_ticket_version, ac_found, links_json, comment_count, last_refreshed_at, last_activity_at, created_at)
            VALUES (@ticketId, @projectId, @key, @title, @type, @priority, @labels, @status, @url, @cloudId, @column, 1, @acFound, @links, @comments, @at, @at, @at)
            """, new
            {
                ticketId,
                projectId,
                key = content.Key,
                title = Title(content),
                type = content.IssueType,
                priority = content.Priority,
                labels = JsonSerializer.Serialize(content.Labels, Json),
                status = content.Status,
                url = content.BrowseUrl,
                cloudId = content.CloudId,
                column = BoardColumns.Backlog,
                acFound = content.AcFound ? 1 : 0,
                links = JsonSerializer.Serialize(content.Links, Json),
                comments = content.CommentCount,
                at,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);

        var versionId = await InsertVersionAsync(c, tx, ticketId, 1, null, content, hash, "Imported from Jira.", now, ct).ConfigureAwait(false);
        var match = AcMatcher.Match([], content.AcceptanceCriteria);
        await WriteAcAsync(c, tx, ticketId, versionId, 1, match, 0, now, ct).ConfigureAwait(false);
        await EventStore.AppendAsync(c, tx, EventEnvelope.Create(TicketEvents.Imported, new
        {
            ticketId,
            issueKey = content.Key,
        }, projectId: projectId, ticketId: ticketId, at: now), ct).ConfigureAwait(false);
        return new ImportResult(content.Key, ImportOutcome.Imported, ticketId, 1, null, null);
    }

    private static async Task<ImportResult> UpdateTicketAsync(SqliteConnection c, SqliteTransaction tx, TicketRow ticket, JiraIssueContent content,
        string hash, DateTimeOffset now, CancellationToken ct)
    {
        var at = now.ToUnixTimeMilliseconds();
        var current = await c.QuerySingleAsync<VersionRow>(new CommandDefinition(
            "SELECT id, number, description, content_hash, change_summary, created_at FROM ticket_versions WHERE ticket_id = @id AND status = 'current'",
            new
            {
                id = ticket.Id,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);

        var metadata = new
        {
            id = ticket.Id,
            type = content.IssueType,
            priority = content.Priority,
            labels = JsonSerializer.Serialize(content.Labels, Json),
            status = content.Status,
            url = content.BrowseUrl,
            cloudId = ticket.Jira_Cloud_Id ?? content.CloudId,
            acFound = content.AcFound ? 1 : 0,
            links = JsonSerializer.Serialize(content.Links, Json),
            comments = content.CommentCount,
            at,
        };
        var resolvedTitle = Title(content);
        if (current.Content_Hash != hash && await IsSameWithoutHtmlAsync(c, tx, current, content, hash, ct).ConfigureAwait(false))
        {
            // An earlier version of the app stored the HTML. The requirement is the same, so this is no new version.
            await c.ExecuteAsync(new CommandDefinition("UPDATE ticket_versions SET description = @description, content_hash = @hash WHERE id = @id", new
            {
                id = current.Id,
                description = content.Description,
                hash,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
            current = current with { Description = content.Description, Content_Hash = hash };
        }

        if (current.Content_Hash == hash && string.Equals(ticket.Title, resolvedTitle, StringComparison.Ordinal))
        {
            var changed = ticket.Jira_Status != content.Status
                          || ticket.Priority != content.Priority
                          || ticket.Type != content.IssueType
                          || ticket.Labels_Json != metadata.labels
                          || ticket.Links_Json != metadata.links
                          || ticket.Comment_Count != metadata.comments;
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE tickets SET type = @type, priority = @priority, labels_json = @labels, jira_status = @status, jira_url = @url,
                                   jira_cloud_id = @cloudId, ac_found = @acFound, links_json = @links, comment_count = @comments, last_refreshed_at = @at
                WHERE id = @id
                """, metadata, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (changed)
            {
                await EventStore.AppendAsync(c, tx, EventEnvelope.Create(TicketEvents.Updated, new
                {
                    ticketId = ticket.Id,
                }, projectId: ticket.Project_Id, ticketId: ticket.Id, at: now), ct).ConfigureAwait(false);
            }

            return new ImportResult(ticket.Issue_Key, ImportOutcome.Unchanged, ticket.Id, (int)current.Number, null, null);
        }

        var previousAc = await ReadAcAsync(c, tx, current.Id, ct).ConfigureAwait(false);
        var match = AcMatcher.Match(
            [.. previousAc.Where(a => a.State != "removed").Select(a => new PreviousAc(a.Ac_Id, a.Ac_Key, (int)a.Seq, (int)a.Position, a.Text, a.Normalized_Hash))],
            content.AcceptanceCriteria);
        var number = (int)current.Number + 1;
        var summary = ChangeSummary(ticket, current, content, match);

        await c.ExecuteAsync(new CommandDefinition("UPDATE ticket_versions SET status = 'superseded' WHERE id = @id", new
        {
            id = current.Id,
        }, tx, cancellationToken: ct)).ConfigureAwait(false);
        var versionId = await InsertVersionAsync(c, tx, ticket.Id, number, current.Id, content, hash, summary, now, ct).ConfigureAwait(false);
        var maxSeq = await c.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COALESCE(MAX(seq), 0) FROM acceptance_criteria WHERE ticket_id = @id", new
            {
                id = ticket.Id,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        await WriteAcAsync(c, tx, ticket.Id, versionId, number, match, (int)maxSeq, now, ct).ConfigureAwait(false);

        await c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE tickets SET title = @title, type = @type, priority = @priority, labels_json = @labels, jira_status = @status, jira_url = @url,
                               jira_cloud_id = @cloudId, ac_found = @acFound, links_json = @links, comment_count = @comments, current_ticket_version = @number,
                               last_refreshed_at = @at, last_activity_at = @at
            WHERE id = @id
            """, new
            {
                metadata.id,
                title = Title(content),
                metadata.type,
                metadata.priority,
                metadata.labels,
                metadata.status,
                metadata.url,
                metadata.cloudId,
                metadata.acFound,
                metadata.links,
                metadata.comments,
                number,
                at,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        await EventStore.AppendAsync(c, tx, EventEnvelope.Create(TicketEvents.VersionCreated, new
        {
            ticketId = ticket.Id,
            version = number,
            summary,
        }, projectId: ticket.Project_Id, ticketId: ticket.Id, at: now), ct).ConfigureAwait(false);
        return new ImportResult(ticket.Issue_Key, ImportOutcome.Updated, ticket.Id, number, null, null);
    }

    private static async Task<string> InsertVersionAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, int number, string? prevId,
        JiraIssueContent content, string hash, string summary, DateTimeOffset now, CancellationToken ct)
    {
        var snapshotId = Ulid.NewUlid(now);
        var versionId = Ulid.NewUlid(now);
        await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ticket_snapshots(id, ticket_id, fetched_at, jira_updated_at, content_hash, payload_json)
            VALUES (@snapshotId, @ticketId, @at, @updated, @hash, @payload)
            """, new
            {
                snapshotId,
                ticketId,
                at = now.ToUnixTimeMilliseconds(),
                updated = content.Updated,
                hash,
                payload = content.Raw.ValueKind == JsonValueKind.Undefined ? "{}" : content.Raw.GetRawText(),
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        await c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ticket_versions(id, ticket_id, number, snapshot_id, prev_version_id, status, title, description, content_hash, change_summary, created_at)
            VALUES (@versionId, @ticketId, @number, @snapshotId, @prevId, 'current', @title, @description, @hash, @summary, @at)
            """, new
            {
                versionId,
                ticketId,
                number,
                snapshotId,
                prevId,
                title = Title(content),
                description = content.Description,
                hash,
                summary,
                at = now.ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        return versionId;
    }

    private static async Task WriteAcAsync(SqliteConnection c, SqliteTransaction tx, string ticketId, string versionId, int number, AcMatch match,
        int maxSeq, DateTimeOffset now, CancellationToken ct)
    {
        var seq = maxSeq;
        foreach (var ac in match.Current)
        {
            var acId = ac.AcId;
            if (acId is null)
            {
                seq++;
                acId = Ulid.NewUlid(now);
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO acceptance_criteria(id, ticket_id, ac_key, seq, source, created_in_version)
                    VALUES (@acId, @ticketId, @key, @seq, 'jira', @number)
                    """, new
                    {
                        acId,
                        ticketId,
                        key = $"AC-{seq}",
                        seq,
                        number,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }

            await InsertRevisionAsync(c, tx, acId, versionId, ac.Position, ac.Text, ac.Hash, ac.State == "modified" ? "modified" : "active", now, ct)
                .ConfigureAwait(false);
        }

        var position = match.Current.Count;
        foreach (var gone in match.Removed)
        {
            await InsertRevisionAsync(c, tx, gone.AcId, versionId, position++, gone.Text, gone.Hash, "removed", now, ct).ConfigureAwait(false);
        }
    }

    private static Task<int> InsertRevisionAsync(SqliteConnection c, SqliteTransaction tx, string acId, string versionId, int position, string text,
        string hash, string state, DateTimeOffset now, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ac_revisions(id, ac_id, ticket_version_id, position, text, normalized_hash, state)
            VALUES (@id, @acId, @versionId, @position, @text, @hash, @state)
            """, new
            {
                id = Ulid.NewUlid(now),
                acId,
                versionId,
                position,
                text,
                hash,
                state,
            }, tx, cancellationToken: ct));

    private static async Task<List<AcRow>> ReadAcAsync(SqliteConnection c, SqliteTransaction? tx, string versionId, CancellationToken ct) =>
        [.. await c.QueryAsync<AcRow>(new CommandDefinition(
            """
            SELECT a.id AS ac_id, a.ac_key, a.seq, a.created_in_version, r.position, r.text, r.normalized_hash, r.state
            FROM ac_revisions r JOIN acceptance_criteria a ON a.id = r.ac_id
            WHERE r.ticket_version_id = @versionId
            ORDER BY r.position
            """, new
            {
                versionId,
            }, tx, cancellationToken: ct)).ConfigureAwait(false)];

    private static string ChangeSummary(TicketRow ticket, VersionRow current, JiraIssueContent content, AcMatch match)
    {
        var parts = new List<string>();
        if (ticket.Title != Title(content))
        {
            parts.Add("title changed");
        }

        if (NormalizeDescription(current.Description) != NormalizeDescription(content.Description))
        {
            parts.Add("description changed");
        }

        foreach (var ac in match.Current)
        {
            if (ac.State == "modified")
            {
                parts.Add($"{ac.Key} modified");
            }
        }

        var added = match.Current.Count(a => a.AcId is null);
        if (added > 0)
        {
            parts.Add(added == 1 ? "1 AC added" : $"{added} AC added");
        }

        foreach (var gone in match.Removed)
        {
            parts.Add($"{gone.Key} removed");
        }

        if (parts.Count == 0)
        {
            parts.Add("AC order changed");
        }

        var text = string.Join(", ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    private static async Task<bool> IsSameWithoutHtmlAsync(SqliteConnection c, SqliteTransaction tx, VersionRow current, JiraIssueContent content,
        string hash, CancellationToken ct)
    {
        var description = HtmlToMarkdown.Convert(current.Description);
        if (description == current.Description)
        {
            return false;
        }

        var stored = await ReadAcAsync(c, tx, current.Id, ct).ConfigureAwait(false);
        return hash == ContentHash(content with
        {
            Description = description,
            AcceptanceCriteria = [.. stored.Where(a => a.State != "removed").Select(a => a.Text)],
        });
    }

    /// <summary>Requirement hash: title, description (line endings and trailing spaces ignored) and normalized AC.</summary>
    internal static string ContentHash(JiraIssueContent content)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            t = Title(content),
            d = NormalizeDescription(content.Description),
            ac = content.AcceptanceCriteria.Select(AcMatcher.Normalize).ToArray(),
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string NormalizeDescription(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd());
        return string.Join('\n', lines).Trim();
    }

    private static string Title(JiraIssueContent content)
    {
        var title = content.Summary.Trim();
        if (title.Length == 0)
        {
            return content.Key;
        }

        return title.Length > 500 ? title[..500] : title;
    }

    // ---------------------------------------------------------------- queries

    public async Task<IReadOnlyList<TicketCardDto>> ListAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<TicketRow>(new CommandDefinition(
            $"SELECT {TicketColumns} FROM tickets WHERE project_id = @projectId AND removed_at IS NULL ORDER BY last_activity_at DESC",
            new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        var counts = (await c.QueryAsync<(string TicketId, long Count)>(new CommandDefinition(
            """
            SELECT v.ticket_id, COUNT(*)
            FROM ticket_versions v JOIN ac_revisions r ON r.ticket_version_id = v.id
            JOIN tickets t ON t.id = v.ticket_id
            WHERE t.project_id = @projectId AND t.removed_at IS NULL AND v.status = 'current' AND r.state <> 'removed'
            GROUP BY v.ticket_id
            """, new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToDictionary(x => x.TicketId, x => (int)x.Count);
        return [.. rows.Select(r => new TicketCardDto(
            r.Id,
            r.Issue_Key,
            r.Title,
            r.Type,
            r.Priority,
            Labels(r.Labels_Json),
            r.Jira_Status,
            r.Board_Column,
            r.Substate,
            (int)r.Current_Ticket_Version,
            counts.GetValueOrDefault(r.Id),
            r.Ac_Found == 1,
            r.Last_Activity_At)
        {
            JiraUrl = JiraSafeUrl.Sanitize(r.Jira_Url),
        })];
    }

    private sealed record Snapshot(string Id, string Title, string Description);

    public async Task<RequirementDto?> VersionAsync(string ticketId, int number, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var version = await c.QuerySingleOrDefaultAsync<Snapshot>(new CommandDefinition("""
            SELECT v.id,v.title,v.description FROM ticket_versions v JOIN tickets t ON v.ticket_id=t.id
            WHERE v.ticket_id=@ticketId AND v.number=@number AND t.removed_at IS NULL
            """, new { ticketId, number }, cancellationToken: ct)).ConfigureAwait(false);
        if (version is null)
        {
            return null;
        }

        var ac = await ReadAcAsync(c, null, version.Id, ct).ConfigureAwait(false);
        return new RequirementDto(version.Title, HtmlToMarkdown.Convert(version.Description), [.. ac.Where(a => a.State != "removed").Select(a => new AcDto(a.Ac_Key, a.Text, a.State))]);
    }

    public async Task<TicketDetailDto?> GetAsync(string ticketId, CancellationToken ct = default)
    {
        var ticket = await ReadTicketAsync(ticketId, ct).ConfigureAwait(false);
        if (ticket is null)
        {
            return null;
        }

        if (string.Equals(ticket.Title, ticket.Issue_Key, StringComparison.Ordinal))
        {
            var healed = await TryHealFromStoredSnapshotAsync(ticket, ct).ConfigureAwait(false);
            if (healed is not null)
            {
                ticket = healed;
            }
        }

        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var versions = (await c.QueryAsync<VersionRow>(new CommandDefinition(
            "SELECT id, number, description, content_hash, change_summary, created_at FROM ticket_versions WHERE ticket_id = @ticketId ORDER BY number DESC",
            new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false)).ToList();
        var current = versions[0];
        var ac = await ReadAcAsync(c, null, current.Id, ct).ConfigureAwait(false);
        var acDtos = ac.Select(a => new AcDto(
            a.Ac_Key,
            a.Text,
            a.State == "active" && a.Created_In_Version == current.Number && current.Number > 1 ? "added" : a.State)).ToList();
        return new TicketDetailDto(
            ticket.Id,
            ticket.Project_Id,
            ticket.Issue_Key,
            ticket.Title,
            ticket.Type,
            ticket.Priority,
            Labels(ticket.Labels_Json),
            ticket.Jira_Status,
            ticket.Jira_Url,
            ticket.Board_Column,
            ticket.Substate,
            (int)current.Number,
            HtmlToMarkdown.Convert(current.Description),
            ticket.Ac_Found == 1,
            acDtos,
            [.. versions.Select(v => new TicketVersionDto((int)v.Number, v.Change_Summary, v.Created_At))],
            ticket.Last_Refreshed_At,
            ticket.Created_At)
        {
            Links = JsonSerializer.Deserialize<List<JiraLinkDto>>(ticket.Links_Json, Json) ?? [],
            CommentCount = (int)ticket.Comment_Count,
            JiraCloudId = ticket.Jira_Cloud_Id,
        };
    }

    public async Task<bool> RemoveAsync(string ticketId, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var removed = await db.WriteAsync(async (c, tx) =>
        {
            var projectId = await c.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT project_id FROM tickets WHERE id = @ticketId AND removed_at IS NULL", new
                {
                    ticketId,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (projectId is null)
            {
                return false;
            }

            await c.ExecuteAsync(new CommandDefinition("UPDATE tickets SET removed_at = @at WHERE id = @ticketId", new
            {
                ticketId,
                at = now.ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(TicketEvents.Removed, new
            {
                ticketId,
            }, projectId: projectId, ticketId: ticketId, at: now), ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        if (removed)
        {
            outbox.Notify();
        }

        return removed;
    }

    private async Task<TicketRow?> TryHealFromStoredSnapshotAsync(TicketRow ticket, CancellationToken ct)
    {
        string? payloadJson;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            payloadJson = await c.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                """
                SELECT s.payload_json
                FROM ticket_versions v JOIN ticket_snapshots s ON s.id = v.snapshot_id
                WHERE v.ticket_id = @ticketId AND v.status = 'current'
                LIMIT 1
                """, new
                {
                    ticketId = ticket.Id,
                }, cancellationToken: ct)).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        var parsed = await tracker.ParseSnapshotAsync(ticket.Project_Id, ticket.Issue_Key, payloadJson, ct).ConfigureAwait(false);
        if (parsed is null)
        {
            return null;
        }

        var healedTitle = Title(parsed);
        if (string.Equals(healedTitle, ticket.Issue_Key, StringComparison.Ordinal))
        {
            return null;
        }

        var now = time.GetUtcNow();
        var updated = await db.WriteAsync(async (c, tx) =>
        {
            var current = await c.QuerySingleOrDefaultAsync<VersionRow>(new CommandDefinition(
                "SELECT id, number, description, content_hash, change_summary, created_at FROM ticket_versions WHERE ticket_id = @id AND status = 'current'",
                new
                {
                    id = ticket.Id,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (current is null)
            {
                return false;
            }

            var description = string.IsNullOrWhiteSpace(current.Description) && !string.IsNullOrWhiteSpace(parsed.Description)
                ? parsed.Description
                : current.Description;
            var existingAc = await ReadAcAsync(c, tx, current.Id, ct).ConfigureAwait(false);
            var effectiveAc = existingAc.Count > 0
                ? existingAc.Where(a => a.State != "removed").Select(a => a.Text).ToList()
                : parsed.AcceptanceCriteria.ToList();
            var contentForHash = parsed with
            {
                Description = description,
                AcceptanceCriteria = effectiveAc,
            };
            var hash = ContentHash(contentForHash);

            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE ticket_versions SET title = @title, description = @description, content_hash = @hash WHERE id = @id", new
                {
                    id = current.Id,
                    title = healedTitle,
                    description,
                    hash,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (existingAc.Count == 0 && parsed.AcceptanceCriteria.Count > 0)
            {
                var match = AcMatcher.Match([], parsed.AcceptanceCriteria);
                var maxSeq = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                    "SELECT COALESCE(MAX(seq), 0) FROM acceptance_criteria WHERE ticket_id = @id", new
                    {
                        id = ticket.Id,
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                await WriteAcAsync(c, tx, ticket.Id, current.Id, (int)current.Number, match, (int)maxSeq, now, ct).ConfigureAwait(false);
            }

            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE tickets SET title = @title, ac_found = CASE WHEN @acFound = 1 THEN 1 ELSE ac_found END WHERE id = @id", new
                {
                    id = ticket.Id,
                    title = healedTitle,
                    acFound = parsed.AcFound ? 1 : 0,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await EventStore.AppendAsync(c, tx, EventEnvelope.Create(TicketEvents.Updated, new
            {
                ticketId = ticket.Id,
            }, projectId: ticket.Project_Id, ticketId: ticket.Id, at: now), ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        if (!updated)
        {
            return null;
        }

        outbox.Notify();
        return await ReadTicketAsync(ticket.Id, ct).ConfigureAwait(false);
    }

    private async Task<TicketRow?> ReadTicketAsync(string ticketId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<TicketRow>(new CommandDefinition(
            $"SELECT {TicketColumns} FROM tickets WHERE id = @ticketId AND removed_at IS NULL", new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task<TicketRow?> ReadTicketByKeyAsync(string projectId, string key, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<TicketRow>(new CommandDefinition(
            $"SELECT {TicketColumns} FROM tickets WHERE project_id = @projectId AND issue_key = @key AND removed_at IS NULL", new
            {
                projectId,
                key,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public void Dispose() => _importGate.Dispose();

    private static List<string> Labels(string json) => JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,19}-[1-9][0-9]{0,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex IssueKeyRegex();
}
