using Dapper;
using KanbanShift.Infrastructure.Sqlite;

namespace KanbanShift.Modules.Git;

internal sealed record ReviewCommentRecord
{
    public required string Id { get; init; }
    public required string TicketId { get; init; }
    public required string Path { get; init; }
    public required string Side { get; init; }
    public required int Line { get; init; }
    public required int EndLine { get; init; }
    public required string Snippet { get; init; }
    public required string ContextBefore { get; init; }
    public required string ContextAfter { get; init; }
    public required string Body { get; init; }
    public required string Source { get; init; }
    public string? Author { get; init; }
    public string State { get; init; } = "open";
    public string? ExternalId { get; init; }
    public string? Url { get; init; }
    public required long CreatedAt { get; init; }
    public long? SentAt { get; init; }
}

internal sealed class ReviewCommentStore(SqliteDatabase db)
{
    private const string Columns = """
        id, ticket_id AS TicketId, path, side, line, end_line AS EndLine,
        snippet, context_before AS ContextBefore, context_after AS ContextAfter,
        body, source, author, state, external_id AS ExternalId, url,
        created_at AS CreatedAt, sent_at AS SentAt
        """;

    private const string InsertSql = """
        INSERT INTO review_comments (
            id, ticket_id, path, side, line, end_line, snippet, context_before, context_after,
            body, source, author, state, external_id, url, created_at, sent_at
        )
        VALUES (
            @Id, @TicketId, @Path, @Side, @Line, @EndLine, @Snippet, @ContextBefore, @ContextAfter,
            @Body, @Source, @Author, @State, @ExternalId, @Url, @CreatedAt, @SentAt
        )
        """;

    private const string UpsertSql = InsertSql + "\n" + """
        ON CONFLICT (ticket_id, source, external_id) WHERE external_id IS NOT NULL
        DO UPDATE SET
            path = excluded.path,
            side = excluded.side,
            line = excluded.line,
            end_line = excluded.end_line,
            snippet = excluded.snippet,
            context_before = excluded.context_before,
            context_after = excluded.context_after,
            body = excluded.body,
            author = excluded.author,
            state = excluded.state,
            url = excluded.url,
            sent_at = excluded.sent_at
        WHERE review_comments.state <> 'resolved'
        """;

    public async Task<IReadOnlyList<ReviewCommentRecord>> ListAsync(string ticketId, CancellationToken ct = default)
    {
        using var connection = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var comments = await connection.QueryAsync<ReviewCommentRecord>(new CommandDefinition(
            $"SELECT {Columns} FROM review_comments WHERE ticket_id = @ticketId ORDER BY created_at, rowid",
            new { ticketId },
            cancellationToken: ct)).ConfigureAwait(false);

        return comments.AsList();
    }

    public async Task<ReviewCommentRecord?> GetAsync(string id, CancellationToken ct = default)
    {
        using var connection = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await connection.QuerySingleOrDefaultAsync<ReviewCommentRecord>(new CommandDefinition(
            $"SELECT {Columns} FROM review_comments WHERE id = @id",
            new { id },
            cancellationToken: ct)).ConfigureAwait(false);
    }

    public Task AddAsync(ReviewCommentRecord comment, CancellationToken ct = default) =>
        db.WriteAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
            InsertSql, comment, transaction, cancellationToken: ct)), ct);

    public Task UpdateAsync(string id, string body, string state, CancellationToken ct = default) =>
        db.WriteAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
            "UPDATE review_comments SET body = @body, state = @state WHERE id = @id",
            new { id, body, state },
            transaction,
            cancellationToken: ct)), ct);

    public Task DeleteAsync(string id, CancellationToken ct = default) =>
        db.WriteAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM review_comments WHERE id = @id",
            new { id },
            transaction,
            cancellationToken: ct)), ct);

    public Task MarkSentAsync(IReadOnlyList<string> ids, CancellationToken ct = default) =>
        db.WriteAsync(async (connection, transaction) =>
        {
            var sentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            foreach (var id in ids)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE review_comments SET state = 'sent', sent_at = @sentAt
                    WHERE id = @id AND state = 'open'
                    """,
                    new { id, sentAt },
                    transaction,
                    cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct);

    public Task UpsertExternalAsync(IReadOnlyList<ReviewCommentRecord> comments, CancellationToken ct = default) =>
        db.WriteAsync(async (connection, transaction) =>
        {
            foreach (var comment in comments)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    UpsertSql, comment, transaction, cancellationToken: ct)).ConfigureAwait(false);
            }
        }, ct);
}
