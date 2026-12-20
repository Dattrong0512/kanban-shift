using System.Text.RegularExpressions;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.Memory.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Tickets.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Memory;

internal sealed record ConversationIndexingStatus(bool Enabled, int ConversationCount, int TurnCount);

internal sealed record ConversationTurnInput(int? Seq, string Role, long At, string Text);

internal sealed record ConversationUpsertRequest(
    string ProjectId,
    string Source,
    string SourceKey,
    string Provider,
    string? CliSessionId,
    string? TicketId,
    string? TicketKey,
    string? WorkflowStep,
    string? TranscriptPath,
    long StartedAt,
    long UpdatedAt,
    long NewIndexedOffset,
    bool TranscriptMissing,
    bool ResetExistingTurns,
    IReadOnlyList<ConversationTurnInput> Turns,
    long? ExpectedOffset = null);

internal sealed record ConversationSearchQuery(
    string? Query = null,
    string? Provider = null,
    string? Step = null,
    int? Days = null,
    int Limit = 20,
    int Offset = 0);

internal sealed record SnippetHighlight(int Start, int Length);

internal sealed record ConversationMatchDto(
    string ConversationId,
    string Source,
    string Provider,
    string? CliSessionId,
    string? TicketId,
    string? TicketKey,
    string? TicketTitle,
    string? WorkflowStep,
    long StartedAt,
    long UpdatedAt,
    bool TranscriptMissing,
    int TurnCount,
    int? MatchedTurnSeq,
    string? MatchedRole,
    long? MatchedAt,
    string Snippet,
    IReadOnlyList<SnippetHighlight> Highlights);

internal sealed record ConversationTicketGroupDto(
    string? TicketId,
    string? TicketKey,
    string? TicketTitle,
    long LatestUpdatedAt,
    int MatchCount,
    IReadOnlyList<ConversationMatchDto> Conversations);

internal sealed record ConversationSearchResponse(
    IReadOnlyList<ConversationTicketGroupDto> Groups,
    int TotalConversations,
    int Limit,
    int Offset,
    bool IndexingEnabled);

internal sealed record ConversationTurnDto(string Id, int Seq, string Role, long At, string Text);

internal sealed record ConversationDetailDto(
    string Id,
    string ProjectId,
    string Source,
    string Provider,
    string? CliSessionId,
    string? TicketId,
    string? TicketKey,
    string? TicketTitle,
    string? WorkflowStep,
    long StartedAt,
    long UpdatedAt,
    bool TranscriptMissing,
    bool CanResume,
    IReadOnlyList<ConversationTurnDto> Turns);

internal sealed record ConversationCheckpoint(
    string Id,
    long IndexedOffset,
    bool TranscriptMissing,
    string? TranscriptPath,
    string? CliSessionId);

