using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Git;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KanbanShift.Tests.Git;

public sealed class ReviewCommentStoreTests
{
    private const string ProjectId = "test-project";
    private const string TicketId = "test-ticket";

    [Fact]
    public Task AddsListsUpdatesAndDeletesComments() =>
        WithStoreAsync(VerifyCrudAsync, TestContext.Current.CancellationToken);

    [Fact]
    public Task MarksOnlySelectedOpenCommentsSent() =>
        WithStoreAsync(VerifyMarkSentAsync, TestContext.Current.CancellationToken);

    [Fact]
    public Task UpsertsExternalCommentsAndKeepsResolvedComments() =>
        WithStoreAsync(VerifyExternalUpsertAsync, TestContext.Current.CancellationToken);

    [Fact]
    public Task DeletingATicketDeletesItsComments() =>
        WithStoreAsync(VerifyCascadeAsync, TestContext.Current.CancellationToken);

    private static async Task VerifyCrudAsync(SqliteDatabase db, ReviewCommentStore store, CancellationToken ct)
    {
        var later = NewComment("later") with { CreatedAt = 200 };
        var earlier = NewComment("earlier");

        await store.AddAsync(later, ct);
        await store.AddAsync(earlier, ct);

        var listed = await store.ListAsync(TicketId, ct);
        Assert.Collection(listed, comment => Assert.Equal(earlier, comment), comment => Assert.Equal(later, comment));
        Assert.Empty(await store.ListAsync("another-ticket", ct));

        await store.UpdateAsync(earlier.Id, "Edited review", "resolved", ct);

        Assert.Equal(
            earlier with { Body = "Edited review", State = "resolved" },
            await store.GetAsync(earlier.Id, ct));

        await store.DeleteAsync(earlier.Id, ct);

        Assert.Null(await store.GetAsync(earlier.Id, ct));
        Assert.Equal(later, Assert.Single(await store.ListAsync(TicketId, ct)));
    }

    private static async Task VerifyMarkSentAsync(SqliteDatabase db, ReviewCommentStore store, CancellationToken ct)
    {
        var selected = NewComment("selected");
        var unselected = NewComment("unselected");
        var resolved = NewComment("resolved") with { State = "resolved" };

        await store.AddAsync(selected, ct);
        await store.AddAsync(unselected, ct);
        await store.AddAsync(resolved, ct);

        await store.MarkSentAsync([selected.Id, resolved.Id], ct);

        var sent = Assert.IsType<ReviewCommentRecord>(await store.GetAsync(selected.Id, ct));
        Assert.Equal("sent", sent.State);
        Assert.NotNull(sent.SentAt);
        Assert.Equal(unselected, await store.GetAsync(unselected.Id, ct));
        Assert.Equal(resolved, await store.GetAsync(resolved.Id, ct));

        await store.MarkSentAsync([selected.Id], ct);

        Assert.Equal(sent, await store.GetAsync(selected.Id, ct));
    }

    private static async Task VerifyExternalUpsertAsync(SqliteDatabase db, ReviewCommentStore store, CancellationToken ct)
    {
        var original = NewComment("imported") with
        {
            Source = "remote",
            Author = "reviewer",
            ExternalId = "42",
            Url = "https://example.com/comments/42",
        };
        var refresh = original with
        {
            Id = "second-import",
            Line = 8,
            EndLine = 9,
            Body = "Updated remote review",
        };

        await store.UpsertExternalAsync([original], ct);
        await store.UpsertExternalAsync([refresh], ct);

        var refreshed = Assert.Single(await store.ListAsync(TicketId, ct));
        Assert.Equal(refresh with { Id = original.Id }, refreshed);

        await store.UpdateAsync(original.Id, "Resolved review", "resolved", ct);
        await store.UpsertExternalAsync([refresh with { Body = "Latest remote review" }], ct);

        Assert.Equal(
            refreshed with { Body = "Resolved review", State = "resolved" },
            Assert.Single(await store.ListAsync(TicketId, ct)));
    }

    private static async Task VerifyCascadeAsync(SqliteDatabase db, ReviewCommentStore store, CancellationToken ct)
    {
        var comment = NewComment("cascade");
        await store.AddAsync(comment, ct);

        await db.WriteAsync((connection, transaction) => connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM tickets WHERE id = @TicketId",
            new { TicketId },
            transaction,
            cancellationToken: ct)), ct);

        Assert.Null(await store.GetAsync(comment.Id, ct));
    }

    private static ReviewCommentRecord NewComment(string id) => new()
    {
        Id = id,
        TicketId = TicketId,
        Path = "src/example.cs",
        Side = "new",
        Line = 3,
        EndLine = 4,
        Snippet = "first\nsecond",
        ContextBefore = "before",
        ContextAfter = "after",
        Body = "Please review this change.",
        Source = "user",
        CreatedAt = 100,
    };

    private static async Task WithStoreAsync(
        Func<SqliteDatabase, ReviewCommentStore, CancellationToken, Task> verify,
        CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("kanbanshift-review-comments-");

        try
        {
            var db = new SqliteDatabase(Path.Combine(directory.FullName, "test.db"));
            await using (db)
            {
                await db.WriteAsync(async (connection, transaction) =>
                {
                    await SeedTicketAsync(connection, transaction, ct);

                    var assembly = typeof(SqliteDatabase).Assembly;
                    var resource = assembly.GetManifestResourceNames().Single(
                        name => name.EndsWith("0067_review_comments.sql", StringComparison.Ordinal));
                    using var stream = assembly.GetManifestResourceStream(resource)!;
                    using var reader = new StreamReader(stream);
                    var migration = await reader.ReadToEndAsync(ct);

                    await connection.ExecuteAsync(new CommandDefinition(
                        migration, transaction: transaction, cancellationToken: ct));
                }, ct);

                await verify(db, new ReviewCommentStore(db), ct);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Task<int> SeedTicketAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        // orchestrator: schema
        return connection.ExecuteAsync(new CommandDefinition(
            """
            CREATE TABLE projects (id TEXT PRIMARY KEY);
            CREATE TABLE tickets (
                id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL REFERENCES projects(id)
            );
            INSERT INTO projects (id) VALUES (@ProjectId);
            INSERT INTO tickets (id, project_id) VALUES (@TicketId, @ProjectId);
            """,
            new { ProjectId, TicketId },
            transaction,
            cancellationToken: ct));
    }
}
