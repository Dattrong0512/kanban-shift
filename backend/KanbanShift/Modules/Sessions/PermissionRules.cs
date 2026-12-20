using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Automation.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

/// <summary>Store for the user's D15 rules (<c>permission_rules</c> and <c>project_builtin_permissions</c>, owned by Sessions).</summary>
internal sealed class PermissionRules(
    SqliteDatabase db,
    IProjectsFacade projects,
    BuiltInPermissionStore builtIns,
    IRepositoryManifestReader manifestReader,
    TimeProvider time) : IPermissionPolicyQuery, IPermissionManifestStore
{
    public const int MaxPatternLength = 500;

    private const string Columns = "id, project_id, ticket_id, kind, pattern, decision, source, source_hash, enabled, created_at";

    public BuiltInPermissionTiersDto BuiltInTiers => PermissionPolicy.BuiltInSummary;

    public Task<IReadOnlySet<string>> GetDisabledBuiltInRulesAsync(string projectId, CancellationToken ct = default) =>
        builtIns.GetDisabledRuleIdsAsync(projectId, ct);

    public async Task<BuiltInPermissionTiersDto> GetBuiltInTiersAsync(string projectId, CancellationToken ct = default)
    {
        var disabled = await builtIns.GetDisabledRuleIdsAsync(projectId, ct).ConfigureAwait(false);
        return PermissionPolicy.BuiltInSummaryFor(disabled);
    }

    /// <summary>
    /// Enables or disables one built-in D15 rule for a project's structured runs.
    /// Turning OFF a built-in denial requires <paramref name="confirmDisableDenial"/> = true.
    /// Turning a built-in denial back ON reconciles any conflicting repository-manifest allow rules.
    /// </summary>
    public async Task<BuiltInPermissionTiersDto> SetBuiltInRuleAsync(
        string projectId,
        string ruleId,
        bool enabled,
        bool confirmDisableDenial,
        CancellationToken ct = default)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false)
                      ?? throw new SessionException("not_found", "Project not found.");
        var rule = PermissionPolicy.FindBuiltInRule(ruleId)
                   ?? throw new SessionException("unknown_rule", $"Built-in permission rule '{ruleId}' was not found.");

        if (!enabled && rule.Tier == "deny" && !confirmDisableDenial)
        {
            throw new SessionException(
                "confirmation_required",
                rule.RiskWarning ?? "Confirm the safety risk before disabling a built-in denial rule.");
        }

        await builtIns.SetEnabledAsync(projectId, rule.Id, enabled, ct).ConfigureAwait(false);
        var disabled = await builtIns.GetDisabledRuleIdsAsync(projectId, ct).ConfigureAwait(false);

        if (enabled && rule.Tier == "deny")
        {
            await ReconcileRepoAllowRulesAsync(projectId, project.RepoPath, disabled, ct).ConfigureAwait(false);
        }

        return PermissionPolicy.BuiltInSummaryFor(disabled);
    }

    private async Task ReconcileRepoAllowRulesAsync(
        string projectId,
        string repoPath,
        IReadOnlySet<string> disabledBuiltInRules,
        CancellationToken ct)
    {
        List<(string Id, string Pattern)> repoAllowRows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            repoAllowRows = [.. await c.QueryAsync<(string Id, string Pattern)>(new CommandDefinition(
                """
                SELECT id AS Id, pattern AS Pattern
                FROM permission_rules
                WHERE project_id = @projectId AND ticket_id IS NULL
                  AND kind = 'command' AND decision = 'allow'
                  AND enabled = 1 AND source_hash IS NOT NULL
                """,
                new
                {
                    projectId,
                },
                cancellationToken: ct)).ConfigureAwait(false)];
        }

        var toDisable = repoAllowRows
            .Where(r => PermissionPolicy.ForbiddenAllowPatternReason(r.Pattern, repoPath, disabledBuiltInRules) is not null)
            .Select(r => r.Id)
            .ToList();

        if (toDisable.Count == 0)
        {
            return;
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "UPDATE permission_rules SET enabled = 0 WHERE project_id = @projectId AND id IN @ids",
            new
            {
                projectId,
                ids = toDisable,
            },
            tx,
            cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    /// <summary>Rules that apply to a session: the project's, plus the ticket's own.</summary>
    public async Task<IReadOnlyList<PermissionRuleDto>> ForSessionAsync(string projectId, string? ticketId, CancellationToken ct = default)
    {
        var rows = await LoadRowsAsync(projectId, ticketId, projectOnly: false, includeDisabled: false, readOnly: false, ct).ConfigureAwait(false);
        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<IReadOnlyList<PermissionRuleDto>> ListAsync(string projectId, CancellationToken ct = default)
    {
        var rows = await LoadRowsAsync(projectId, null, projectOnly: false, includeDisabled: false, readOnly: false, ct).ConfigureAwait(false);
        return rows.Select(r => r.ToDto()).ToList();
    }

    /// <summary>Returns project-scoped custom rules only (<c>ticket_id IS NULL</c>), excluding ticket-specific rules.</summary>
    public async Task<IReadOnlyList<PermissionRuleDto>> ListProjectRulesAsync(string projectId, CancellationToken ct = default)
    {
        var rows = await LoadRowsAsync(projectId, null, projectOnly: true, includeDisabled: false, readOnly: true, ct).ConfigureAwait(false);
        return rows.Select(r => r.ToDto()).ToList();
    }

    public async Task<IReadOnlyList<PermissionManifestRule>> ListProjectRulesForManifestAsync(string projectId, CancellationToken ct = default)
    {
        var rows = await LoadRowsAsync(projectId, null, projectOnly: true, includeDisabled: true, readOnly: false, ct).ConfigureAwait(false);
        return rows.Select(r => r.ToManifestRule()).ToList();
    }

    private async Task<List<Row>> LoadRowsAsync(
        string projectId,
        string? ticketId,
        bool projectOnly,
        bool includeDisabled,
        bool readOnly,
        CancellationToken ct)
    {
        List<Row> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            string sql;
            object param;
            if (projectOnly)
            {
                sql = $"SELECT {Columns} FROM permission_rules WHERE project_id = @projectId AND ticket_id IS NULL ORDER BY created_at";
                param = new
                {
                    projectId,
                };
            }
            else if (ticketId is not null)
            {
                sql = $"SELECT {Columns} FROM permission_rules WHERE project_id = @projectId AND (ticket_id IS NULL OR ticket_id = @ticketId)";
                param = new
                {
                    projectId,
                    ticketId,
                };
            }
            else
            {
                sql = $"SELECT {Columns} FROM permission_rules WHERE project_id = @projectId ORDER BY ticket_id IS NOT NULL, created_at";
                param = new
                {
                    projectId,
                };
            }

            rows = [.. await c.QueryAsync<Row>(new CommandDefinition(sql, param, cancellationToken: ct)).ConfigureAwait(false)];
        }

        if (rows.Any(r => r.Ticket_Id is null && r.Enabled == 1 && r.Source_Hash is not null))
        {
            var suggestions = await manifestReader.ReadValidPermissionSuggestionsAsync(projectId, ct).ConfigureAwait(false);
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Ticket_Id is null && row.Enabled == 1 && row.Source_Hash is not null && !suggestions.Any(s => MatchesRepoSuggestion(row, s)))
                {
                    if (!readOnly)
                    {
                        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
                            "UPDATE permission_rules SET enabled = 0 WHERE id = @id AND source_hash = @sourceHash", new
                            {
                                id = row.Id,
                                sourceHash = row.Source_Hash,
                            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
                    }

                    rows[i] = row with
                    {
                        Enabled = 0,
                    };
                }
            }
        }

        return includeDisabled ? rows : [.. rows.Where(r => r.Enabled == 1)];
    }

    private static bool MatchesRepoSuggestion(Row row, RepoPermissionSuggestion suggestion) =>
        string.Equals(row.Kind, suggestion.Kind, StringComparison.Ordinal)
        && string.Equals(row.Pattern, suggestion.Pattern, StringComparison.Ordinal)
        && string.Equals(row.Decision, suggestion.Decision, StringComparison.Ordinal)
        && string.Equals(row.Source_Hash, suggestion.SourceHash, StringComparison.Ordinal);

    /// <summary>Adds a rule (idempotent: the same rule twice is stored once).</summary>
    public async Task<PermissionRuleDto> AddAsync(string projectId, string? ticketId, PermissionRuleKind kind, string pattern,
        PermissionRuleDecision decision, string source, CancellationToken ct = default)
    {
        var normalized = Validate(kind, pattern);
        if (decision == PermissionRuleDecision.Allow && kind == PermissionRuleKind.Command)
        {
            var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false);
            var disabled = await builtIns.GetDisabledRuleIdsAsync(projectId, ct).ConfigureAwait(false);
            if (PermissionPolicy.ForbiddenAllowPatternReason(normalized, project?.RepoPath ?? string.Empty, disabled) is { } forbiddenReason)
            {
                throw new SessionException("forbidden_rule",
                    $"Rule '{normalized}' is denied by an active built-in D15 rule and cannot be allowed while that rule is enabled. {forbiddenReason}");
            }
        }

        var id = Ulid.NewUlid(time.GetUtcNow());
        var kindWire = Kind(kind);
        var decisionWire = Decision(decision);
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT OR IGNORE INTO permission_rules(id, project_id, ticket_id, kind, pattern, decision, source, source_hash, enabled, created_at)
                VALUES (@id, @projectId, @ticketId, @kind, @pattern, @decision, @source, NULL, 1, @now)
                """, new
                {
                    id,
                    projectId,
                    ticketId,
                    kind = kindWire,
                    pattern = normalized,
                    decision = decisionWire,
                    source,
                    now = time.GetUtcNow().ToUnixTimeMilliseconds(),
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE permission_rules
                SET enabled = 1, source = @source, source_hash = NULL
                WHERE project_id = @projectId AND coalesce(ticket_id, '') = coalesce(@ticketId, '')
                  AND kind = @kind AND pattern = @pattern AND decision = @decision AND enabled = 0
                """, new
                {
                    projectId,
                    ticketId,
                    kind = kindWire,
                    pattern = normalized,
                    decision = decisionWire,
                    source,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        await using var r = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await r.QuerySingleAsync<Row>(new CommandDefinition(
            $"""
            SELECT {Columns} FROM permission_rules
            WHERE project_id = @projectId AND coalesce(ticket_id, '') = coalesce(@ticketId, '') AND kind = @kind AND pattern = @pattern AND decision = @decision
            """, new
            {
                projectId,
                ticketId,
                kind = kindWire,
                pattern = normalized,
                decision = decisionWire,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row.ToDto();
    }

    public async Task<PermissionRuleDto> TrustRepoRuleAsync(string projectId, TrustRepoPermissionRequest request, CancellationToken ct = default)
    {
        var normalized = Validate(request.Kind, request.Pattern);
        var sourceHash = (request.SourceHash ?? string.Empty).Trim();
        if (sourceHash.Length == 0)
        {
            throw new SessionException("invalid_rule", "Repository permission rule is missing a source hash.");
        }

        if (request.Decision == PermissionRuleDecision.Allow && request.Kind == PermissionRuleKind.Command)
        {
            var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false);
            var disabled = await builtIns.GetDisabledRuleIdsAsync(projectId, ct).ConfigureAwait(false);
            if (PermissionPolicy.ForbiddenAllowPatternReason(normalized, project?.RepoPath ?? string.Empty, disabled) is { } forbiddenReason)
            {
                throw new SessionException("forbidden_rule",
                    $"Built-in D15 denial rules cannot be overridden by a project allow rule while enabled. {forbiddenReason}");
            }
        }

        var id = Ulid.NewUlid(time.GetUtcNow());
        var kindWire = Kind(request.Kind);
        var decisionWire = Decision(request.Decision);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        await db.WriteAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT OR IGNORE INTO permission_rules(id, project_id, ticket_id, kind, pattern, decision, source, source_hash, enabled, created_at)
                VALUES (@id, @projectId, NULL, @kind, @pattern, @decision, 'repo', @sourceHash, 1, @now)
                """, new
                {
                    id,
                    projectId,
                    kind = kindWire,
                    pattern = normalized,
                    decision = decisionWire,
                    sourceHash,
                    now,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
            await c.ExecuteAsync(new CommandDefinition(
                """
                UPDATE permission_rules
                SET source = 'repo', source_hash = @sourceHash, enabled = 1
                WHERE project_id = @projectId AND ticket_id IS NULL AND kind = @kind AND pattern = @pattern AND decision = @decision
                """, new
                {
                    projectId,
                    kind = kindWire,
                    pattern = normalized,
                    decision = decisionWire,
                    sourceHash,
                }, tx, cancellationToken: ct)).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await using var r = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await r.QuerySingleAsync<Row>(new CommandDefinition(
            $"""
            SELECT {Columns} FROM permission_rules
            WHERE project_id = @projectId AND ticket_id IS NULL AND kind = @kind AND pattern = @pattern AND decision = @decision
            """, new
            {
                projectId,
                kind = kindWire,
                pattern = normalized,
                decision = decisionWire,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return row.ToDto();
    }

    public async Task RepinRepoRuleHashAsync(string projectId, string ruleId, string newSourceHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newSourceHash))
        {
            return;
        }

        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            UPDATE permission_rules
            SET source_hash = @newSourceHash
            WHERE id = @ruleId AND project_id = @projectId AND ticket_id IS NULL AND enabled = 1 AND source_hash IS NOT NULL
            """, new
            {
                ruleId,
                projectId,
                newSourceHash = newSourceHash.Trim(),
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string projectId, string ruleId, CancellationToken ct = default) =>
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM permission_rules WHERE id = @ruleId AND project_id = @projectId", new
            {
                projectId,
                ruleId,
            }, tx, cancellationToken: ct)), ct).ConfigureAwait(false) > 0;

    internal static bool CanStore(PermissionRuleKind kind, string pattern, IReadOnlySet<string>? disabledBuiltInRules = null)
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

        if (kind == PermissionRuleKind.Tool)
        {
            return !normalized.Contains(' ', StringComparison.Ordinal);
        }

        return PermissionPolicy.ForbiddenAllowPatternReason(normalized, null, disabledBuiltInRules) is null;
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

    private sealed record Row(
        string Id,
        string Project_Id,
        string? Ticket_Id,
        string Kind,
        string Pattern,
        string Decision,
        string Source,
        string? Source_Hash,
        long Enabled,
        long Created_At)
    {
        public PermissionRuleDto ToDto() => new(Id, Project_Id, Ticket_Id,
            Kind == "command" ? PermissionRuleKind.Command : PermissionRuleKind.Tool, Pattern,
            Decision == "allow" ? PermissionRuleDecision.Allow : PermissionRuleDecision.Deny, Source, Created_At);

        public PermissionManifestRule ToManifestRule() => new(Id, Project_Id,
            Kind == "command" ? PermissionRuleKind.Command : PermissionRuleKind.Tool, Pattern,
            Decision == "allow" ? PermissionRuleDecision.Allow : PermissionRuleDecision.Deny, Source, Enabled == 1, Source_Hash, Created_At);
    }
}