internal sealed partial class ConversationStore(
    SqliteDatabase db,
    SecretRedactor redactor,
    ITickets tickets,
    TimeProvider time) : IProjectRemovalHook
{
    private const int DefaultSnippetRadius = 110;
    private const int MaxSnippetLength = 260;
    private const int MaxAgentSnippetLength = 500;
    private const int MaxSearchTerms = 12;

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();

    private sealed class SearchRow
    {
        public string Id { get; init; } = "";
        public string Source { get; init; } = "";
        public string Provider { get; init; } = "";
        public string? CliSessionId { get; init; }
        public string? TicketId { get; init; }
        public string? TicketKey { get; init; }
        public string? WorkflowStep { get; init; }
        public long StartedAt { get; init; }
        public long UpdatedAt { get; init; }
        public long TranscriptMissing { get; init; }
        public long TurnCount { get; init; }
        public int? MatchedTurnSeq { get; init; }
        public string? MatchedRole { get; init; }
        public long? MatchedAt { get; init; }
        public string? MatchedText { get; init; }
        public long TotalCount { get; init; }
    }

    private sealed class DetailHeaderRow
    {
        public string Id { get; init; } = "";
        public string ProjectId { get; init; } = "";
        public string Source { get; init; } = "";
        public string Provider { get; init; } = "";
        public string? CliSessionId { get; init; }
        public string? TicketId { get; init; }
        public string? TicketKey { get; init; }
        public string? WorkflowStep { get; init; }
        public string? TranscriptPath { get; init; }
        public long StartedAt { get; init; }
        public long UpdatedAt { get; init; }
        public long TranscriptMissing { get; init; }
    }

    private sealed class DetailTurnRow
    {
        public string Id { get; init; } = "";
        public long Seq { get; init; }
        public string Role { get; init; } = "";
        public long At { get; init; }
        public string Text { get; init; } = "";
    }

    private sealed class AgentSearchRow
    {
        public string ConversationId { get; init; } = "";
        public string? TicketKey { get; init; }
        public string Provider { get; init; } = "";
        public string? WorkflowStep { get; init; }
        public string Role { get; init; } = "";
        public long At { get; init; }
        public string Text { get; init; } = "";
    }

    public Task OnProjectRemovedAsync(string projectId, CancellationToken ct = default) =>
        DeleteProjectDataAsync(projectId, includeSettings: true, ct);

    public async Task<bool> IsIndexingEnabledAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var value = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT conversation_indexing_enabled FROM project_memory_settings WHERE project_id = @projectId",
            new
            {
                projectId,
            },
            cancellationToken: ct)).ConfigureAwait(false);
        return value is null || value == 1;
    }

    public async Task<ConversationIndexingStatus> GetIndexingStatusAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var enabledValue = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT conversation_indexing_enabled FROM project_memory_settings WHERE project_id = @projectId",
            new
            {
                projectId,
            },
            cancellationToken: ct)).ConfigureAwait(false);
        var convCount = await c.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM conversations WHERE project_id = @projectId",
            new
            {
                projectId,
            },
            cancellationToken: ct)).ConfigureAwait(false);
        var turnCount = await c.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            SELECT COUNT(*) FROM conversation_turns t
            JOIN conversations c ON c.id = t.conversation_id
            WHERE c.project_id = @projectId
            """,
            new
            {
                projectId,
            },
            cancellationToken: ct)).ConfigureAwait(false);

        return new ConversationIndexingStatus(enabledValue is null || enabledValue == 1, (int)convCount, (int)turnCount);
    }

    public async Task<ConversationIndexingStatus> SetIndexingEnabledAsync(string projectId, bool enabled, CancellationToken ct = default)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO project_memory_settings(project_id, conversation_indexing_enabled, updated_at)
            VALUES (@projectId, @enabled, @now)
            ON CONFLICT(project_id) DO UPDATE SET conversation_indexing_enabled = @enabled, updated_at = @now
            """,
            new
            {
                projectId,
                enabled = enabled ? 1 : 0,
                now,
            },
            tx,
            cancellationToken: ct)), ct).ConfigureAwait(false);

        return await GetIndexingStatusAsync(projectId, ct).ConfigureAwait(false);
    }

    public Task ClearProjectAsync(string projectId, CancellationToken ct = default) =>
        DeleteProjectDataAsync(projectId, includeSettings: false, ct);

    public Task<ConversationCheckpoint?> GetCheckpointAsync(string projectId, string sourceKey, CancellationToken ct = default) =>
        GetCheckpointAsync(projectId, sourceKey, null, null, ct);

    public async Task<ConversationCheckpoint?> GetCheckpointAsync(
        string projectId, string sourceKey, string? provider, string? transcriptPath, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QuerySingleOrDefaultAsync<(string Id, long IndexedOffset, long TranscriptMissing, string? TranscriptPath, string? CliSessionId)>(new CommandDefinition(
            """
            SELECT id, indexed_offset, transcript_missing, transcript_path, cli_session_id
            FROM conversations
            WHERE project_id = @projectId AND (source_key = @sourceKey
                OR (source = 'terminal' AND provider = @provider AND transcript_path = @transcriptPath))
            ORDER BY source_key = @sourceKey DESC LIMIT 1
            """,
            new
            {
                projectId,
                sourceKey,
                provider,
                transcriptPath,
            },
            cancellationToken: ct)).ConfigureAwait(false);

        if (string.IsNullOrEmpty(row.Id))
        {
            return null;
        }

        return new ConversationCheckpoint(row.Id, row.IndexedOffset, row.TranscriptMissing == 1, row.TranscriptPath, row.CliSessionId);
    }

    public async Task<string?> UpsertConversationTurnsAsync(ConversationUpsertRequest request, CancellationToken ct = default)
    {
        if (!await IsIndexingEnabledAsync(request.ProjectId, ct).ConfigureAwait(false))
        {
            return null;
        }

        // Redact EVERY turn through SecretRedactor BEFORE writing anything to SQLite (Q1, D12, D22).
        var prepared = new List<(int? Seq, string Role, long At, string Text, string Folded)>(request.Turns.Count);
        foreach (var turn in request.Turns)
        {
            if (turn.Role is not ("user" or "assistant" or "tool"))
            {
                continue;
            }

            var redacted = redactor.Redact(turn.Text).Trim();
            if (redacted.Length == 0)
            {
                continue;
            }

            prepared.Add((turn.Seq, turn.Role, turn.At, redacted, VietFold.Fold(redacted)));
        }

        return await db.WriteAsync(async (c, tx) =>
        {
            // Re-check setting inside the writer transaction to prevent races with toggle-OFF.
            var enabledValue = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT conversation_indexing_enabled FROM project_memory_settings WHERE project_id = @projectId",
                new
                {
                    projectId = request.ProjectId,
                },
                tx,
                cancellationToken: ct)).ConfigureAwait(false);
            if (enabledValue == 0)
            {
                return null;
            }

            var cliSessionId = string.IsNullOrWhiteSpace(request.CliSessionId) ? null : request.CliSessionId;
            var existing = await c.QuerySingleOrDefaultAsync<(string Id, string SourceKey, long IndexedOffset)>(new CommandDefinition(
                """
                SELECT id, source_key, indexed_offset FROM conversations
                WHERE project_id = @projectId AND
                    (source_key = @sourceKey OR (provider = @provider AND cli_session_id = @cliSessionId))
                ORDER BY cli_session_id = @cliSessionId DESC LIMIT 1
                """,
                new
                {
                    projectId = request.ProjectId,
                    sourceKey = request.SourceKey,
                    provider = request.Provider,
                    cliSessionId,
                },
                tx,
                cancellationToken: ct)).ConfigureAwait(false);

            var conversationId = existing.Id;
            var switchingSource = conversationId is not null && existing.SourceKey != request.SourceKey;
            if (switchingSource)
            {
                // Workflow sequence numbers and transcript byte offsets cannot be mixed.
                // Replace the full view only when the new source covers at least as many turns.
                var count = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM conversation_turns WHERE conversation_id = @conversationId",
                    new { conversationId }, tx, cancellationToken: ct)).ConfigureAwait(false);
                if (prepared.Count < count || (prepared.Count == count && request.Source == "workflow"))
                {
                    return null;
                }
            }
            else if (request.ExpectedOffset is { } expected && existing.IndexedOffset != expected)
            {
                // A concurrent pass already advanced the cursor. Do not append an overlapping batch.
                return null;
            }

            if (conversationId is null)
            {
                if (prepared.Count == 0 && !request.TranscriptMissing)
                {
                    return null;
                }

                conversationId = Ulid.NewUlid(time.GetUtcNow());
                await c.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO conversations(
                        id, project_id, source, source_key, provider, cli_session_id, ticket_id, ticket_key,
                        workflow_step, transcript_path, started_at, updated_at, indexed_offset, transcript_missing)
                    VALUES (
                        @id, @projectId, @source, @sourceKey, @provider, @cliSessionId, @ticketId, @ticketKey,
                        @workflowStep, @transcriptPath, @startedAt, @updatedAt, @offset, @missing)
                    """,
                    new
                    {
                        id = conversationId,
                        projectId = request.ProjectId,
                        source = request.Source,
                        sourceKey = request.SourceKey,
                        provider = request.Provider,
                        cliSessionId,
                        ticketId = request.TicketId,
                        ticketKey = request.TicketKey,
                        workflowStep = request.WorkflowStep,
                        transcriptPath = request.TranscriptPath,
                        startedAt = request.StartedAt,
                        updatedAt = request.UpdatedAt,
                        offset = request.NewIndexedOffset,
                        missing = request.TranscriptMissing ? 1 : 0,
                    },
                    tx,
                    cancellationToken: ct)).ConfigureAwait(false);
            }
            else
            {
                if (request.ResetExistingTurns || switchingSource)
                {
                    await c.ExecuteAsync(new CommandDefinition(
                        "DELETE FROM conversation_turns WHERE conversation_id = @id",
                        new
                        {
                            id = conversationId,
                        },
                        tx,
                        cancellationToken: ct)).ConfigureAwait(false);
                }

                await c.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE conversations
                    SET source_key = @sourceKey, source = @source, cli_session_id = COALESCE(@cliSessionId, cli_session_id),
                        ticket_id = COALESCE(@ticketId, ticket_id),
                        ticket_key = COALESCE(@ticketKey, ticket_key),
                        workflow_step = COALESCE(@workflowStep, workflow_step),
                        transcript_path = COALESCE(@transcriptPath, transcript_path),
                        updated_at = MAX(updated_at, @updatedAt),
                        indexed_offset = CASE WHEN @reset = 1 THEN @offset ELSE MAX(indexed_offset, @offset) END,
                        transcript_missing = @missing
                    WHERE id = @id
                    """,
                    new
                    {
                        id = conversationId,
                        sourceKey = request.SourceKey,
                        source = request.Source,
                        cliSessionId,
                        ticketId = request.TicketId,
                        ticketKey = request.TicketKey,
                        workflowStep = request.WorkflowStep,
                        transcriptPath = request.TranscriptPath,
                        updatedAt = request.UpdatedAt,
                        reset = request.ResetExistingTurns || switchingSource ? 1 : 0,
                        offset = request.NewIndexedOffset,
                        missing = request.TranscriptMissing ? 1 : 0,
                    },
                    tx,
                    cancellationToken: ct)).ConfigureAwait(false);
            }

            if (prepared.Count > 0)
            {
                var nextSeq = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COALESCE(MAX(seq), 0) + 1 FROM conversation_turns WHERE conversation_id = @id",
                    new
                    {
                        id = conversationId,
                    },
                    tx,
                    cancellationToken: ct)).ConfigureAwait(false);

                foreach (var item in prepared)
                {
                    var seq = item.Seq ?? nextSeq++;
                    if (seq >= nextSeq)
                    {
                        nextSeq = seq + 1;
                    }

                    await c.ExecuteAsync(new CommandDefinition(
                        """
                        INSERT INTO conversation_turns(id, conversation_id, seq, role, at, text, folded_text)
                        VALUES (@id, @conversationId, @seq, @role, @at, @text, @folded)
                        ON CONFLICT(conversation_id, seq) DO UPDATE
                        SET role = excluded.role, at = excluded.at, text = excluded.text, folded_text = excluded.folded_text
                        WHERE conversation_turns.text <> excluded.text OR conversation_turns.role <> excluded.role
                        """,
                        new
                        {
                            id = Ulid.NewUlid(time.GetUtcNow()),
                            conversationId,
                            seq,
                            role = item.Role,
                            at = item.At,
                            text = item.Text,
                            folded = item.Folded,
                        },
                        tx,
                        cancellationToken: ct)).ConfigureAwait(false);
                }
            }

            return conversationId;
        }, ct).ConfigureAwait(false);
    }

    public async Task MarkTranscriptMissingAsync(string conversationId, CancellationToken ct = default)
    {
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE conversations SET transcript_missing = 1 WHERE id = @id",
            new
            {
                id = conversationId,
            },
            tx,
            cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    public async Task<ConversationSearchResponse> SearchAsync(string projectId, ConversationSearchQuery query, CancellationToken ct = default)
    {
        var limit = Math.Clamp(query.Limit, 1, 100);
        var offset = Math.Max(0, query.Offset);
        var indexingEnabled = await IsIndexingEnabledAsync(projectId, ct).ConfigureAwait(false);

        var provider = string.IsNullOrWhiteSpace(query.Provider) ? null : query.Provider.Trim();
        var step = string.IsNullOrWhiteSpace(query.Step) ? null : query.Step.Trim();
        long? sinceMs = query.Days is > 0 and var days
            ? time.GetUtcNow().ToUnixTimeMilliseconds() - (days * 86_400_000L)
            : null;

        var terms = ExtractQueryTerms(query.Query);
        var hasQuery = !string.IsNullOrWhiteSpace(query.Query);
        if (hasQuery && terms.Count == 0)
        {
            return new ConversationSearchResponse([], 0, limit, offset, indexingEnabled);
        }

        List<SearchRow> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            if (terms.Count > 0)
            {
                var match = BuildFtsQuery(terms);
                rows = [.. await c.QueryAsync<SearchRow>(new CommandDefinition(
                    """
                    WITH hits AS (
                        SELECT
                            t.conversation_id,
                            t.seq,
                            t.role,
                            t.at,
                            t.text,
                            conversation_turns_fts.rank AS score
                        FROM conversation_turns_fts
                        JOIN conversation_turns t ON t.rowid = conversation_turns_fts.rowid
                        JOIN conversations c ON c.id = t.conversation_id
                        WHERE conversation_turns_fts MATCH @match
                          AND c.project_id = @projectId
                          AND (@provider IS NULL OR c.provider = @provider)
                          AND (@step IS NULL OR (@step = 'terminal' AND c.source = 'terminal' AND c.workflow_step IS NULL) OR c.workflow_step = @step)
                          AND (@sinceMs IS NULL OR c.updated_at >= @sinceMs)
                    ),
                    matched AS (
                        SELECT
                            conversation_id,
                            seq,
                            role,
                            at,
                            text,
                            score,
                            ROW_NUMBER() OVER (PARTITION BY conversation_id ORDER BY score, seq) AS rn
                        FROM hits
                    )
                    SELECT
                        c.id AS Id,
                        c.source AS Source,
                        c.provider AS Provider,
                        c.cli_session_id AS CliSessionId,
                        c.ticket_id AS TicketId,
                        c.ticket_key AS TicketKey,
                        c.workflow_step AS WorkflowStep,
                        c.started_at AS StartedAt,
                        c.updated_at AS UpdatedAt,
                        c.transcript_missing AS TranscriptMissing,
                        (SELECT COUNT(*) FROM conversation_turns ct WHERE ct.conversation_id = c.id) AS TurnCount,
                        m.seq AS MatchedTurnSeq,
                        m.role AS MatchedRole,
                        m.at AS MatchedAt,
                        m.text AS MatchedText,
                        COUNT(*) OVER () AS TotalCount
                    FROM matched m
                    JOIN conversations c ON c.id = m.conversation_id
                    WHERE m.rn = 1
                    ORDER BY m.score, c.updated_at DESC
                    LIMIT @limit OFFSET @offset
                    """,
                    new
                    {
                        match,
                        projectId,
                        provider,
                        step,
                        sinceMs,
                        limit,
                        offset,
                    },
                    cancellationToken: ct)).ConfigureAwait(false)];
            }
            else
            {
                rows = [.. await c.QueryAsync<SearchRow>(new CommandDefinition(
                    """
                    SELECT
                        c.id AS Id,
                        c.source AS Source,
                        c.provider AS Provider,
                        c.cli_session_id AS CliSessionId,
                        c.ticket_id AS TicketId,
                        c.ticket_key AS TicketKey,
                        c.workflow_step AS WorkflowStep,
                        c.started_at AS StartedAt,
                        c.updated_at AS UpdatedAt,
                        c.transcript_missing AS TranscriptMissing,
                        (SELECT COUNT(*) FROM conversation_turns ct WHERE ct.conversation_id = c.id) AS TurnCount,
                        lt.seq AS MatchedTurnSeq,
                        lt.role AS MatchedRole,
                        lt.at AS MatchedAt,
                        lt.text AS MatchedText,
                        COUNT(*) OVER () AS TotalCount
                    FROM conversations c
                    LEFT JOIN conversation_turns lt ON lt.conversation_id = c.id
                        AND lt.seq = (SELECT MAX(seq) FROM conversation_turns WHERE conversation_id = c.id)
                    WHERE c.project_id = @projectId
                      AND (@provider IS NULL OR c.provider = @provider)
                      AND (@step IS NULL OR (@step = 'terminal' AND c.source = 'terminal' AND c.workflow_step IS NULL) OR c.workflow_step = @step)
                      AND (@sinceMs IS NULL OR c.updated_at >= @sinceMs)
                    ORDER BY c.updated_at DESC, c.id DESC
                    LIMIT @limit OFFSET @offset
                    """,
                    new
                    {
                        projectId,
                        provider,
                        step,
                        sinceMs,
                        limit,
                        offset,
                    },
                    cancellationToken: ct)).ConfigureAwait(false)];
            }
        }

        if (rows.Count == 0)
        {
            return new ConversationSearchResponse([], 0, limit, offset, indexingEnabled);
        }

        var ticketMap = await LoadProjectTicketMapAsync(projectId, ct).ConfigureAwait(false);
        var total = (int)rows[0].TotalCount;
        var matches = new List<ConversationMatchDto>(rows.Count);
        foreach (var row in rows)
        {
            TicketCardDto? ticket = null;
            if (!string.IsNullOrEmpty(row.TicketId))
            {
                ticketMap.TryGetValue(row.TicketId, out ticket);
            }

            var (snippet, highlights) = BuildHighlightedSnippet(row.MatchedText ?? "", terms, MaxSnippetLength);
            matches.Add(new ConversationMatchDto(
                row.Id,
                row.Source,
                row.Provider,
                row.CliSessionId,
                row.TicketId,
                row.TicketKey ?? ticket?.IssueKey,
                ticket?.Title,
                row.WorkflowStep,
                row.StartedAt,
                row.UpdatedAt,
                row.TranscriptMissing == 1,
                (int)row.TurnCount,
                row.MatchedTurnSeq,
                row.MatchedRole,
                row.MatchedAt,
                snippet,
                highlights));
        }

        var groups = new List<ConversationTicketGroupDto>();
        var groupIndex = new Dictionary<string, List<ConversationMatchDto>>(StringComparer.Ordinal);
        var groupOrder = new List<string>();
        foreach (var match in matches)
        {
            var groupKey = match.TicketId ?? match.TicketKey ?? "__unassigned__";
            if (!groupIndex.TryGetValue(groupKey, out var list))
            {
                list = [];
                groupIndex[groupKey] = list;
                groupOrder.Add(groupKey);
            }

            list.Add(match);
        }

        foreach (var key in groupOrder)
        {
            var items = groupIndex[key];
            var first = items[0];
            var latest = items.Max(i => i.UpdatedAt);
            groups.Add(new ConversationTicketGroupDto(
                first.TicketId,
                first.TicketKey,
                first.TicketTitle,
                latest,
                items.Count,
                items));
        }

        return new ConversationSearchResponse(groups, total, limit, offset, indexingEnabled);
    }

    public async Task<ConversationDetailDto?> GetDetailAsync(string projectId, string conversationId, CancellationToken ct = default)
    {
        DetailHeaderRow? header;
        List<ConversationTurnDto> turns;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            header = await c.QuerySingleOrDefaultAsync<DetailHeaderRow>(new CommandDefinition(
                """
                SELECT id AS Id, project_id AS ProjectId, source AS Source, provider AS Provider, cli_session_id AS CliSessionId,
                       ticket_id AS TicketId, ticket_key AS TicketKey, workflow_step AS WorkflowStep, transcript_path AS TranscriptPath,
                       started_at AS StartedAt, updated_at AS UpdatedAt, transcript_missing AS TranscriptMissing
                FROM conversations
                WHERE project_id = @projectId AND id = @conversationId
                """,
                new
                {
                    projectId,
                    conversationId,
                },
                cancellationToken: ct)).ConfigureAwait(false);
            if (header is null)
            {
                return null;
            }

            var turnRows = await c.QueryAsync<DetailTurnRow>(new CommandDefinition(
                """
                SELECT id AS Id, seq AS Seq, role AS Role, at AS At, text AS Text
                FROM conversation_turns
                WHERE conversation_id = @conversationId
                ORDER BY seq ASC
                """,
                new
                {
                    conversationId,
                },
                cancellationToken: ct)).ConfigureAwait(false);
            turns = [.. turnRows.Select(t => new ConversationTurnDto(t.Id, (int)t.Seq, t.Role, t.At, t.Text))];
        }

        var missing = header.TranscriptMissing == 1;
        if (!missing && !string.IsNullOrWhiteSpace(header.TranscriptPath) && !File.Exists(header.TranscriptPath))
        {
            missing = true;
            await MarkTranscriptMissingAsync(header.Id, ct).ConfigureAwait(false);
        }

        string? ticketTitle = null;
        var ticketKey = header.TicketKey;
        if (!string.IsNullOrWhiteSpace(header.TicketId))
        {
            var ticket = await tickets.GetAsync(header.TicketId, ct).ConfigureAwait(false);
            if (ticket is not null && ticket.ProjectId == projectId)
            {
                ticketTitle = ticket.Title;
                ticketKey ??= ticket.IssueKey;
            }
        }

        var canResume = !missing
            && !string.IsNullOrWhiteSpace(header.CliSessionId)
            && !string.IsNullOrWhiteSpace(header.TicketId)
            && header.Provider is "claudeCode" or "codex";

        return new ConversationDetailDto(
            header.Id,
            header.ProjectId,
            header.Source,
            header.Provider,
            header.CliSessionId,
            header.TicketId,
            ticketKey,
            ticketTitle,
            header.WorkflowStep,
            header.StartedAt,
            header.UpdatedAt,
            missing,
            canResume,
            turns);
    }

    public async Task<IReadOnlyList<ConversationSnippet>> SearchForAgentAsync(
        string projectId,
        string query,
        string? ticketKey = null,
        int limit = 5,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 5);
        var terms = ExtractQueryTerms(query);
        if (terms.Count == 0)
        {
            return [];
        }

        var match = BuildFtsQuery(terms);
        var normalizedKey = string.IsNullOrWhiteSpace(ticketKey) ? null : ticketKey.Trim();
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<AgentSearchRow>(new CommandDefinition(
            """
            SELECT
                c.id AS ConversationId,
                c.ticket_key AS TicketKey,
                c.provider AS Provider,
                c.workflow_step AS WorkflowStep,
                t.role AS Role,
                t.at AS At,
                t.text AS Text
            FROM conversation_turns_fts
            JOIN conversation_turns t ON t.rowid = conversation_turns_fts.rowid
            JOIN conversations c ON c.id = t.conversation_id
            WHERE conversation_turns_fts MATCH @match
              AND c.project_id = @projectId
              AND (@ticketKey IS NULL OR LOWER(c.ticket_key) = LOWER(@ticketKey))
            ORDER BY conversation_turns_fts.rank, t.at DESC
            LIMIT @limit
            """,
            new
            {
                match,
                projectId,
                ticketKey = normalizedKey,
                limit = clamped,
            },
            cancellationToken: ct)).ConfigureAwait(false);

        var results = new List<ConversationSnippet>();
        foreach (var row in rows)
        {
            var redacted = redactor.Redact(row.Text);
            var (snippet, _) = BuildHighlightedSnippet(redacted, terms, MaxAgentSnippetLength);
            results.Add(new ConversationSnippet(
                row.ConversationId,
                row.TicketKey,
                row.Provider,
                row.WorkflowStep,
                row.Role,
                row.At,
                snippet));
        }

        return results;
    }

    internal async Task<IReadOnlyList<(string Id, string TranscriptPath)>> ListTrackedTranscriptsAsync(int limit, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<(string Id, string TranscriptPath)>(new CommandDefinition(
            """
            SELECT id AS Id, transcript_path AS TranscriptPath
            FROM conversations
            WHERE transcript_missing = 0 AND transcript_path IS NOT NULL
            ORDER BY updated_at DESC
            LIMIT @limit
            """,
            new
            {
                limit,
            },
            cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows];
    }

    private async Task DeleteProjectDataAsync(string projectId, bool includeSettings, CancellationToken ct)
    {
        await db.WriteAsync(async (c, tx) =>
        {
            // Explicitly delete turns first so AFTER DELETE trigger removes every row from conversation_turns_fts.
            await c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM conversation_turns WHERE conversation_id IN (SELECT id FROM conversations WHERE project_id = @projectId)",
                new
                {
                    projectId,
                },
                tx,
                cancellationToken: ct)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM conversations WHERE project_id = @projectId",
                new
                {
                    projectId,
                },
                tx,
                cancellationToken: ct)).ConfigureAwait(false);
            if (includeSettings)
            {
                await c.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM project_memory_settings WHERE project_id = @projectId",
                    new
                    {
                        projectId,
                    },
                    tx,
                    cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, TicketCardDto>> LoadProjectTicketMapAsync(string projectId, CancellationToken ct)
    {
        try
        {
            var list = await tickets.ListAsync(projectId, ct).ConfigureAwait(false);
            var map = new Dictionary<string, TicketCardDto>(list.Count, StringComparer.Ordinal);
            foreach (var ticket in list)
            {
                map[ticket.Id] = ticket;
            }

            return map;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new Dictionary<string, TicketCardDto>(StringComparer.Ordinal);
        }
    }

    internal static List<string> ExtractQueryTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        return [.. Words().Matches(VietFold.Fold(query))
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxSearchTerms)];
    }

    internal static string BuildFtsQuery(IReadOnlyList<string> terms) =>
        "folded_text:(" + string.Join(" AND ", terms.Select(t => $"\"{t}\"")) + ")";

    internal static (string Snippet, IReadOnlyList<SnippetHighlight> Highlights) BuildHighlightedSnippet(
        string text,
        IReadOnlyList<string> queryTerms,
        int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ("", []);
        }

        var normalized = CollapseWhitespace(text);
        if (normalized.Length == 0)
        {
            return ("", []);
        }

        if (queryTerms.Count == 0)
        {
            var plain = normalized.Length <= maxLength
                ? normalized
                : normalized[..(maxLength - 1)].TrimEnd() + "\u2026";
            return (plain, []);
        }

        var termSet = new HashSet<string>(queryTerms, StringComparer.Ordinal);
        var firstHitIndex = -1;
        foreach (Match m in Words().Matches(normalized))
        {
            if (termSet.Contains(VietFold.Fold(m.Value)))
            {
                firstHitIndex = m.Index;
                break;
            }
        }

        string excerpt;
        if (normalized.Length <= maxLength)
        {
            excerpt = normalized;
        }
        else
        {
            var center = firstHitIndex >= 0 ? firstHitIndex : 0;
            var start = Math.Max(0, center - DefaultSnippetRadius);
            if (start > 0)
            {
                var nextSpace = normalized.IndexOf(' ', start);
                if (nextSpace > start && nextSpace - start < 24)
                {
                    start = nextSpace + 1;
                }
            }

            var len = Math.Min(maxLength - (start > 0 ? 2 : 0), normalized.Length - start);
            var end = start + len;
            if (end < normalized.Length)
            {
                var lastSpace = normalized.LastIndexOf(' ', end - 1, Math.Min(24, len));
                if (lastSpace > start + 16)
                {
                    end = lastSpace;
                }
            }

            var slice = normalized[start..end].Trim();
            excerpt = (start > 0 ? "\u2026" : "") + slice + (end < normalized.Length ? "\u2026" : "");
        }

        var highlights = new List<SnippetHighlight>();
        foreach (Match m in Words().Matches(excerpt))
        {
            if (termSet.Contains(VietFold.Fold(m.Value)))
            {
                highlights.Add(new SnippetHighlight(m.Index, m.Length));
            }
        }

        return (excerpt, highlights);
    }

    private static string CollapseWhitespace(string text)
    {
        var chars = new char[text.Length];
        var len = 0;
        var prevSpace = true;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    chars[len++] = ' ';
                    prevSpace = true;
                }

                continue;
            }

            if (char.IsControl(ch))
            {
                continue;
            }

            chars[len++] = ch;
            prevSpace = false;
        }

        if (len > 0 && chars[len - 1] == ' ')
        {
            len--;
        }

        return new string(chars, 0, len);
    }
}
