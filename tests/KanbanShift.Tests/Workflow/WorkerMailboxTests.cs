using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Team;

namespace KanbanShift.Tests;

public sealed class WorkerMailboxTests
{
    [Fact]
    public async Task Only_live_peers_can_exchange_bounded_redacted_messages()
    {
        using var temp = new TempDir();
        await using var db = new SqliteDatabase(Path.Combine(temp.Path, "mail.db"));
        await using var file = typeof(WorkerMailbox).Assembly.GetManifestResourceStream("Migrations/0071_worker_mail.sql")!;
        using var reader = new StreamReader(file);
        var schema = await reader.ReadToEndAsync();
        await db.WriteAsync((c, tx) => c.ExecuteAsync("""
            CREATE TABLE step_agents(id TEXT PRIMARY KEY,step_run_id TEXT,ticket_id TEXT,role TEXT,status TEXT,position INTEGER);
            CREATE TABLE step_runs(id TEXT PRIMARY KEY,status TEXT);
            INSERT INTO step_runs VALUES ('run','running');
            INSERT INTO step_agents VALUES ('a','run','t','worker','running',1), ('b','run','t','worker','running',2);
            """ + "\n" + schema, transaction: tx));

        var redactor = new SecretRedactor();
        redactor.Register("private-marker-123");
        var mailbox = new WorkerMailbox(db, redactor, TimeProvider.System);
        mailbox.Enter(Row("a", 1));
        mailbox.Enter(Row("b", 2));
        mailbox.Enter(Row("c", 3) with { Step_Run_Id = "other" });
        mailbox.Enter(Row("d", 4) with { Role = "reviewer" });
        Assert.False(mailbox.Available("d"));

        async Task<bool> Send(int to, string body)
        {
            var args = new Dictionary<string, JsonElement>
            {
                ["body"] = JsonSerializer.SerializeToElement(body),
                ["to"] = JsonSerializer.SerializeToElement(to),
            };
            var result = await mailbox.CallAsync("a", "send_message", args, default);
            return !result.IsError;
        }

        Assert.False(await Send(1, "self"));
        Assert.False(await Send(3, "unrelated"));
        Assert.True(await Send(2, "omit private-marker-123"));
        Assert.False(await Send(2, "omit private-marker-123"));
        Assert.True(await Send(2, "two"));
        Assert.True(await Send(2, "three"));
        Assert.False(await Send(2, "four"));
        var inbox = await mailbox.CallAsync("b", "get_messages", new Dictionary<string, JsonElement>(), default);
        Assert.Contains("two", inbox.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("private-marker-123", inbox.Text, StringComparison.Ordinal);
        mailbox.Leave("b");
        Assert.False(mailbox.Available("b"));
    }

    private static StepAgentRow Row(string id, int position) =>
        new(id, "run", "t", "worker", position, 1, "worker", "{}", null, "running", id, null, null, null, null, 0, null);
}
