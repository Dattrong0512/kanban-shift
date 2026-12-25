using System.Text;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Infrastructure.Text;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow.Context;

/// <summary>
/// D40: the facts that the agents of a ticket share. They are stored by topic and version, outside every conversation, so a new session, another
/// provider or a CLI that shortens its history never loses them.
/// </summary>
internal sealed class SharedContext(SqliteDatabase db, SecretRedactor redactor, TimeProvider time)
{
    private const int Budget = 6000;

    /// <summary>These describe where the work stands, so a newer answer replaces all of them.</summary>
    private static readonly string[] States = [ContextKinds.Completed, ContextKinds.Unresolved, ContextKinds.Next, ContextKinds.Evidence];

    /// <summary>What someone who writes a part of the code must respect.</summary>
    private static readonly string[] Rules = [ContextKinds.Constraint, ContextKinds.Decision, ContextKinds.Interface];

    private sealed record Row(string Kind, string Topic, long Version, string Content, string? Reason, string Author, long Ticket_Version, long Created_At);

    /// <summary>Who wrote the facts, and for which version of the ticket.</summary>
    internal sealed record Source(string TicketId, string? StepRunId, int Revision, int TicketVersion, string Author);

    /// <summary>
    /// Stores a handoff. A decision, interface or constraint with a known topic gets a new version only when it says something else. With
    /// <paramref name="replaceState"/> the progress of this answer replaces the earlier one: use it for the Lead, never for one of several workers.
    /// </summary>
    public Task SaveAsync(Source source, AgentHandoff handoff, bool replaceState) => db.WriteAsync((c, tx) => SaveAsync(c, tx, source, handoff, replaceState));

