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
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Memory;

internal sealed partial class MemoryStore(MemoryVectors vectors, SqliteDatabase db, SecretRedactor redactor, TimeProvider time) : IMemory, IEventHandler
{
    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();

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
        await db.WriteAsync(async (c, tx) =>
        {
            foreach (var item in items)
            {
                var body = redactor.Redact(item.Content.Trim());
                var id = await InsertAsync(c, tx, project, body, item.Type, envelope.At, ct).ConfigureAwait(false);
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO memory_sources(memory_id,run_id,ticket_id,ticket_version,workflow_revision,evidence,files)
                    VALUES(@id,@run,@ticket,@version,@revision,@evidence,@files) ON CONFLICT DO NOTHING
                    """, new
                {
                    id,
                    run = payload.GetProperty("runId").GetString(),
                    ticket,
                    version = payload.GetProperty("version").GetInt32(),
                    revision = payload.GetProperty("revision").GetInt32(),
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
            "SELECT id FROM memories WHERE project_id=@project AND body_hash=@hash", new { project, hash }, tx, cancellationToken: ct)).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var id = Ulid.NewUlid();
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO memories(id,project_id,body,body_hash,kind,state,revision,updated_at)
            VALUES(@id,@project,@body,@hash,@kind,'candidate',1,@now);
            INSERT INTO memory_fts(rowid,body,body_folded) SELECT rowid,body,@folded FROM memories WHERE id=@id;
            """, new { id, project, body, hash, kind, now, folded = VietFold.Fold(body) }, tx, cancellationToken: ct)).ConfigureAwait(false);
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
                await InsertAsync(c, tx, project, body, "manual", now, ct).ConfigureAwait(false);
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
                    INSERT OR IGNORE INTO memory_sources SELECT @target,run_id,ticket_id,ticket_version,workflow_revision,evidence,files
                    FROM memory_sources WHERE memory_id=@Id
                    """, args, tx, cancellationToken: ct)).ConfigureAwait(false);
            }

            return true;
        }, ct).ConfigureAwait(false);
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
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<MemoryItem>(new CommandDefinition($"""
            SELECT m.id,m.body,m.kind,m.state,m.revision,m.updated_at AS UpdatedAt,
              (SELECT json_group_array(json_object('ticketId',ticket_id,'version',ticket_version,'runId',run_id,
                'revision',workflow_revision,'evidence',evidence,'files',json(files))) FROM memory_sources WHERE memory_id=m.id) AS Sources
            FROM memories m {(search ? "JOIN memory_fts ON memory_fts.rowid=m.rowid" : "")}
            WHERE project_id=@project AND (@verified=0 OR state='verified') AND merged_into IS NULL
            {(search ? "AND memory_fts MATCH @match ORDER BY rank," : "ORDER BY")} m.updated_at DESC,m.rowid DESC LIMIT 100
            """, new { project, verified, match }, cancellationToken: ct)).ConfigureAwait(false);
        var lexical = rows.ToList();
        if (!search)
        {
            return lexical;
        }

        var semantic = await vectors.FindAsync(project, query!, ct).ConfigureAwait(false);
        return Fuse(lexical, semantic);
    }

    internal async Task<List<MemoryItem>> RelatedAsync(string project, string id, int revision, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var text = await c.ExecuteScalarAsync<string>(new CommandDefinition("""
            SELECT body FROM memories WHERE project_id=@project AND id=@id AND revision=@revision
              AND state='verified' AND merged_into IS NULL
            """, new { project, id, revision }, cancellationToken: ct)).ConfigureAwait(false);
        if (text is null)
        {
            return [];
        }

        var nearest = await vectors.FindAsync(project, text, ct).ConfigureAwait(false);
        return [.. nearest.Where(m => m.Id != id).Take(3)];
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

        return [.. lexical.Concat(semantic).DistinctBy(m => m.Id).OrderByDescending(m => scores[m.Id]).Take(100)];
    }

    public async Task<IReadOnlyList<string>> RecallAsync(string projectId, string query, CancellationToken ct = default)
    {
        var list = await ListAsync(projectId, query, true, ct).ConfigureAwait(false);
        return [.. list.Take(5).Select(m => m.Body)];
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
}
