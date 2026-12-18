using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Memory;

internal sealed record MemoryListQuery(
    string? Query = null,
    string? State = null,
    string? Kind = null,
    string? Step = null,
    int Limit = 50,
    int Offset = 0);

internal sealed record MemoryPage(
    IReadOnlyList<MemoryItem> Items,
    int TotalCount,
    int PendingCount,
    int VerifiedCount,
    int ArchivedCount,
    int Limit,
    int Offset);

internal sealed partial class MemoryStore(
    MemoryVectors vectors,
    ConversationStore conversations,
    SqliteDatabase db,
    SecretRedactor redactor,
    ITickets tickets,
    TimeProvider time) : IMemory, IEventHandler
{
    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();

    private sealed class RecallSummaryRow
    {
        public string MemoryId { get; init; } = "";
        public long RecallCount { get; init; }
        public long? LastRecalledAt { get; init; }
        public string? LastTicketId { get; init; }
    }

    private sealed class StateCountRow
    {
        public string State { get; init; } = "";
        public long Count { get; init; }
    }

    private static string Hash(string body)
    {
        var normalized = string.Join(' ', body.Normalize().ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public bool CanHandle(string eventType) => eventType == MemoryEvents.Proposed;

    public async Task HandleAsync(EventEnvelope envelope, CancellationToken ct)
    {
        if (envelope.ProjectId is not { } project || envelope.TicketId is not { } ticket)
        {
            return;
        }

        var payload = envelope.Payload;
        var items = payload.GetProperty("items").Deserialize<Learning[]>(EventEnvelope.Json) ?? [];
        var step = payload.TryGetProperty("step", out var stepProp) && stepProp.ValueKind == JsonValueKind.String
            ? stepProp.GetString()
            : null;
        await db.WriteAsync(async (c, tx) =>
        {
            foreach (var item in items)
            {
                var body = redactor.Redact(item.Content.Trim());
                var id = await InsertAsync(c, tx, project, body, item.Type, envelope.At, ct).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO memory_sources(memory_id,run_id,ticket_id,ticket_version,workflow_revision,workflow_step,evidence,files)
                    VALUES(@id,@run,@ticket,@version,@revision,@step,@evidence,@files) ON CONFLICT DO NOTHING
                    """, new
                {
                    id,
                    run = payload.GetProperty("runId").GetString(),
                    ticket,
                    version = payload.GetProperty("version").GetInt32(),
                    revision = payload.GetProperty("revision").GetInt32(),
                    step,
                    evidence = redactor.Redact(item.Evidence),
                    files = JsonSerializer.Serialize(item.Files.Select(redactor.Redact)),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private static async Task<string> InsertAsync(SqliteConnection c, SqliteTransaction tx, string project, string body, string kind, long now, CancellationToken ct)
    {
        var hash = Hash(body);
        var existing = await c.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT id FROM memories WHERE project_id=@project AND body_hash=@hash", new
            {
                project,
                hash,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var id = Ulid.NewUlid();
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO memories(id,project_id,body,body_hash,kind,state,revision,updated_at)
            VALUES(@id,@project,@body,@hash,@kind,'candidate',1,@now);
            INSERT INTO memory_fts(rowid,body,body_folded) SELECT rowid,body,@folded FROM memories WHERE id=@id;
            """, new
        {
            id,
            project,
            body,
            hash,
            kind,
            now,
            folded = VietFold.Fold(body),
        }, tx, cancellationToken: ct)).ConfigureAwait(false);
        return id;
    }

    public async Task<bool> ChangeAsync(string project, MemoryChange change, CancellationToken ct)
    {
        var body = redactor.Redact(change.Body).Trim();
        if (change.Action is "add" or "edit" && body.Length is 0 or > 2000)
        {
            return false;
        }

        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return await db.WriteAsync(async (c, tx) =>
        {
            if (change.Action == "add")
            {
                var kind = string.IsNullOrWhiteSpace(change.Kind) ? "manual" : change.Kind.Trim();
                var id = await InsertAsync(c, tx, project, body, kind, now, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(change.TicketId)
                    || !string.IsNullOrWhiteSpace(change.WorkflowStep)
                    || !string.IsNullOrWhiteSpace(change.Evidence))
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO memory_sources(memory_id,run_id,ticket_id,ticket_version,workflow_revision,workflow_step,evidence,files)
                        VALUES(@id,@run,@ticket,0,0,@step,@evidence,'[]') ON CONFLICT DO NOTHING
                        """, new
                    {
                        id,
                        run = "manual:" + Ulid.NewUlid(time.GetUtcNow()),
                        ticket = change.TicketId ?? "",
                        step = string.IsNullOrWhiteSpace(change.WorkflowStep) ? null : change.WorkflowStep.Trim(),
                        evidence = redactor.Redact(change.Evidence ?? ""),
                    }, tx, cancellationToken: ct)).ConfigureAwait(false);
                }

                return true;
            }

            var state = change.Action switch
            {
                "edit" => "candidate",
                "verify" => "verified",
                "archive" or "merge" => "archived",
                _ => null,
            };
            if (state is null || change.Id is null)
            {
                return false;
            }

            var args = new
            {
                project,
                change.Id,
                change.Revision,
                change.TargetRevision,
                target = change.Action == "merge" ? change.TargetId : null,
                state,
                now,
                body = change.Action == "edit" ? body : null,
                hash = change.Action == "edit" ? Hash(body) : null,
                folded = VietFold.Fold(body),
            };
            if (change.Action == "merge" && await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM memories WHERE project_id=@project AND id=@target AND id<>@Id AND state<>'archived' AND (@TargetRevision IS NULL OR revision=@TargetRevision)",
                args, tx, cancellationToken: ct)).ConfigureAwait(false) == 0)
            {
                return false;
            }

            var count = await c.ExecuteAsync(new CommandDefinition("""
                UPDATE memories SET state=@state, revision=revision+1, updated_at=@now, merged_into=@target,
                    body=coalesce(@body,body),body_hash=coalesce(@hash,body_hash)
                WHERE project_id=@project AND id=@Id AND revision=@Revision AND merged_into IS NULL
                    AND NOT EXISTS (SELECT 1 FROM memories WHERE project_id=@project AND id<>@Id AND body_hash=@hash)
                """, args, tx, cancellationToken: ct)).ConfigureAwait(false);
            if (count != 1)
            {
                return false;
            }

            if (change.Action == "edit")
            {
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE memory_fts SET body=@body,body_folded=@folded WHERE rowid=(SELECT rowid FROM memories WHERE id=@Id)
                    """, args, tx, cancellationToken: ct)).ConfigureAwait(false);
            }

            if (change.Action == "merge")
            {
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT OR IGNORE INTO memory_sources(memory_id,run_id,ticket_id,ticket_version,workflow_revision,workflow_step,evidence,files)
                    SELECT @target,run_id,ticket_id,ticket_version,workflow_revision,workflow_step,evidence,files
                    FROM memory_sources WHERE memory_id=@Id
                    """, args, tx, cancellationToken: ct)).ConfigureAwait(false);
            }

            return true;
        }, ct).ConfigureAwait(false);
    }

    public async Task<MemoryPage> ListPageAsync(string project, MemoryListQuery query, CancellationToken ct = default)
    {
        var limit = Math.Clamp(query.Limit, 1, 200);
        var offset = Math.Max(0, query.Offset);
        var states = ParseStateFilter(query.State);
        var kind = string.IsNullOrWhiteSpace(query.Kind) ? null : query.Kind.Trim();
        var step = string.IsNullOrWhiteSpace(query.Step) ? null : query.Step.Trim();

        int pendingCount;
        int verifiedCount;
        int archivedCount;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            var counts = await c.QueryAsync<StateCountRow>(new CommandDefinition(
                """
                SELECT state AS State, COUNT(*) AS Count
                FROM memories
                WHERE project_id = @project AND merged_into IS NULL
                GROUP BY state
                """,
                new
                {
                    project,
                },
                cancellationToken: ct)).ConfigureAwait(false);
            var byState = counts.ToDictionary(r => r.State, r => (int)r.Count, StringComparer.Ordinal);
            pendingCount = byState.GetValueOrDefault("candidate");
            verifiedCount = byState.GetValueOrDefault("verified");
            archivedCount = byState.GetValueOrDefault("archived");
        }

        var terms = Words().Matches(VietFold.Fold(query.Query)).Select(m => m.Value).Distinct(StringComparer.Ordinal).Take(16).ToList();
        var match = string.Join(" OR ", terms.Select(t => $"\"{t}\""));
        if (match.Length == 0 && !string.IsNullOrWhiteSpace(query.Query))
        {
            return new MemoryPage([], 0, pendingCount, verifiedCount, archivedCount, limit, offset);
        }

        List<MemoryItem> pageItems;
        int totalCount;
        if (match.Length > 0)
        {
            List<MemoryItem> lexical;
            await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
            {
                var rows = await c.QueryAsync<MemoryItem>(new CommandDefinition(
                    """
                    SELECT m.id,m.body,m.kind,m.state,m.revision,m.updated_at AS UpdatedAt,
                      (SELECT json_group_array(json_object('ticketId',ticket_id,'version',ticket_version,'runId',run_id,
                        'revision',workflow_revision,'step',workflow_step,'evidence',evidence,'files',json(files))) FROM memory_sources WHERE memory_id=m.id) AS Sources
                    FROM memories m JOIN memory_fts ON memory_fts.rowid=m.rowid
                    WHERE m.project_id=@project AND m.merged_into IS NULL AND memory_fts MATCH @match
                    ORDER BY rank, m.updated_at DESC, m.rowid DESC
                    """,
                    new
                    {
                        project,
                        match,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);
                lexical = rows.ToList();
            }

            var semantic = await vectors.FindAsync(project, query.Query!, ct).ConfigureAwait(false);
            var fused = Fuse(lexical, semantic);
            var filtered = ApplyFilters(fused, states, kind, step);
            totalCount = filtered.Count;
            pageItems = filtered.Skip(offset).Take(limit).ToList();
        }
        else
        {
            var hasStates = states.Count > 0;
            var stateClause = hasStates ? "AND m.state IN @stateList" : "";
            var kindClause = kind is not null ? "AND LOWER(m.kind) = LOWER(@kind)" : "";
            var stepClause = step is not null
                ? "AND EXISTS (SELECT 1 FROM memory_sources ms WHERE ms.memory_id = m.id AND LOWER(ms.workflow_step) = LOWER(@step))"
                : "";
            var stateList = states.ToArray();

            await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
            totalCount = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                $"""
                SELECT COUNT(*)
                FROM memories m
                WHERE m.project_id = @project AND m.merged_into IS NULL
                {stateClause} {kindClause} {stepClause}
                """,
                new
                {
                    project,
                    stateList,
                    kind,
                    step,
                },
                cancellationToken: ct)).ConfigureAwait(false);

            var rows = await c.QueryAsync<MemoryItem>(new CommandDefinition(
                $"""
                SELECT m.id,m.body,m.kind,m.state,m.revision,m.updated_at AS UpdatedAt,
                  (SELECT json_group_array(json_object('ticketId',ticket_id,'version',ticket_version,'runId',run_id,
                    'revision',workflow_revision,'step',workflow_step,'evidence',evidence,'files',json(files))) FROM memory_sources WHERE memory_id=m.id) AS Sources
                FROM memories m
                WHERE m.project_id = @project AND m.merged_into IS NULL
                {stateClause} {kindClause} {stepClause}
                ORDER BY CASE WHEN m.state = 'candidate' THEN 0 WHEN m.state = 'verified' THEN 1 ELSE 2 END,
                         m.updated_at DESC, m.rowid DESC
                LIMIT @limit OFFSET @offset
                """,
                new
                {
                    project,
                    stateList,
                    kind,
                    step,
                    limit,
                    offset,
                },
                cancellationToken: ct)).ConfigureAwait(false);
            pageItems = rows.ToList();
        }

        await EnrichItemsAsync(project, pageItems, ct).ConfigureAwait(false);
        return new MemoryPage(pageItems, totalCount, pendingCount, verifiedCount, archivedCount, limit, offset);
    }

    public async Task<List<MemoryItem>> ListAsync(string project, string? query, bool verified, CancellationToken ct)
    {
        var terms = Words().Matches(VietFold.Fold(query)).Select(m => m.Value).Distinct(StringComparer.Ordinal).Take(16).ToList();
        var match = string.Join(" OR ", terms.Select(t => $"\"{t}\""));
        if (match.Length == 0 && (verified || !string.IsNullOrWhiteSpace(query)))
        {
            return [];
        }

        var search = match.Length > 0;
        List<MemoryItem> lexical;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            var rows = await c.QueryAsync<MemoryItem>(new CommandDefinition($"""
                SELECT m.id,m.body,m.kind,m.state,m.revision,m.updated_at AS UpdatedAt,
                  (SELECT json_group_array(json_object('ticketId',ticket_id,'version',ticket_version,'runId',run_id,
                    'revision',workflow_revision,'step',workflow_step,'evidence',evidence,'files',json(files))) FROM memory_sources WHERE memory_id=m.id) AS Sources
                FROM memories m {(search ? "JOIN memory_fts ON memory_fts.rowid=m.rowid" : "")}
                WHERE project_id=@project AND (@verified=0 OR state='verified') AND merged_into IS NULL
                {(search ? "AND memory_fts MATCH @match ORDER BY rank," : "ORDER BY")} m.updated_at DESC,m.rowid DESC
                """, new
            {
                project,
                verified,
                match,
            }, cancellationToken: ct)).ConfigureAwait(false);
            lexical = rows.ToList();
        }

        var items = search
            ? Fuse(lexical, await vectors.FindAsync(project, query!, ct).ConfigureAwait(false))
            : lexical;
        await EnrichItemsAsync(project, items, ct).ConfigureAwait(false);
        return items;
    }

    internal async Task<List<MemoryItem>> RelatedAsync(string project, string id, int revision, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var text = await c.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT body FROM memories WHERE project_id=@project AND id=@id AND revision=@revision
              AND state='verified' AND merged_into IS NULL
            """, new
        {
            project,
            id,
            revision,
        }, cancellationToken: ct)).ConfigureAwait(false);
        if (text is null)
        {
            return [];
        }

        var nearest = await vectors.FindAsync(project, text, ct).ConfigureAwait(false);
        var related = nearest.Where(m => m.Id != id).Take(3).ToList();
        await EnrichItemsAsync(project, related, ct).ConfigureAwait(false);
        return related;
    }

    internal static List<MemoryItem> Fuse(List<MemoryItem> lexical, List<MemoryItem> semantic)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var list in new[] { lexical, semantic })
        {
            for (var i = 0; i < list.Count; i++)
            {
                var id = list[i].Id;
                scores[id] = scores.GetValueOrDefault(id) + 1.0 / (61 + i);
            }
        }

        return [.. lexical.Concat(semantic).DistinctBy(m => m.Id).OrderByDescending(m => scores[m.Id])];
    }

    public Task<IReadOnlyList<string>> RecallAsync(string projectId, string query, CancellationToken ct = default) =>
        RecallAsync(projectId, query, null, ct);

    public async Task<IReadOnlyList<string>> RecallAsync(string projectId, string query, string? ticketId, CancellationToken ct = default)
    {
        var list = await ListAsync(projectId, query, true, ct).ConfigureAwait(false);
        var recalled = list.Take(5).ToList();
        if (recalled.Count > 0)
        {
            var now = time.GetUtcNow();
            var recalledAt = now.ToUnixTimeMilliseconds();
            var ticketValue = string.IsNullOrWhiteSpace(ticketId) ? "" : ticketId;
            await db.WriteAsync(async (c, tx) =>
            {
                foreach (var item in recalled)
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        INSERT INTO memory_recalls(id, memory_id, ticket_id, recalled_at)
                        VALUES (@id, @memoryId, @ticketId, @recalledAt)
                        """,
                        new
                        {
                            id = Ulid.NewUlid(now),
                            memoryId = item.Id,
                            ticketId = ticketValue,
                            recalledAt,
                        },
                        tx,
                        cancellationToken: ct)).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
        }

        return [.. recalled.Select(m => m.Body)];
    }

    public async Task<int> CountVerifiedAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM memories
            WHERE project_id=@project AND state='verified' AND merged_into IS NULL
            """, new
        {
            project = projectId,
        }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ConversationSnippet>> SearchConversationsAsync(
        string projectId,
        string query,
        string? ticketKey = null,
        int limit = 5,
        CancellationToken ct = default) =>
        conversations.SearchForAgentAsync(projectId, query, ticketKey, limit, ct);

    private async Task EnrichItemsAsync(string project, List<MemoryItem> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return;
        }

        var ids = items.Select(i => i.Id).ToArray();
        Dictionary<string, RecallSummaryRow> recalls;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            var rows = await c.QueryAsync<RecallSummaryRow>(new CommandDefinition(
                """
                SELECT
                    r.memory_id AS MemoryId,
                    COUNT(*) AS RecallCount,
                    MAX(r.recalled_at) AS LastRecalledAt,
                    (SELECT r2.ticket_id FROM memory_recalls r2
                     WHERE r2.memory_id = r.memory_id AND r2.ticket_id <> ''
                     ORDER BY r2.recalled_at DESC, r2.id DESC LIMIT 1) AS LastTicketId
                FROM memory_recalls r
                WHERE r.memory_id IN @ids
                GROUP BY r.memory_id
                """,
                new
                {
                    ids,
                },
                cancellationToken: ct)).ConfigureAwait(false);
            recalls = rows.ToDictionary(r => r.MemoryId, StringComparer.Ordinal);
        }

        Dictionary<string, TicketCardDto> ticketMap;
        try
        {
            var list = await tickets.ListAsync(project, ct).ConfigureAwait(false);
            ticketMap = list.ToDictionary(t => t.Id, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ticketMap = new Dictionary<string, TicketCardDto>(StringComparer.Ordinal);
        }

        foreach (var item in items)
        {
            ExtractSourceMetadata(item, ticketMap);
            if (recalls.TryGetValue(item.Id, out var summary))
            {
                item.RecallCount = (int)summary.RecallCount;
                item.LastRecalledAt = summary.LastRecalledAt;
                if (!string.IsNullOrWhiteSpace(summary.LastTicketId))
                {
                    item.LastRecalledTicketId = summary.LastTicketId;
                    if (ticketMap.TryGetValue(summary.LastTicketId, out var recalledTicket))
                    {
                        item.LastRecalledTicketKey = recalledTicket.IssueKey;
                    }
                }
            }
        }
    }

    private static void ExtractSourceMetadata(MemoryItem item, Dictionary<string, TicketCardDto> ticketMap)
    {
        if (string.IsNullOrWhiteSpace(item.Sources))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(item.Sources);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var src in doc.RootElement.EnumerateArray())
            {
                if (src.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (item.TicketId is null
                    && src.TryGetProperty("ticketId", out var tidProp)
                    && tidProp.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(tidProp.GetString()))
                {
                    item.TicketId = tidProp.GetString();
                    if (ticketMap.TryGetValue(item.TicketId!, out var ticket))
                    {
                        item.TicketKey = ticket.IssueKey;
                        item.TicketTitle = ticket.Title;
                    }
                }

                if (item.WorkflowStep is null
                    && src.TryGetProperty("step", out var stepProp)
                    && stepProp.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(stepProp.GetString()))
                {
                    item.WorkflowStep = stepProp.GetString();
                }

                if (src.TryGetProperty("files", out var filesProp) && filesProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in filesProp.EnumerateArray())
                    {
                        if (f.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(f.GetString()))
                        {
                            files.Add(f.GetString()!);
                        }
                    }
                }
            }

            item.FileCount = files.Count;
        }
        catch (JsonException)
        {
            // Ignore malformed source JSON.
        }
    }

    private static HashSet<string> ParseStateFilter(string? raw)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = part.ToLowerInvariant();
            if (normalized is "candidate" or "verified" or "archived")
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static List<MemoryItem> ApplyFilters(List<MemoryItem> items, HashSet<string> states, string? kind, string? step)
    {
        IEnumerable<MemoryItem> filtered = items;
        if (states.Count > 0)
        {
            filtered = filtered.Where(i => states.Contains(i.State));
        }

        if (kind is not null)
        {
            filtered = filtered.Where(i => string.Equals(i.Kind, kind, StringComparison.OrdinalIgnoreCase));
        }

        if (step is not null)
        {
            filtered = filtered.Where(i => SourceHasStep(i.Sources, step));
        }

        return filtered.ToList();
    }

    private static bool SourceHasStep(string sourcesJson, string step)
    {
        if (string.IsNullOrWhiteSpace(sourcesJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(sourcesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var src in doc.RootElement.EnumerateArray())
            {
                if (src.ValueKind == JsonValueKind.Object
                    && src.TryGetProperty("step", out var prop)
                    && prop.ValueKind == JsonValueKind.String
                    && string.Equals(prop.GetString(), step, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }
}
