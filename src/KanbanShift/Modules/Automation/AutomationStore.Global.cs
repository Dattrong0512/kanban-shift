using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;

namespace KanbanShift.Modules.Automation;

internal sealed record OwnedRuleRow(
    string Id,
    string Owner,
    string Kind,
    string Name,
    string Definition,
    long Version,
    string? TrustedHash,
    long Enabled)
{
    public RuleRow ToRuleRow() => new(Id, Definition, Version, TrustedHash, Enabled);
}

internal sealed partial class AutomationStore
{
    internal const string GlobalOwner = "*";

    internal static IReadOnlyList<string> HookEvents => Events;

    internal static string ComputeDigest(string definition) => Digest(definition);

    internal static Rule DeserializeRule(OwnedRuleRow row) => Read(row.ToRuleRow());

    internal string? ValidateRule(Rule rule) => ValidateRuleShape(rule);

    internal async Task<List<OwnedRuleRow>> ListAllSkillAndHookRowsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return [.. await c.QueryAsync<OwnedRuleRow>(new CommandDefinition("""
            SELECT id AS Id, owner AS Owner, kind AS Kind, name AS Name, definition AS Definition,
                   version AS Version, trusted_hash AS TrustedHash, enabled AS Enabled
            FROM automation_rules
            WHERE kind IN ('skill', 'hook')
            ORDER BY owner = '*', name COLLATE NOCASE, id
            """, cancellationToken: ct)).ConfigureAwait(false)];
    }

    internal async Task<OwnedRuleRow?> GetRuleByIdAsync(string id, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QuerySingleOrDefaultAsync<OwnedRuleRow>(new CommandDefinition("""
            SELECT id AS Id, owner AS Owner, kind AS Kind, name AS Name, definition AS Definition,
                   version AS Version, trusted_hash AS TrustedHash, enabled AS Enabled
            FROM automation_rules
            WHERE id = @id
            """, new
        {
            id,
        }, cancellationToken: ct)).ConfigureAwait(false);
    }

    internal async Task<OwnedRuleRow> UpsertUntrustedRuleAsync(string owner, Rule rule, CancellationToken ct)
    {
        var definition = JsonSerializer.Serialize(rule, EventEnvelope.Json);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return await db.WriteAsync((c, tx) => c.QuerySingleAsync<OwnedRuleRow>(new CommandDefinition("""
            INSERT INTO automation_rules(id, owner, kind, name, definition, version, trusted_hash, enabled, updated_at)
            VALUES(@id, @owner, @Kind, @Name, @definition, 1, NULL, 0, @now)
            ON CONFLICT(owner, kind, name) DO UPDATE SET
                name = @Name,
                definition = @definition,
                version = version + 1,
                enabled = 0,
                trusted_hash = NULL,
                updated_at = @now
            RETURNING id AS Id, owner AS Owner, kind AS Kind, name AS Name, definition AS Definition,
                      version AS Version, trusted_hash AS TrustedHash, enabled AS Enabled
            """, new
        {
            id = Ulid.NewUlid(),
            owner,
            rule.Kind,
            rule.Name,
            definition,
            now,
        }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    internal async Task<List<OwnedRuleRow>> UpsertUntrustedRuleBatchAsync(
        IReadOnlyList<string> owners,
        Rule rule,
        CancellationToken ct)
    {
        var definition = JsonSerializer.Serialize(rule, EventEnvelope.Json);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        return await db.WriteAsync(async (c, tx) =>
        {
            var saved = new List<OwnedRuleRow>(owners.Count);
            foreach (var owner in owners)
            {
                var row = await c.QuerySingleAsync<OwnedRuleRow>(new CommandDefinition("""
                    INSERT INTO automation_rules(id, owner, kind, name, definition, version, trusted_hash, enabled, updated_at)
                    VALUES(@id, @owner, @Kind, @Name, @definition, 1, NULL, 0, @now)
                    ON CONFLICT(owner, kind, name) DO UPDATE SET
                        name = @Name,
                        definition = @definition,
                        version = version + 1,
                        enabled = 0,
                        trusted_hash = NULL,
                        updated_at = @now
                    RETURNING id AS Id, owner AS Owner, kind AS Kind, name AS Name, definition AS Definition,
                              version AS Version, trusted_hash AS TrustedHash, enabled AS Enabled
                    """, new
                {
                    id = Ulid.NewUlid(),
                    owner,
                    rule.Kind,
                    rule.Name,
                    definition,
                    now,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
                saved.Add(row);
            }

            return saved;
        }, ct).ConfigureAwait(false);
    }

    internal async Task<bool> ActGlobalRuleAsync(OwnedRuleRow row, RuleAction action, CancellationToken ct)
    {
        var sql = action.Action == "delete"
            ? "DELETE FROM automation_rules WHERE id = @id AND owner = '*' AND version = @Version AND definition = @Definition"
            : "UPDATE automation_rules SET enabled = @enabled, trusted_hash = @hash, updated_at = @now WHERE id = @id AND owner = '*' AND version = @Version AND definition = @Definition";

        var affected = await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(sql, new
        {
            id = row.Id,
            row.Version,
            row.Definition,
            enabled = action.Action == "trust",
            hash = action.Action == "trust" ? action.Hash : null,
            now = time.GetUtcNow().ToUnixTimeMilliseconds(),
        }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);

        return affected == 1;
    }
}
