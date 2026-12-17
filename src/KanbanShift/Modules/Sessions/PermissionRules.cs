using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

/// <summary>Store for the user's D15 rules (<c>permission_rules</c>, owned by Sessions).</summary>
internal sealed class PermissionRules(SqliteDatabase db, TimeProvider time) : IPermissionPolicyQuery
{
    public const int MaxPatternLength = 500;

    private const string Columns = "id, project_id, ticket_id, kind, pattern, decision, source, created_at";

    public BuiltInPermissionTiersDto BuiltInTiers => PermissionPolicy.BuiltInSummary;

    /// <summary>Rules that apply to a session: the project's, plus the ticket's own.</summary>
    public async Task<IReadOnlyList<PermissionRuleDto>> ForSessionAsync(string projectId, string? ticketId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM permission_rules WHERE project_id = @projectId AND (ticket_id IS NULL OR ticket_id = @ticketId)",
            new
            {
                projectId,
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<IReadOnlyList<PermissionRuleDto>> ListAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM permission_rules WHERE project_id = @projectId ORDER BY ticket_id IS NOT NULL, created_at",
            new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(r => r.ToDto()).ToList();
    }

    /// <summary>Returns project-scoped custom rules only (<c>ticket_id IS NULL</c>), excluding ticket-specific rules.</summary>
    public async Task<IReadOnlyList<PermissionRuleDto>> ListProjectRulesAsync(string projectId, CancellationToken ct = default)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM permission_rules WHERE project_id = @projectId AND ticket_id IS NULL ORDER BY created_at",
            new
            {
                projectId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return rows.Select(r => r.ToDto()).ToList();
    }

    /// <summary>Adds a rule (idempotent: the same rule twice is stored once).</summary>
    public async Task<PermissionRuleDto> AddAsync(string projectId, string? ticketId, PermissionRuleKind kind, string pattern,
        PermissionRuleDecision decision, string source, CancellationToken ct = default)
    {
        var normalized = Validate(kind, pattern);
        var id = Ulid.NewUlid(time.GetUtcNow());
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT OR IGNORE INTO permission_rules(id, project_id, ticket_id, kind, pattern, decision, source, created_at)
            VALUES (@id, @projectId, @ticketId, @kind, @pattern, @decision, @source, @now)
            """, new
            {
                id,
                projectId,
                ticketId,
                kind = Kind(kind),
                pattern = normalized,
                decision = Decision(decision),
                source,
                now = time.GetUtcNow().ToUnixTimeMilliseconds(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        await using var r = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await r.QuerySingleAsync<Row>(new CommandDefinition(
            $"""
            SELECT {Columns} FROM permission_rules
            WHERE project_id = @projectId AND coalesce(ticket_id, '') = coalesce(@ticketId, '') AND kind = @kind AND pattern = @pattern AND decision = @decision
            """, new
            {
                projectId,
                ticketId,
                kind = Kind(kind),
                pattern = normalized,
                decision = Decision(decision),
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row.ToDto();
    }

    public async Task<bool> DeleteAsync(string projectId, string ruleId, CancellationToken ct = default) =>
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM permission_rules WHERE id = @ruleId AND project_id = @projectId", new
            {
                projectId,
                ruleId,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false) > 0;

    internal static bool CanStore(PermissionRuleKind kind, string pattern)
    {
        var normalized = PermissionPolicy.NormalizePattern(pattern ?? string.Empty);
        if (normalized.Length == 0 || normalized.Length > MaxPatternLength)
        {
            return false;
        }

        if (normalized.Contains('\n', StringComparison.Ordinal) || normalized == "*")
        {
            return false;
        }

        return kind != PermissionRuleKind.Tool || !normalized.Contains(' ', StringComparison.Ordinal);
    }

    internal static string Validate(PermissionRuleKind kind, string pattern)
    {
        var normalized = PermissionPolicy.NormalizePattern(pattern ?? string.Empty);
        if (normalized.Length == 0)
        {
            throw new SessionException("invalid_rule", "Write the command or tool the rule is for.");
        }

        if (normalized.Length > MaxPatternLength)
        {
            throw new SessionException("invalid_rule", "The pattern is too long.");
        }

        if (normalized.Contains('\n', StringComparison.Ordinal) || normalized == "*")
        {
            throw new SessionException("invalid_rule", "A rule must name a command or tool; '*' alone is not allowed.");
        }

        if (kind == PermissionRuleKind.Tool && normalized.Contains(' ', StringComparison.Ordinal))
        {
            throw new SessionException("invalid_rule", "A tool rule is a single tool name, e.g. webfetch.");
        }

        return normalized;
    }

    private static string Kind(PermissionRuleKind kind) => kind == PermissionRuleKind.Command ? "command" : "tool";

    private static string Decision(PermissionRuleDecision decision) => decision == PermissionRuleDecision.Allow ? "allow" : "deny";

    private sealed record Row(string Id, string Project_Id, string? Ticket_Id, string Kind, string Pattern, string Decision, string Source, long Created_At)
    {
        public PermissionRuleDto ToDto() => new(Id, Project_Id, Ticket_Id,
            Kind == "command" ? PermissionRuleKind.Command : PermissionRuleKind.Tool, Pattern,
            Decision == "allow" ? PermissionRuleDecision.Allow : PermissionRuleDecision.Deny, Source, Created_At);
    }
}