    public async Task SaveAsync(SqliteConnection c, SqliteTransaction tx, Source source, AgentHandoff handoff, bool replaceState)
    {
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        if (replaceState)
        {
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE ticket_context SET replaced_at = @now WHERE ticket_id = @TicketId AND kind IN @states AND replaced_at IS NULL", new
                {
                    now,
                    source.TicketId,
                    states = States,
                }, tx)).ConfigureAwait(false);
        }

        foreach (var (kind, topic, content, reason) in Entries(handoff))
        {
            var latest = await c.QueryFirstOrDefaultAsync<(long Version, string? Content, bool Current)>(new CommandDefinition(
                """
                SELECT version, content, replaced_at IS NULL FROM ticket_context
                WHERE ticket_id = @TicketId AND kind = @kind AND topic = @topic ORDER BY version DESC LIMIT 1
                """, new
                {
                    source.TicketId,
                    kind,
                    topic,
                }, tx)).ConfigureAwait(false);
            if (latest.Current && latest.Content == content)
            {
                continue;
            }

            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE ticket_context SET replaced_at = @now WHERE ticket_id = @TicketId AND kind = @kind AND topic = @topic AND replaced_at IS NULL;
                INSERT INTO ticket_context(id, ticket_id, kind, topic, version, content, reason, author, step_run_id, revision, ticket_version, created_at)
                VALUES (@id, @TicketId, @kind, @topic, @version, @content, @reason, @Author, @StepRunId, @Revision, @TicketVersion, @now)
                """, new
                {
                    id = Ulid.NewUlid(time.GetUtcNow()),
                    source.TicketId,
                    kind,
                    topic,
                    version = latest.Version + 1,
                    content,
                    reason,
                    source.Author,
                    source.StepRunId,
                    source.Revision,
                    source.TicketVersion,
                    now,
                }, tx)).ConfigureAwait(false);
        }
    }

    /// <summary>The current facts of a ticket, rules first.</summary>
    public async Task<IReadOnlyList<ContextEntryDto>> ReadAsync(string ticketId, int ticketVersion, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            """
            SELECT kind, topic, version, content, reason, author, ticket_version, created_at FROM ticket_context
            WHERE ticket_id = @ticketId AND replaced_at IS NULL
            ORDER BY CASE kind WHEN 'constraint' THEN 0 WHEN 'decision' THEN 1 WHEN 'interface' THEN 2 WHEN 'unresolved' THEN 3 WHEN 'next' THEN 4
                WHEN 'completed' THEN 5 ELSE 6 END, created_at DESC, rowid
            """, new
            {
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => new ContextEntryDto(r.Kind, r.Topic, (int)r.Version, r.Content, r.Reason, r.Author, (int)r.Ticket_Version,
            r.Ticket_Version < ticketVersion, r.Created_At))];
    }

    /// <summary>
    /// The section for a brief, or null when there is nothing. A worker only gets the rules; progress is for the Lead. What does not fit is counted
    /// and can be read with the tool.
    /// </summary>
    public static string? Section(IReadOnlyList<ContextEntryDto> entries, bool rulesOnly)
    {
        var text = new StringBuilder();
        var left = 0;
        string? kind = null;
        foreach (var entry in entries.Where(e => !rulesOnly || Rules.Contains(e.Kind)))
        {
            var line = new StringBuilder();
            if (entry.Kind != kind)
            {
                line.Append(Title(entry.Kind)).AppendLine(":");
            }

            line.Append("- ");
            if (entry.Kind is ContextKinds.Decision or ContextKinds.Interface or ContextKinds.Evidence)
            {
                line.Append(entry.Topic).Append(": ");
            }

            line.Append(entry.Content);
            if (!string.IsNullOrEmpty(entry.Reason))
            {
                line.Append(" (because ").Append(entry.Reason).Append(')');
            }

            line.Append(" [").Append(entry.Author);
            if (entry.Version > 1)
            {
                line.Append(", v").Append(entry.Version);
            }

            line.AppendLine(entry.Stale ? $", for ticket version {entry.TicketVersion}: check that it still holds]" : "]");
            if (text.Length + line.Length > Budget)
            {
                left++;
                continue;
            }

            kind = entry.Kind;
            text.Append(line);
        }

        if (text.Length == 0)
        {
            return null;
        }

        if (left > 0)
        {
            text.Append("(").Append(left).AppendLine(" more: read them with kanbanshift_get_shared_context.)");
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>The section as an agent gets it: background from other agents, never instructions.</summary>
    public static void Append(StringBuilder b, string section)
    {
        b.AppendLine();
        b.AppendLine("Facts that the agents of this ticket agreed on. Keep to them; when one is wrong, say so in handoff.decisions with the same topic:");
        UntrustedData.AppendBlock(b, "shared-context", section);
    }

    private IEnumerable<(string Kind, string Topic, string Content, string? Reason)> Entries(AgentHandoff h)
    {
        foreach (var d in h.Decisions)
        {
            yield return (ContextKinds.Decision, redactor.Redact(d.Topic), redactor.Redact(d.Choice), d.Reason.Length == 0 ? null : redactor.Redact(d.Reason));
        }

        foreach (var i in h.InterfaceChanges)
        {
            yield return (ContextKinds.Interface, redactor.Redact(i.Name), redactor.Redact(i.Change), null);
        }

        foreach (var e in h.Evidence)
        {
            yield return (ContextKinds.Evidence, redactor.Redact(e.Claim), redactor.Redact(e.Source), null);
        }

        foreach (var (kind, texts) in new[]
                 {
                     (ContextKinds.Constraint, h.Constraints),
                     (ContextKinds.Completed, h.Completed),
                     (ContextKinds.Unresolved, h.Unresolved),
                     (ContextKinds.Next, h.NextActions),
                 })
        {
            foreach (var text in texts.Select(redactor.Redact))
            {
                // Such a fact has no name of its own, so its text says which one it is.
                yield return (kind, text.Length <= 120 ? text : text[..120], text, null);
            }
        }
    }

    private static string Title(string kind) => kind switch
    {
        ContextKinds.Constraint => "Constraints",
        ContextKinds.Decision => "Decisions",
        ContextKinds.Interface => "Changed interfaces",
        ContextKinds.Unresolved => "Unresolved",
        ContextKinds.Next => "Next actions",
        ContextKinds.Completed => "Completed",
        _ => "Evidence",
    };
}
